using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace GridSight.Desktop.Controls;

public sealed record AssetInspection(string AssetId, string AssetType, IReadOnlyDictionary<string, string> Properties)
{
    public string DisplayName => $"{AssetType.Replace('_', ' ')}  •  {AssetId}";
}

public sealed class PointCloudViewport : FrameworkElement
{
    private const int InteractivePointBudget = 20_000;
    private const double HitTolerance = 12;
    private readonly List<CloudPoint> _points = [];
    private readonly List<InspectableAsset> _assets = [];
    private readonly List<List<CloudCoordinate>> _terrainLines = [];
    private readonly Dictionary<Color, Brush> _brushCache = [];
    private static readonly Brush BackgroundBrush = CreateFrozenBrush(Color.FromRgb(10, 17, 23));
    private static readonly Brush LabelBrush = CreateFrozenBrush(Color.FromRgb(177, 195, 205));
    private static readonly Pen GridPen = CreateFrozenPen(Color.FromRgb(27, 43, 53), 1);
    private static readonly Pen AxisXPen = CreateFrozenPen(Color.FromRgb(214, 112, 100), 2);
    private static readonly Pen AxisYPen = CreateFrozenPen(Color.FromRgb(84, 185, 135), 2);
    private static readonly Pen AxisZPen = CreateFrozenPen(Color.FromRgb(100, 160, 220), 2);
    private static readonly Pen SupportPen = CreateFrozenPen(Color.FromRgb(194, 205, 214), 2.2);
    private static readonly Pen[] ConductorPens =
    [
        CreateFrozenPen(Color.FromRgb(65, 198, 220), 2.0),
        CreateFrozenPen(Color.FromRgb(242, 190, 78), 2.0),
        CreateFrozenPen(Color.FromRgb(221, 126, 190), 2.0)
    ];
    private static readonly Pen SelectedPen = CreateFrozenPen(Color.FromRgb(255, 255, 255), 4);
    private static readonly Pen TerrainPen = CreateFrozenPen(Color.FromRgb(83, 151, 137), 1.0);
    private double _centerX, _centerY, _centerZ, _extent = 1;
    private double _yaw = -0.65, _pitch = 0.55, _zoom = 1;
    private Vector _pan;
    private Point _lastMouse, _mouseDownPosition;
    private MouseButton? _dragButton;
    private bool _isInteracting, _dragged;
    private string? _selectedAssetId;

    public int PointCount => _points.Count;
    public int NetworkLineCount => _assets.Count(asset => asset.AssetType != "vegetation_observation");
    public int AssetCount => _assets.Count;
    public int TerrainLineCount => _terrainLines.Count;
    public string? SelectedAssetId => _selectedAssetId;
    public IReadOnlyList<AssetInspection> GetInspectableAssets() => _assets
        .Select(asset => new AssetInspection(asset.AssetId, asset.AssetType, asset.Properties)).ToArray();
    public bool ShowGround { get; private set; } = true;
    public bool ShowVegetation { get; private set; } = true;
    public bool ShowSupports { get; private set; } = true;
    public bool ShowConductors { get; private set; } = true;
    public bool ShowTerrain { get; private set; } = true;
    public bool ShowChanges { get; private set; } = true;
    public event Action<AssetInspection?>? AssetSelected;

    public PointCloudViewport()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.SizeAll;
        SnapsToDevicePixels = true;
    }

    public void LoadPly(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The 3D preview PLY file was not found.", path);
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        var header = new List<string>();
        string? line;
        do
        {
            line = ReadAsciiLine(reader);
            if (line is null) throw new InvalidDataException("The PLY header is incomplete.");
            header.Add(line);
        } while (!string.Equals(line, "end_header", StringComparison.Ordinal));

        if (!header.Contains("format binary_little_endian 1.0", StringComparer.Ordinal))
            throw new InvalidDataException("The desktop viewer expects a binary little-endian PLY file.");
        var vertexLine = header.FirstOrDefault(item => item.StartsWith("element vertex ", StringComparison.Ordinal));
        if (vertexLine is null || !int.TryParse(vertexLine["element vertex ".Length..], NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var count) || count < 0 || count > 2_000_000)
            throw new InvalidDataException("The PLY vertex count is invalid or exceeds the 2-million point viewer limit.");

        var required = new[] { "property double x", "property double y", "property double z",
            "property uchar red", "property uchar green", "property uchar blue", "property uchar classification" };
        var propertyLines = header.Where(item => item.StartsWith("property ", StringComparison.Ordinal)).ToArray();
        if (!propertyLines.SequenceEqual(required, StringComparer.Ordinal))
            throw new InvalidDataException("The PLY vertex properties do not match the GridSight desktop preview format.");

        var points = new List<CloudPoint>(count);
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (var i = 0; i < count; i++)
        {
            var x = reader.ReadDouble(); var y = reader.ReadDouble(); var z = reader.ReadDouble();
            var red = reader.ReadByte(); var green = reader.ReadByte(); var blue = reader.ReadByte();
            var classification = reader.ReadByte();
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) continue;
            points.Add(new CloudPoint(x, y, z, Color.FromRgb(red, green, blue), classification));
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
        }

        _points.Clear();
        _points.AddRange(points);
        _brushCache.Clear();
        if (_points.Count > 0)
        {
            _centerX = (minX + maxX) / 2; _centerY = (minY + maxY) / 2; _centerZ = (minZ + maxZ) / 2;
            _extent = Math.Max(1, Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ)));
        }
        ResetView();
    }

    public void ClearTerrainModel()
    {
        _terrainLines.Clear();
        InvalidateVisual();
    }

    public void LoadTerrainModel(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The terrain model JSON file was not found.", path);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("model_type", out var modelType) ||
            modelType.GetString() != "gridsight_terrain_surface")
            throw new InvalidDataException("The file is not a supported GridSight terrain surface.");

        var columns = root.GetProperty("grid_columns").GetInt32();
        var rows = root.GetProperty("grid_rows").GetInt32();
        var terrainRows = root.GetProperty("terrain_rows");
        if (columns < 1 || rows < 1 || columns > 80 || rows > 80 || terrainRows.GetArrayLength() != rows)
            throw new InvalidDataException("The terrain grid dimensions are invalid or exceed the 80 x 80 viewer limit.");

        var grid = new CloudCoordinate?[rows, columns];
        var rowIndex = 0;
        foreach (var row in terrainRows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != columns)
                throw new InvalidDataException("Terrain coordinate rows do not match the declared grid dimensions.");
            var columnIndex = 0;
            foreach (var cell in row.EnumerateArray())
            {
                if (cell.ValueKind == JsonValueKind.Array)
                {
                    if (cell.GetArrayLength() != 3)
                        throw new InvalidDataException("Each terrain vertex must contain X, Y and Z values.");
                    grid[rowIndex, columnIndex] = new CloudCoordinate(
                        cell[0].GetDouble(), cell[1].GetDouble(), cell[2].GetDouble());
                }
                columnIndex++;
            }
            rowIndex++;
        }

        _terrainLines.Clear();
        for (var row = 0; row < rows; row++)
        {
            var horizontal = new List<CloudCoordinate>();
            for (var column = 0; column < columns; column++)
            {
                var coordinate = grid[row, column];
                if (coordinate is not null) horizontal.Add(coordinate);
                else
                {
                    if (horizontal.Count > 1) _terrainLines.Add(horizontal);
                    horizontal = [];
                }
            }
            if (horizontal.Count > 1) _terrainLines.Add(horizontal);
        }
        for (var column = 0; column < columns; column++)
        {
            var vertical = new List<CloudCoordinate>();
            for (var row = 0; row < rows; row++)
            {
                var coordinate = grid[row, column];
                if (coordinate is not null) vertical.Add(coordinate);
                else
                {
                    if (vertical.Count > 1) _terrainLines.Add(vertical);
                    vertical = [];
                }
            }
            if (vertical.Count > 1) _terrainLines.Add(vertical);
        }

        if (_points.Count == 0)
        {
            var coordinates = grid.Cast<CloudCoordinate?>().Where(item => item is not null).Cast<CloudCoordinate>().ToArray();
            if (coordinates.Length > 0)
            {
                var minX = coordinates.Min(item => item.X); var maxX = coordinates.Max(item => item.X);
                var minY = coordinates.Min(item => item.Y); var maxY = coordinates.Max(item => item.Y);
                var minZ = coordinates.Min(item => item.Z); var maxZ = coordinates.Max(item => item.Z);
                _centerX = (minX + maxX) / 2; _centerY = (minY + maxY) / 2; _centerZ = (minZ + maxZ) / 2;
                _extent = Math.Max(1, Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ)));
                ResetView();
            }
        }
        InvalidateVisual();
    }

    public void ClearChangeModel()
    {
        _assets.RemoveAll(asset => asset.AssetType == "vegetation_change");
        if (_selectedAssetId is not null && !_assets.Any(asset => asset.AssetId == _selectedAssetId)) { _selectedAssetId = null; AssetSelected?.Invoke(null); }
        InvalidateVisual();
    }

    public void LoadChangeModel(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The vegetation change model JSON file was not found.", path);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("model_type", out var modelType) || modelType.GetString() != "gridsight_vegetation_change")
            throw new InvalidDataException("The file is not a supported GridSight vegetation change model.");

        var changes = new List<InspectableAsset>();
        foreach (var feature in root.GetProperty("features").EnumerateArray())
        {
            var coordinate = feature.GetProperty("coordinates");
            if (coordinate.ValueKind != JsonValueKind.Array || coordinate.GetArrayLength() != 3) continue;
            var position = new CloudCoordinate(coordinate[0].GetDouble(), coordinate[1].GetDouble(), coordinate[2].GetDouble());
            var kind = GetString(feature, "change_type", "stable");
            var colour = kind switch
            {
                "new" => Color.FromRgb(72, 190, 230),
                "removed" => Color.FromRgb(160, 160, 170),
                "growth" => Color.FromRgb(239, 91, 83),
                "reduction" => Color.FromRgb(85, 190, 130),
                _ => Color.FromRgb(226, 184, 86)
            };
            changes.Add(new InspectableAsset(
                GetString(feature, "asset_id", "Change"), "vegetation_change",
                [position], CreateFrozenPen(colour, 2), position, ReadProperties(feature)));
        }
        ClearChangeModel();
        _assets.AddRange(changes);
        InvalidateVisual();
    }

    public void ClearNetworkModel()
    {
        _assets.RemoveAll(asset => asset.AssetType != "vegetation_change");
        if (_selectedAssetId is not null && !_assets.Any(asset => asset.AssetId == _selectedAssetId))
        {
            _selectedAssetId = null;
            AssetSelected?.Invoke(null);
        }
        InvalidateVisual();
    }

    public void LoadNetworkModel(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The network model JSON file was not found.", path);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("model_type", out var modelType) ||
            modelType.GetString() != "synthetic_overhead_network")
            throw new InvalidDataException("The file is not a supported GridSight synthetic network model.");

        var assets = new List<InspectableAsset>();
        if (root.TryGetProperty("structures", out var structures) && structures.ValueKind == JsonValueKind.Array)
        {
            foreach (var structure in structures.EnumerateArray())
            {
                var x = structure.GetProperty("x").GetDouble();
                var y = structure.GetProperty("y").GetDouble();
                var baseZ = structure.GetProperty("base_z").GetDouble();
                var topZ = structure.GetProperty("top_z").GetDouble();
                var properties = ReadProperties(structure);
                assets.Add(new InspectableAsset(
                    GetString(structure, "asset_id", "Support"), "support_structure",
                    [new CloudCoordinate(x, y, baseZ), new CloudCoordinate(x, y, topZ)],
                    SupportPen, new CloudCoordinate(x, y, topZ), properties));
            }
        }

        if (root.TryGetProperty("conductors", out var conductors) && conductors.ValueKind == JsonValueKind.Array)
        {
            foreach (var conductor in conductors.EnumerateArray())
            {
                var phase = conductor.TryGetProperty("phase", out var phaseValue) ? phaseValue.GetInt32() : 1;
                var coordinates = ReadCoordinates(conductor.GetProperty("coordinates"));
                if (coordinates.Count < 2) continue;
                assets.Add(new InspectableAsset(
                    GetString(conductor, "asset_id", "Conductor"), "overhead_conductor",
                    coordinates, ConductorPens[Math.Clamp(phase - 1, 0, ConductorPens.Length - 1)],
                    coordinates[coordinates.Count / 2], ReadProperties(conductor)));
            }
        }

        if (root.TryGetProperty("vegetation_observations", out var observations) &&
            observations.ValueKind == JsonValueKind.Array)
        {
            foreach (var observation in observations.EnumerateArray())
            {
                var coordinates = ReadCoordinates(observation.GetProperty("coordinates"));
                if (coordinates.Count != 1) continue;
                var distance = observation.TryGetProperty("nearest_conductor_distance_3d_metres", out var distanceValue)
                    ? distanceValue.GetDouble() : double.NaN;
                var colour = distance < 5 ? Color.FromRgb(239, 91, 83)
                    : distance < 10 ? Color.FromRgb(239, 178, 67) : Color.FromRgb(69, 185, 125);
                var pen = CreateFrozenPen(colour, 1.5);
                assets.Add(new InspectableAsset(
                    GetString(observation, "vegetation_point_id", "Vegetation"), "vegetation_observation",
                    coordinates, pen, coordinates[0], ReadProperties(observation)));
            }
        }

        _assets.RemoveAll(asset => asset.AssetType != "vegetation_change");
        _assets.AddRange(assets);
        _selectedAssetId = null;
        AssetSelected?.Invoke(null);
        InvalidateVisual();
    }

    public void SetLayerVisibility(string layer, bool visible)
    {
        switch (layer)
        {
            case "ground": ShowGround = visible; break;
            case "vegetation": ShowVegetation = visible; break;
            case "supports": ShowSupports = visible; break;
            case "conductors": ShowConductors = visible; break;
            case "terrain": ShowTerrain = visible; break;
            case "changes": ShowChanges = visible; break;
        }
        InvalidateVisual();
    }

    private static List<CloudCoordinate> ReadCoordinates(JsonElement element)
    {
        var coordinates = new List<CloudCoordinate>();
        foreach (var coordinate in element.EnumerateArray())
        {
            if (coordinate.ValueKind != JsonValueKind.Array || coordinate.GetArrayLength() != 3)
                throw new InvalidDataException("3D asset coordinates must contain X, Y and Z values.");
            coordinates.Add(new CloudCoordinate(coordinate[0].GetDouble(), coordinate[1].GetDouble(), coordinate[2].GetDouble()));
        }
        return coordinates;
    }

    private static Dictionary<string, string> ReadProperties(JsonElement element)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals("coordinates")) continue;
            result[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                JsonValueKind.Number => property.Value.GetRawText(),
                JsonValueKind.True => "True",
                JsonValueKind.False => "False",
                JsonValueKind.Null => "—",
                _ => property.Value.GetRawText()
            };
        }
        return result;
    }

    private static string GetString(JsonElement element, string name, string fallback) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : fallback;

    private static string? ReadAsciiLine(BinaryReader reader)
    {
        var bytes = new List<byte>();
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            var value = reader.ReadByte();
            if (value == 10) break;
            if (value != 13) bytes.Add(value);
            if (bytes.Count > 4096) throw new InvalidDataException("The PLY header contains an excessively long line.");
        }
        return System.Text.Encoding.ASCII.GetString(bytes.ToArray());
    }

    public void SelectAsset(string assetId)
    {
        var asset = _assets.FirstOrDefault(item => item.AssetId.Equals(assetId, StringComparison.OrdinalIgnoreCase));
        if (asset is null) return;
        _selectedAssetId = asset.AssetId;
        AssetSelected?.Invoke(new AssetInspection(asset.AssetId, asset.AssetType, asset.Properties));
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        _selectedAssetId = null;
        AssetSelected?.Invoke(null);
        InvalidateVisual();
    }

    public void ResetView()
    {
        _yaw = -0.65; _pitch = 0.55; _zoom = 1; _pan = new Vector();
        _isInteracting = false;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));
        DrawGrid(dc);
        if (_points.Count == 0 && _terrainLines.Count == 0)
        {
            DrawLabel(dc, "Load a LAS / LAZ analysis to inspect its 3D point cloud.", 18, 18);
            return;
        }

        var cosYaw = Math.Cos(_yaw); var sinYaw = Math.Sin(_yaw);
        var cosPitch = Math.Cos(_pitch); var sinPitch = Math.Sin(_pitch);
        var fit = Math.Min(Math.Max(ActualWidth - 100, 50), Math.Max(ActualHeight - 100, 50)) / _extent * _zoom;
        var cx = ActualWidth / 2 + _pan.X; var cy = ActualHeight / 2 + _pan.Y;
        var stride = _isInteracting ? Math.Max(1, (int)Math.Ceiling(_points.Count / (double)InteractivePointBudget)) : 1;
        if (ShowTerrain)
        {
            foreach (var line in _terrainLines)
                for (var i = 1; i < line.Count; i++)
                    dc.DrawLine(TerrainPen,
                        Project(line[i - 1], cosYaw, sinYaw, cosPitch, fit, cx, cy),
                        Project(line[i], cosYaw, sinYaw, cosPitch, fit, cx, cy));
        }

        var renderedCount = 0;
        for (var index = 0; index < _points.Count; index += stride)
        {
            var point = _points[index];
            if (point.Classification == 2 && !ShowGround) continue;
            if (point.Classification is 3 or 4 or 5 && !ShowVegetation) continue;
            var projected = Project(new CloudCoordinate(point.X, point.Y, point.Z), cosYaw, sinYaw, cosPitch, fit, cx, cy);
            if (!IsPointWithinViewport(projected)) continue;
            dc.DrawEllipse(GetPointBrush(point.Colour), null, projected, 1.6, 1.6);
            renderedCount++;
        }

        foreach (var asset in _assets)
        {
            if (!IsLayerVisible(asset.AssetType)) continue;
            if (asset.AssetType is "vegetation_observation" or "vegetation_change")
            {
                var position = Project(asset.Anchor, cosYaw, sinYaw, cosPitch, fit, cx, cy);
                if (IsPointWithinViewport(position))
                {
                    var colour = asset.Pen.Brush;
                    dc.DrawEllipse(colour, null, position, 3.8, 3.8);
                }
            }
            else
            {
                for (var i = 1; i < asset.Coordinates.Count; i++)
                {
                    var a = Project(asset.Coordinates[i - 1], cosYaw, sinYaw, cosPitch, fit, cx, cy);
                    var b = Project(asset.Coordinates[i], cosYaw, sinYaw, cosPitch, fit, cx, cy);
                    dc.DrawLine(asset.Pen, a, b);
                }
            }

            if (asset.AssetId == _selectedAssetId)
            {
                if (asset.AssetType is "vegetation_observation" or "vegetation_change")
                    dc.DrawEllipse(null, SelectedPen, Project(asset.Anchor, cosYaw, sinYaw, cosPitch, fit, cx, cy), 8, 8);
                else
                    for (var i = 1; i < asset.Coordinates.Count; i++)
                        dc.DrawLine(SelectedPen,
                            Project(asset.Coordinates[i - 1], cosYaw, sinYaw, cosPitch, fit, cx, cy),
                            Project(asset.Coordinates[i], cosYaw, sinYaw, cosPitch, fit, cx, cy));
            }
        }

        var detailLabel = stride > 1 ? $"{renderedCount:N0} preview points while moving • {_points.Count:N0} full detail on release" : $"{_points.Count:N0} points";
        DrawLabel(dc, $"{detailLabel} • {_assets.Count:N0} inspectable assets • {_terrainLines.Count:N0} terrain mesh lines", 14, 14);
        DrawAxis(dc);
    }

    private bool IsLayerVisible(string assetType) => assetType switch
    {
        "support_structure" => ShowSupports,
        "overhead_conductor" => ShowConductors,
        "vegetation_observation" => ShowVegetation,
        "vegetation_change" => ShowChanges,
        _ => true
    };

    private bool IsPointWithinViewport(Point point) => point.X >= -10 && point.X <= ActualWidth + 10 && point.Y >= -10 && point.Y <= ActualHeight + 10;

    private Point Project(CloudCoordinate coordinate, double cosYaw, double sinYaw, double cosPitch, double fit, double cx, double cy)
    {
        var x = coordinate.X - _centerX; var y = coordinate.Y - _centerY; var z = coordinate.Z - _centerZ;
        var rotatedX = x * cosYaw - y * sinYaw;
        var rotatedY = x * sinYaw + y * cosYaw;
        var screenY = rotatedY * cosPitch - z * Math.Sin(_pitch);
        return new Point(cx + rotatedX * fit, cy - screenY * fit);
    }

    private AssetInspection? FindAsset(Point screenPoint)
    {
        var fit = Math.Min(Math.Max(ActualWidth - 100, 50), Math.Max(ActualHeight - 100, 50)) / _extent * _zoom;
        var cx = ActualWidth / 2 + _pan.X; var cy = ActualHeight / 2 + _pan.Y;
        var cosYaw = Math.Cos(_yaw); var sinYaw = Math.Sin(_yaw); var cosPitch = Math.Cos(_pitch);
        InspectableAsset? nearest = null;
        var nearestDistance = HitTolerance;
        foreach (var asset in _assets)
        {
            if (!IsLayerVisible(asset.AssetType)) continue;
            if (asset.AssetType is "vegetation_observation" or "vegetation_change")
            {
                var position = Project(asset.Anchor, cosYaw, sinYaw, cosPitch, fit, cx, cy);
                var distance = (position - screenPoint).Length;
                if (distance < nearestDistance) { nearestDistance = distance; nearest = asset; }
                continue;
            }
            for (var i = 1; i < asset.Coordinates.Count; i++)
            {
                var a = Project(asset.Coordinates[i - 1], cosYaw, sinYaw, cosPitch, fit, cx, cy);
                var b = Project(asset.Coordinates[i], cosYaw, sinYaw, cosPitch, fit, cx, cy);
                var distance = DistanceToSegment(screenPoint, a, b);
                if (distance < nearestDistance) { nearestDistance = distance; nearest = asset; }
            }
        }
        return nearest is null ? null : new AssetInspection(nearest.AssetId, nearest.AssetType, nearest.Properties);
    }

    private static double DistanceToSegment(Point point, Point a, Point b)
    {
        var segment = b - a;
        var lengthSquared = segment.LengthSquared;
        if (lengthSquared <= 1e-9) return (point - a).Length;
        var t = Math.Clamp(Vector.Multiply(point - a, segment) / lengthSquared, 0, 1);
        return (point - (a + t * segment)).Length;
    }

    private Brush GetPointBrush(Color colour)
    {
        if (_brushCache.TryGetValue(colour, out var brush)) return brush;
        brush = CreateFrozenBrush(colour); _brushCache.Add(colour, brush); return brush;
    }

    private static SolidColorBrush CreateFrozenBrush(Color colour)
    {
        var brush = new SolidColorBrush(colour); brush.Freeze(); return brush;
    }

    private static Pen CreateFrozenPen(Color colour, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(colour), thickness); pen.Freeze(); return pen;
    }

    private void DrawGrid(DrawingContext dc)
    {
        for (var x = 0d; x < ActualWidth; x += 70) dc.DrawLine(GridPen, new Point(x, 0), new Point(x, ActualHeight));
        for (var y = 0d; y < ActualHeight; y += 70) dc.DrawLine(GridPen, new Point(0, y), new Point(ActualWidth, y));
    }

    private void DrawAxis(DrawingContext dc)
    {
        var origin = new Point(48, ActualHeight - 48);
        dc.DrawLine(AxisXPen, origin, new Point(origin.X + 28, origin.Y));
        dc.DrawLine(AxisYPen, origin, new Point(origin.X, origin.Y - 28));
        dc.DrawLine(AxisZPen, origin, new Point(origin.X + 18, origin.Y - 18));
        DrawLabel(dc, "X", origin.X + 30, origin.Y - 8); DrawLabel(dc, "Y", origin.X - 5, origin.Y - 43); DrawLabel(dc, "Z", origin.X + 20, origin.Y - 34);
    }

    private static void DrawLabel(DrawingContext dc, string value, double x, double y)
    {
        var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, LabelBrush,
            VisualTreeHelper.GetDpi(Application.Current.MainWindow ?? new Window()).PixelsPerDip);
        dc.DrawText(text, new Point(x, y));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        _dragButton = e.ChangedButton; _lastMouse = e.GetPosition(this); _mouseDownPosition = _lastMouse; _dragged = false;
        CaptureMouse(); e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragButton is null || e.LeftButton != MouseButtonState.Pressed && e.RightButton != MouseButtonState.Pressed) return;
        var current = e.GetPosition(this); var delta = current - _lastMouse; _lastMouse = current;
        if ((current - _mouseDownPosition).Length > 4) _dragged = true;
        if (_dragButton == MouseButton.Left)
        {
            _yaw += delta.X * 0.008; _pitch = Math.Clamp(_pitch + delta.Y * 0.008, -1.5, 1.5);
        }
        else _pan += (Vector)delta;
        _isInteracting = true; InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        var button = _dragButton;
        _dragButton = null; _isInteracting = false; ReleaseMouseCapture();
        if (button == MouseButton.Left && !_dragged)
        {
            var hit = FindAsset(e.GetPosition(this));
            _selectedAssetId = hit?.AssetId;
            AssetSelected?.Invoke(hit);
        }
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e); _dragButton = null; _isInteracting = false; InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.18 : 1 / 1.18), 0.05, 40);
        InvalidateVisual(); e.Handled = true;
    }

    private sealed record CloudPoint(double X, double Y, double Z, Color Colour, byte Classification);
    private sealed record CloudCoordinate(double X, double Y, double Z);
    private sealed record InspectableAsset(
        string AssetId, string AssetType, IReadOnlyList<CloudCoordinate> Coordinates,
        Pen Pen, CloudCoordinate Anchor, IReadOnlyDictionary<string, string> Properties);
}