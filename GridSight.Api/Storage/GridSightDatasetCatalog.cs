using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace GridSight.Api.Storage;

public sealed record GridSightDataset(
    Guid Id,
    string Name,
    string DatasetType,
    string FileName,
    string RelativePath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset UploadedAtUtc,
    DateOnly? SurveyDate,
    int Version,
    long? FeatureCount,
    ulong? PointCount,
    DatasetSpatialMetadata? SpatialMetadata);

public sealed record DatasetSpatialMetadata(
    string CoordinateReferenceSystem,
    string HorizontalUnits,
    string VerticalUnits,
    double MinX, double MinY, double MaxX, double MaxY,
    double? MinZ, double? MaxZ,
    string ExtentType);

public sealed class DatasetUploadTooLargeException(string message) : Exception(message);

/// <summary>
/// Streams uploaded survey files to managed storage and maintains a durable JSON catalogue.
/// The catalogue stores metadata only; the original source files remain unchanged.
/// </summary>
public sealed class GridSightDatasetCatalog
{
    public const long MaximumGeoJsonBytes = 128L * 1024 * 1024;
    public const long MaximumPointCloudBytes = 20L * 1024 * 1024 * 1024;
    private const int CopyBufferSize = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _root;
    private readonly string _catalogPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<GridSightDataset> _datasets = [];
    private bool _initialized;

    public GridSightDatasetCatalog(string root)
    {
        _root = Path.GetFullPath(root);
        _catalogPath = Path.Combine(_root, "catalog.json");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized) return;
            Directory.CreateDirectory(_root);
            if (File.Exists(_catalogPath))
            {
                await using var stream = new FileStream(_catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var existing = await JsonSerializer.DeserializeAsync<List<GridSightDataset>>(stream, JsonOptions, cancellationToken);
                if (existing is not null) _datasets.AddRange(existing);
            }

            var metadataUpdated = false;
            for (var index = 0; index < _datasets.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dataset = _datasets[index];
                if (dataset.SpatialMetadata is not null) continue;
                try
                {
                    var path = GetFilePath(dataset);
                    if (dataset.DatasetType == "PointCloud")
                    {
                        var inspection = InspectPointCloud(path, dataset.FileName, dataset.SizeBytes);
                        _datasets[index] = dataset with
                        {
                            PointCount = dataset.PointCount ?? inspection.PointCount,
                            SpatialMetadata = inspection.SpatialMetadata
                        };
                    }
                    else
                    {
                        var inspection = await ValidateGeoJsonAsync(path, cancellationToken);
                        _datasets[index] = dataset with
                        {
                            FeatureCount = dataset.FeatureCount ?? inspection.FeatureCount,
                            SpatialMetadata = inspection.SpatialMetadata
                        };
                    }
                    metadataUpdated = _datasets[index].SpatialMetadata is not null || metadataUpdated;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or JsonException or ArgumentException)
                {
                    // A missing or invalid legacy source should not prevent the rest of the catalogue from loading.
                }
            }
            if (metadataUpdated) await SaveCatalogueAsync(cancellationToken);
            _initialized = true;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<GridSightDataset>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try { return _datasets.OrderByDescending(item => item.UploadedAtUtc).ToArray(); }
        finally { _gate.Release(); }
    }

    public async Task<GridSightDataset?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try { return _datasets.FirstOrDefault(item => item.Id == id); }
        finally { _gate.Release(); }
    }

    public string GetFilePath(GridSightDataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var relativePath = dataset.RelativePath.Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(_root, relativePath));
        if (!IsWithinRoot(path)) throw new InvalidDataException("The dataset catalogue contains an invalid storage path.");
        if (!File.Exists(path)) throw new FileNotFoundException("The registered dataset file is missing from managed storage.", path);
        if (new FileInfo(path).Length != dataset.SizeBytes)
            throw new InvalidDataException("The registered dataset size no longer matches the uploaded file.");
        return path;
    }

    public async Task<GridSightDataset> UploadAsync(
        Stream source,
        string datasetType,
        string fileName,
        string? name,
        DateOnly? surveyDate,
        long? declaredLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await EnsureInitializedAsync(cancellationToken);
        var type = NormalizeType(datasetType);
        var safeFileName = ValidateFileName(fileName, type);
        var displayName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(safeFileName) : name.Trim();
        if (displayName.Length is < 1 or > 120 || displayName.Any(char.IsControl))
            throw new ArgumentException("Dataset name must contain between 1 and 120 printable characters.", nameof(name));

        var maximumBytes = type == "PointCloud" ? MaximumPointCloudBytes : MaximumGeoJsonBytes;
        if (declaredLength is <= 0) throw new InvalidDataException("The upload body must not be empty.");
        if (declaredLength > maximumBytes)
            throw new DatasetUploadTooLargeException($"The {type} upload exceeds the {maximumBytes:N0}-byte limit.");

        await _gate.WaitAsync(cancellationToken);
        var id = Guid.NewGuid();
        var stagingPath = Path.Combine(_root, $".upload-{id:N}.tmp");
        var datasetDirectory = Path.Combine(_root, id.ToString("N"));
        var movedToFinal = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long totalBytes = 0;
            await using (var destination = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[CopyBufferSize];
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(), cancellationToken);
                    if (read == 0) break;
                    totalBytes = checked(totalBytes + read);
                    if (totalBytes > maximumBytes)
                        throw new DatasetUploadTooLargeException($"The {type} upload exceeds the {maximumBytes:N0}-byte limit.");
                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await destination.FlushAsync(cancellationToken);
            }

            if (totalBytes == 0) throw new InvalidDataException("The upload body must not be empty.");
            if (declaredLength.HasValue && declaredLength.Value != totalBytes)
                throw new InvalidDataException("The uploaded byte count does not match the Content-Length header.");

            var vectorInspection = type == "PointCloud"
                ? ((long FeatureCount, DatasetSpatialMetadata? SpatialMetadata)?)null
                : await ValidateGeoJsonAsync(stagingPath, cancellationToken);
            var pointCloudInspection = type == "PointCloud"
                ? InspectPointCloud(stagingPath, safeFileName, totalBytes)
                : ((ulong PointCount, DatasetSpatialMetadata SpatialMetadata)?)null;
            var featureCount = vectorInspection?.FeatureCount;
            var pointCount = pointCloudInspection?.PointCount;
            var spatialMetadata = pointCloudInspection?.SpatialMetadata ?? vectorInspection?.SpatialMetadata;

            Directory.CreateDirectory(datasetDirectory);
            var finalPath = Path.Combine(datasetDirectory, safeFileName);
            File.Move(stagingPath, finalPath);
            movedToFinal = true;

            var version = _datasets
                .Where(item => item.DatasetType == type && string.Equals(item.Name, displayName, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Version).DefaultIfEmpty(0).Max() + 1;
            var dataset = new GridSightDataset(id, displayName, type, safeFileName,
                Path.Combine(id.ToString("N"), safeFileName), totalBytes,
                Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
                DateTimeOffset.UtcNow, surveyDate, version, featureCount, pointCount, spatialMetadata);
            _datasets.Add(dataset);
            await SaveCatalogueAsync(cancellationToken);
            return dataset;
        }
        catch
        {
            _datasets.RemoveAll(item => item.Id == id);
            if (movedToFinal && Directory.Exists(datasetDirectory))
                Directory.Delete(datasetDirectory, recursive: true);
            throw;
        }
        finally
        {
            try { if (File.Exists(stagingPath)) File.Delete(stagingPath); }
            catch (IOException) { }
            _gate.Release();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_initialized) await InitializeAsync(cancellationToken);
    }

    private async Task SaveCatalogueAsync(CancellationToken cancellationToken)
    {
        var temporaryPath = _catalogPath + ".tmp";
        await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, _datasets, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        File.Move(temporaryPath, _catalogPath, overwrite: true);
    }

    private bool IsWithinRoot(string path)
    {
        var relative = Path.GetRelativePath(_root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static string NormalizeType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "corridor" => "Corridor",
        "vegetation" => "Vegetation",
        "pointcloud" or "point-cloud" or "lidar" => "PointCloud",
        _ => throw new ArgumentException("Dataset type must be Corridor, Vegetation or PointCloud.", nameof(value))
    };

    private static string ValidateFileName(string fileName, string type)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 180
            || fileName is "." or ".."
            || fileName.Contains('/') || fileName.Contains('\\')
            || fileName.EndsWith('.') || fileName.EndsWith(' ')
            || fileName.Any(char.IsControl) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.IndexOfAny(new[] { '<', '>', ':', '"', '|', '?', '*' }) >= 0)
            throw new ArgumentException("A simple file name without directory paths is required.", nameof(fileName));
        var extension = Path.GetExtension(fileName);
        var valid = type == "PointCloud"
            ? extension.Equals(".las", StringComparison.OrdinalIgnoreCase) || extension.Equals(".laz", StringComparison.OrdinalIgnoreCase)
            : extension.Equals(".geojson", StringComparison.OrdinalIgnoreCase) || extension.Equals(".json", StringComparison.OrdinalIgnoreCase);
        if (!valid) throw new ArgumentException(type == "PointCloud"
            ? "Point-cloud datasets must use .las or .laz."
            : "Vector datasets must use .geojson or .json.", nameof(fileName));
        return fileName;
    }

    private static async Task<(long FeatureCount, DatasetSpatialMetadata? SpatialMetadata)> ValidateGeoJsonAsync(
        string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var document = await JsonDocument.ParseAsync(stream,
            new JsonDocumentOptions { MaxDepth = 128 }, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || type.GetString() != "FeatureCollection"
            || !root.TryGetProperty("features", out var features)
            || features.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GeoJSON must be a FeatureCollection containing a features array.");

        long count = 0;
        var bounds = new CoordinateBounds();
        foreach (var feature in features.EnumerateArray())
        {
            if (feature.ValueKind != JsonValueKind.Object
                || !feature.TryGetProperty("type", out var featureType)
                || featureType.ValueKind != JsonValueKind.String
                || featureType.GetString() != "Feature"
                || !feature.TryGetProperty("geometry", out var geometry)
                || geometry.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)
                || (geometry.ValueKind == JsonValueKind.Object
                    && (!geometry.TryGetProperty("type", out var geometryType)
                        || geometryType.ValueKind != JsonValueKind.String
                        || !new[] { "Point", "MultiPoint", "LineString", "MultiLineString", "Polygon", "MultiPolygon", "GeometryCollection" }
                            .Contains(geometryType.GetString(), StringComparer.Ordinal))))
                throw new InvalidDataException($"GeoJSON feature {count} is not a valid Feature with a geometry object or null geometry.");
            if (geometry.ValueKind == JsonValueKind.Object) AccumulateGeometry(geometry, bounds);
            count++;
        }

        if (!bounds.HasCoordinates) return (count, null);
        var hasLegacyCrs = root.TryGetProperty("crs", out var legacyCrs);
        var crs = hasLegacyCrs
            ? "Legacy GeoJSON CRS declaration: " + legacyCrs.ToString()
            : "OGC:CRS84 (RFC 7946 longitude/latitude)";
        var horizontalUnits = hasLegacyCrs ? "Unresolved legacy CRS units" : "degrees";
        var spatial = new DatasetSpatialMetadata(crs, horizontalUnits, "Unspecified GeoJSON Z units",
            bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY,
            bounds.HasZ ? bounds.MinZ : null, bounds.HasZ ? bounds.MaxZ : null,
            "Feature geometry extent");
        return (count, spatial);
    }

    private static void AccumulateGeometry(JsonElement geometry, CoordinateBounds bounds)
    {
        if (geometry.TryGetProperty("coordinates", out var coordinates))
            AccumulateCoordinates(coordinates, bounds);
        if (geometry.TryGetProperty("geometries", out var geometries)
            && geometries.ValueKind == JsonValueKind.Array)
            foreach (var child in geometries.EnumerateArray())
                if (child.ValueKind == JsonValueKind.Object) AccumulateGeometry(child, bounds);
    }

    private static void AccumulateCoordinates(JsonElement element, CoordinateBounds bounds)
    {
        if (element.ValueKind != JsonValueKind.Array) return;
        if (element.GetArrayLength() >= 2
            && element[0].ValueKind == JsonValueKind.Number
            && element[1].ValueKind == JsonValueKind.Number)
        {
            var x = element[0].GetDouble();
            var y = element[1].GetDouble();
            if (!double.IsFinite(x) || !double.IsFinite(y)) return;
            double? z = element.GetArrayLength() >= 3 && element[2].ValueKind == JsonValueKind.Number
                ? element[2].GetDouble() : null;
            bounds.Add(x, y, z);
            return;
        }
        foreach (var child in element.EnumerateArray())
            AccumulateCoordinates(child, bounds);
    }

    private sealed class CoordinateBounds
    {
        public bool HasCoordinates { get; private set; }
        public bool HasZ { get; private set; }
        public double MinX { get; private set; } = double.PositiveInfinity;
        public double MinY { get; private set; } = double.PositiveInfinity;
        public double MaxX { get; private set; } = double.NegativeInfinity;
        public double MaxY { get; private set; } = double.NegativeInfinity;
        public double MinZ { get; private set; } = double.PositiveInfinity;
        public double MaxZ { get; private set; } = double.NegativeInfinity;

        public void Add(double x, double y, double? z)
        {
            HasCoordinates = true;
            MinX = Math.Min(MinX, x); MinY = Math.Min(MinY, y);
            MaxX = Math.Max(MaxX, x); MaxY = Math.Max(MaxY, y);
            if (z.HasValue && double.IsFinite(z.Value))
            {
                HasZ = true;
                MinZ = Math.Min(MinZ, z.Value); MaxZ = Math.Max(MaxZ, z.Value);
            }
        }
    }

    private static double ReadDouble(ReadOnlySpan<byte> bytes, int offset) =>
        BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(offset, 8)));

    private static string ReadLasCrsDescription(FileStream stream, ReadOnlySpan<byte> header,
        ushort headerSize, long fileLength)
    {
        var pointDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[96..100]);
        var variableRecordCount = BinaryPrimitives.ReadUInt32LittleEndian(header[100..104]);
        if (pointDataOffset <= headerSize || pointDataOffset > fileLength) return "Not declared in LAS header VLRs";
        stream.Position = headerSize;
        var maximumRecords = Math.Min(variableRecordCount, 100_000u);
        var recordHeader = new byte[54];
        for (uint index = 0; index < maximumRecords && stream.Position + 54 <= pointDataOffset; index++)
        {
            stream.ReadExactly(recordHeader);
            var userId = System.Text.Encoding.ASCII.GetString(recordHeader, 2, 16).Trim('\0', ' ');
            var recordId = BinaryPrimitives.ReadUInt16LittleEndian(recordHeader.AsSpan(18, 2));
            var recordLength = BinaryPrimitives.ReadUInt16LittleEndian(recordHeader.AsSpan(20, 2));
            if (stream.Position + recordLength > pointDataOffset || stream.Position + recordLength > fileLength) break;
            if (userId.Equals("LASF_Projection", StringComparison.OrdinalIgnoreCase)
                && recordId is 2111 or 2112 or 34735 && recordLength > 0)
            {
                var payload = new byte[recordLength];
                stream.ReadExactly(payload);
                var text = System.Text.Encoding.UTF8.GetString(payload).Trim('\0', ' ', '\r', '\n');
                if (recordId == 2112 && !string.IsNullOrWhiteSpace(text))
                    return "LAS WKT CRS VLR: " + text;
                if (recordId == 2111 && !string.IsNullOrWhiteSpace(text))
                    return "LAS CRS math transform VLR: " + text;
                if (recordId == 34735 && payload.Length >= 8)
                {
                    var keyCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6, 2));
                    for (var keyIndex = 0; keyIndex < keyCount; keyIndex++)
                    {
                        var keyOffset = 8 + keyIndex * 8;
                        if (keyOffset + 8 > payload.Length) break;
                        var keyId = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(keyOffset, 2));
                        var location = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(keyOffset + 2, 2));
                        var value = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(keyOffset + 6, 2));
                        if (location == 0 && value > 0 && (keyId == 2048 || keyId == 3072))
                            return "EPSG:" + value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }
                    return "LAS GeoTIFF CRS keys declared; EPSG authority not resolved";
                }
            }
            stream.Position += recordLength;
        }
        return "Not declared in LAS header VLRs";
    }

    private static (ulong PointCount, DatasetSpatialMetadata SpatialMetadata) InspectPointCloud(string path, string fileName, long fileLength)
    {
        Span<byte> header = stackalloc byte[375];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { stream.ReadExactly(header[..227]); }
        catch (EndOfStreamException) { throw new InvalidDataException("The uploaded file does not contain a complete LAS/LAZ header."); }
        if (!header[..4].SequenceEqual("LASF"u8))
            throw new InvalidDataException("The uploaded file does not contain a valid LAS/LAZ header.");
        var major = header[24];
        var minor = header[25];
        var headerSize = BinaryPrimitives.ReadUInt16LittleEndian(header[94..96]);
        var pointFormat = (byte)(header[104] & 0x3f);
        var recordLength = BinaryPrimitives.ReadUInt16LittleEndian(header[105..107]);
        var legacyPointCount = BinaryPrimitives.ReadUInt32LittleEndian(header[107..111]);
        var minimumHeaderSize = minor >= 4 ? 375 : minor == 3 ? 235 : 227;
        var minimumRecordLengths = new ushort[] { 20, 28, 26, 34, 57, 63, 30, 36, 38, 59, 67 };
        if (major != 1 || minor > 4 || headerSize < minimumHeaderSize || headerSize > fileLength
            || pointFormat > 10 || recordLength < minimumRecordLengths[pointFormat])
            throw new InvalidDataException("The LAS/LAZ header contains unsupported or inconsistent version, format or record-length values.");

        ulong pointCount = legacyPointCount;
        if (minor >= 4 && headerSize >= 375 && fileLength >= 375)
        {
            try { stream.ReadExactly(header[227..375]); }
            catch (EndOfStreamException) { throw new InvalidDataException("The LAS 1.4 extended header is incomplete."); }
            pointCount = BinaryPrimitives.ReadUInt64LittleEndian(header[247..255]);
        }
        if (pointCount == 0) throw new InvalidDataException("The LAS/LAZ file contains no point records.");
        if (pointFormat >= 6 && (minor < 4 || headerSize < 375))
            throw new InvalidDataException("LAS point formats 6–10 require a complete LAS 1.4 header.");
        var extension = Path.GetExtension(fileName);
        var isCompressed = (header[104] & 0x80) != 0;
        if (extension.Equals(".las", StringComparison.OrdinalIgnoreCase) && isCompressed)
            throw new InvalidDataException("The file header indicates compressed point data; use a .laz extension.");
        if (extension.Equals(".laz", StringComparison.OrdinalIgnoreCase) && !isCompressed)
            throw new InvalidDataException("The file header does not indicate LAZ compression; use a .las extension.");
        if (!isCompressed && pointCount > (ulong)((fileLength - headerSize) / recordLength))
            throw new InvalidDataException("The LAS file is shorter than its declared point record count.");

        var maxX = ReadDouble(header, 179); var minX = ReadDouble(header, 187);
        var maxY = ReadDouble(header, 195); var minY = ReadDouble(header, 203);
        var maxZ = ReadDouble(header, 211); var minZ = ReadDouble(header, 219);
        if (!new[] { minX, minY, maxX, maxY, minZ, maxZ }.All(double.IsFinite)
            || minX > maxX || minY > maxY || minZ > maxZ)
            throw new InvalidDataException("The LAS/LAZ header contains invalid coordinate bounds.");
        var crs = ReadLasCrsDescription(stream, header, headerSize, fileLength);
        var units = crs.StartsWith("EPSG:", StringComparison.Ordinal)
            || crs.StartsWith("LAS WKT CRS VLR:", StringComparison.Ordinal)
            ? "Defined by CRS declaration" : "Unspecified LAS source units";
        var spatial = new DatasetSpatialMetadata(crs, units, "Not determined from LAS header",
            minX, minY, maxX, maxY, minZ, maxZ, "LAS header extent");
        return (pointCount, spatial);
    }
}
