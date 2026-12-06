using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using GridSight.Api.Storage;
using Xunit;

namespace GridSight.Tests;

public sealed class GridSightDatasetCatalogTests
{
    [Fact]
    public async Task UploadsGeoJsonAndPersistsVersionedMetadataAcrossCatalogueRestart()
    {
        var root = CreateRoot();
        try
        {
            var geoJson = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"MultiPoint","coordinates":[[-1.2,54.1,10],[-1.1,54.3,15]]},"properties":{"id":"tree-1"}}]}""";
            var bytes = Encoding.UTF8.GetBytes(geoJson);
            var catalog = new GridSightDatasetCatalog(root);
            var uploaded = await catalog.UploadAsync(new MemoryStream(bytes), "Vegetation",
                "vegetation.geojson", "North corridor survey", new DateOnly(2026, 12, 1), bytes.Length);

            Assert.Equal("Vegetation", uploaded.DatasetType);
            Assert.Equal(1, uploaded.Version);
            Assert.Equal(1, uploaded.FeatureCount);
            Assert.NotNull(uploaded.SpatialMetadata);
            Assert.Equal("degrees", uploaded.SpatialMetadata!.HorizontalUnits);
            Assert.Equal(-1.2, uploaded.SpatialMetadata.MinX, 6);
            Assert.Equal(54.1, uploaded.SpatialMetadata.MinY, 6);
            Assert.Equal(-1.1, uploaded.SpatialMetadata.MaxX, 6);
            Assert.Equal(54.3, uploaded.SpatialMetadata.MaxY, 6);
            Assert.Equal(10, uploaded.SpatialMetadata.MinZ);
            Assert.Equal(15, uploaded.SpatialMetadata.MaxZ);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), uploaded.Sha256);
            Assert.Equal(bytes.Length, uploaded.SizeBytes);
            Assert.True(File.Exists(catalog.GetFilePath(uploaded)));

            var reloaded = new GridSightDatasetCatalog(root);
            var stored = Assert.Single(await reloaded.GetAllAsync());
            Assert.Equal(uploaded.Id, stored.Id);
            Assert.Equal(uploaded.SurveyDate, stored.SurveyDate);
            Assert.Equal(1, stored.FeatureCount);

            var second = await reloaded.UploadAsync(new MemoryStream(bytes), "Vegetation",
                "vegetation-repeat.geojson", "North corridor survey", new DateOnly(2026, 12, 6), bytes.Length);
            Assert.Equal(2, second.Version);
            Assert.Equal(2, (await reloaded.GetAllAsync()).Count);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BackfillsSpatialMetadataForExistingCatalogueEntries()
    {
        var root = CreateRoot();
        try
        {
            var id = Guid.NewGuid();
            var directory = Path.Combine(root, id.ToString("N"));
            Directory.CreateDirectory(directory);
            var fileName = "legacy.geojson";
            var geoJson = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[-1.4,54.2]},"properties":{}}]}""";
            var bytes = Encoding.UTF8.GetBytes(geoJson);
            await File.WriteAllBytesAsync(Path.Combine(directory, fileName), bytes);
            var legacyEntry = new[]
            {
                new
                {
                    Id = id,
                    Name = "Legacy corridor",
                    DatasetType = "Vegetation",
                    FileName = fileName,
                    RelativePath = Path.Combine(id.ToString("N"), fileName),
                    SizeBytes = (long)bytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                    UploadedAtUtc = DateTimeOffset.UtcNow,
                    SurveyDate = (DateOnly?)null,
                    Version = 1,
                    FeatureCount = (long?)1,
                    PointCount = (ulong?)null
                }
            };
            await File.WriteAllTextAsync(Path.Combine(root, "catalog.json"),
                System.Text.Json.JsonSerializer.Serialize(legacyEntry));

            var catalog = new GridSightDatasetCatalog(root);
            var stored = Assert.Single(await catalog.GetAllAsync());
            Assert.NotNull(stored.SpatialMetadata);
            Assert.Equal(-1.4, stored.SpatialMetadata!.MinX, 6);
            Assert.Equal(54.2, stored.SpatialMetadata.MaxY, 6);
            Assert.Contains("SpatialMetadata", await File.ReadAllTextAsync(Path.Combine(root, "catalog.json")));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RejectsInvalidGeoJsonWithoutRegisteringDataset()
    {
        var root = CreateRoot();
        try
        {
            var catalog = new GridSightDatasetCatalog(root);
            var bytes = Encoding.UTF8.GetBytes("""{"type":"FeatureCollection","features":[{"type":"NotAFeature"}]}""");
            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.UploadAsync(
                new MemoryStream(bytes), "Corridor", "corridor.geojson", null, null, bytes.Length));
            Assert.Empty(await catalog.GetAllAsync());
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task StreamsAndChecksLasHeaderAndPointRecordLength()
    {
        var root = CreateRoot();
        try
        {
            var bytes = new byte[247];
            Encoding.ASCII.GetBytes("LASF").CopyTo(bytes, 0);
            bytes[24] = 1;
            bytes[25] = 2;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(94, 2), 227);
            bytes[104] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(105, 2), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(107, 4), 1);

            var catalog = new GridSightDatasetCatalog(root);
            var uploaded = await catalog.UploadAsync(new MemoryStream(bytes), "PointCloud",
                "survey.las", "December survey", new DateOnly(2026, 12, 1), bytes.Length);
            Assert.Equal("PointCloud", uploaded.DatasetType);
            Assert.Equal(bytes.Length, uploaded.SizeBytes);
            Assert.Equal((ulong)1, uploaded.PointCount);
            Assert.NotNull(uploaded.SpatialMetadata);
            Assert.Equal("Unspecified LAS source units", uploaded.SpatialMetadata!.HorizontalUnits);
            Assert.Equal(0, uploaded.SpatialMetadata.MinX);
            Assert.Equal(0, uploaded.SpatialMetadata.MinY);
            Assert.True(File.Exists(catalog.GetFilePath(uploaded)));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ExtractsProjectedEpsgFromLasGeoTiffKeys()
    {
        var root = CreateRoot();
        try
        {
            const int headerSize = 227;
            const int vlrHeaderSize = 54;
            const int vlrPayloadSize = 16;
            const int pointDataOffset = headerSize + vlrHeaderSize + vlrPayloadSize;
            var bytes = new byte[pointDataOffset + 20];
            Encoding.ASCII.GetBytes("LASF").CopyTo(bytes, 0);
            bytes[24] = 1;
            bytes[25] = 2;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(96, 4), pointDataOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(100, 4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(94, 2), headerSize);
            bytes[104] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(105, 2), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(107, 4), 1);

            Encoding.ASCII.GetBytes("LASF_Projection").CopyTo(bytes, headerSize + 2);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(headerSize + 18, 2), 34735);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(headerSize + 20, 2), vlrPayloadSize);
            var keyOffset = headerSize + vlrHeaderSize;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(keyOffset + 6, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(keyOffset + 8, 2), 3072);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(keyOffset + 10, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(keyOffset + 12, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(keyOffset + 14, 2), 32630);

            var catalog = new GridSightDatasetCatalog(root);
            var uploaded = await catalog.UploadAsync(new MemoryStream(bytes), "PointCloud",
                "projected.las", null, null, bytes.Length);
            Assert.Equal("EPSG:32630", uploaded.SpatialMetadata!.CoordinateReferenceSystem);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RejectsLas14FilesWithLegacyShortHeaders()
    {
        var root = CreateRoot();
        try
        {
            var bytes = new byte[247];
            Encoding.ASCII.GetBytes("LASF").CopyTo(bytes, 0);
            bytes[24] = 1;
            bytes[25] = 4;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(94, 2), 227);
            bytes[104] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(105, 2), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(107, 4), 1);
            var catalog = new GridSightDatasetCatalog(root);
            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.UploadAsync(
                new MemoryStream(bytes), "PointCloud", "invalid.las", null, null, bytes.Length));
            Assert.Empty(await catalog.GetAllAsync());
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RejectsUncompressedLasContentNamedAsLaz()
    {
        var root = CreateRoot();
        try
        {
            var bytes = new byte[247];
            Encoding.ASCII.GetBytes("LASF").CopyTo(bytes, 0);
            bytes[24] = 1;
            bytes[25] = 2;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(94, 2), 227);
            bytes[104] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(105, 2), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(107, 4), 1);
            var catalog = new GridSightDatasetCatalog(root);
            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.UploadAsync(
                new MemoryStream(bytes), "PointCloud", "incorrect.laz", null, null, bytes.Length));
            Assert.Empty(await catalog.GetAllAsync());
        }
        finally { TryDelete(root); }
    }
    [Fact]
    public async Task RejectsPathTraversalAndIncorrectContentLength()
    {
        var root = CreateRoot();
        try
        {
            var catalog = new GridSightDatasetCatalog(root);
            var bytes = Encoding.UTF8.GetBytes("""{"type":"FeatureCollection","features":[]}""");
            await Assert.ThrowsAsync<ArgumentException>(() => catalog.UploadAsync(
                new MemoryStream(bytes), "Corridor", "..\\outside.geojson", null, null, bytes.Length));
            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.UploadAsync(
                new MemoryStream(bytes), "Corridor", "corridor.geojson", null, null, bytes.Length + 1));
            Assert.Empty(await catalog.GetAllAsync());
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RejectsDeclaredUploadLargerThanConfiguredLimitBeforeReadingBody()
    {
        var root = CreateRoot();
        try
        {
            var catalog = new GridSightDatasetCatalog(root);
            await Assert.ThrowsAsync<DatasetUploadTooLargeException>(() => catalog.UploadAsync(
                new MemoryStream([1]), "PointCloud", "large.las", null, null,
                GridSightDatasetCatalog.MaximumPointCloudBytes + 1));
            Assert.Empty(await catalog.GetAllAsync());
        }
        finally { TryDelete(root); }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "gridsight-datasets", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void TryDelete(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
    }
}
