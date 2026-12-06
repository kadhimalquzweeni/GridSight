using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace GridSight.Desktop.Controls;

public sealed class MapFeatureSelectionEventArgs(
    string layerName,
    string geometryType,
    IReadOnlyDictionary<string, string> properties) : EventArgs
{
    public string LayerName { get; } = layerName;
    public string GeometryType { get; } = geometryType;
    public IReadOnlyDictionary<string, string> Properties { get; } = properties;
}

public sealed class MapViewport : FrameworkElement
{
    private const double EarthRadius = 6378137d;
    private readonly List<MapLayer> _layers = [];
    private double _centerX;
    private double _centerY;
    private double _scale = 1d;
    private bool _hasExtent;
    private bool _isDragging;
    private Point _lastMousePosition;
    private Point _mouseDownPosition;
    private bool _dragged;

    public event EventHandler<MapFeatureSelectionEventArgs?>? FeatureSelected;

    public int FeatureCount => _layers.Sum(layer => layer.Features.Count);

    public MapViewport()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
        SnapsToDevicePixels = true;
    }

    public void ClearLayers()
    {
        _layers.Clear();
        _hasExtent = false;
        _selectedFeature = null;
        FeatureSelected?.Invoke(this, null);
        InvalidateVisual();
    }

    public void AddGeoJsonLayer(string name, string path, Color stroke, Color fill, bool visible = true, int maximumFeatures = 20000, bool classifyPointCloudClasses = false, bool classifyVegetationChanges = false)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("GeoJSON layer was not found.", path);

        if (maximumFeatures is < 1 or > 100000)
            throw new ArgumentOutOfRangeException(nameof(maximumFeatures), "Map feature limit must be between 1 and 100,000.");

        using var source = File.OpenRead(path);
        using var document = JsonDocument.Parse(source);
        var root = document.RootElement;
        var features = new List<MapFeature>();

        if (root.TryGetProperty("type", out var rootType) &&
            rootType.GetString() == "FeatureCollection" &&
            root.TryGetProperty("features", out var featureArray) &&
            featureArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var feature in featureArray.EnumerateArray())
            {
                if (features.Count >= maximumFeatures) break;
                AddFeature(feature, features);
            }
        }
        else if (root.TryGetProperty("type", out rootType) && rootType.GetString() == "Feature")
        {
            AddFeature(root, features);
        }
        else
        {
            throw new InvalidDataException("The selected GeoJSON must contain a FeatureCollection or Feature.");
        }

        var layer = new MapLayer(name, new SolidColorBrush(stroke), new SolidColorBrush(fill), visible, features, classifyPointCloudClasses, classifyVegetationChanges);
        layer.Stroke.Freeze();
        layer.Fill.Freeze();
        _layers.Add(layer);

        foreach (var feature in features)
        {
            foreach (var point in feature.ProjectedPoints)
            {
                if (!_hasExtent)
                {
                    _minX = _maxX = point.X;
                    _minY = _maxY = point.Y;
                    _hasExtent = true;
                }
                else
                {
                    _minX = Math.Min(_minX, point.X);
                    _maxX = Math.Max(_maxX, point.X);
                    _minY = Math.Min(_minY, point.Y);
                    _maxY = Math.Max(_maxY, point.Y);
                }
            }
        }

        InvalidateVisual();
    }

    private double _minX;
    private double _minY;
    private double _maxX;
    private double _maxY;

    private static void AddFeature(JsonElement featureElement, ICollection<MapFeature> target)
    {
        if (!featureElement.TryGetProperty("geometry", out var geometry) ||
            geometry.ValueKind != JsonValueKind.Object ||
            !geometry.TryGetProperty("type", out var typeElement) ||
            !geometry.TryGetProperty("coordinates", out var coordinates))
            return;

        var type = typeElement.GetString() ?? "Unknown";
        var projectedPoints = new List<Point>();
        CollectProjectedPoints(coordinates, projectedPoints);
        if (projectedPoints.Count == 0) return;

        var properties = featureElement.TryGetProperty("properties", out var propertiesElement) &&
                         propertiesElement.ValueKind == JsonValueKind.Object
            ? propertiesElement.Clone()
            : System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string>());

        target.Add(new MapFeature(type, coordinates.Clone(), properties, projectedPoints));
    }

    private static void CollectProjectedPoints(JsonElement element, ICollection<Point> points)
    {
        if (element.ValueKind != JsonValueKind.Array) return;

        if (element.GetArrayLength() >= 2 &&
            element[0].ValueKind == JsonValueKind.Number &&
            element[1].ValueKind == JsonValueKind.Number)
        {
            if (TryProject(element[0].GetDouble(), element[1].GetDouble(), out var projected))
                points.Add(projected);
            return;
        }

        foreach (var child in element.EnumerateArray())
            CollectProjectedPoints(child, points);
    }

    private static bool TryProject(double longitude, double latitude, out Point point)
    {
        point = default;
        if (!double.IsFinite(longitude) || !double.IsFinite(latitude) ||
            longitude is < -180 or > 180 || latitude is < -90 or > 90)
            return false;

        var clampedLatitude = Math.Clamp(latitude, -85.05112878, 85.05112878);
        var x = EarthRadius * longitude * Math.PI / 180d;
        var y = EarthRadius * Math.Log(Math.Tan(Math.PI / 4d + clampedLatitude * Math.PI / 360d));
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        point = new Point(x, y);
        return true;
    }

    public void SetLayerVisibility(string name, bool visible)
    {
        var layer = _layers.FirstOrDefault(item => item.Name == name);
        if (layer is null) return;
        layer.Visible = visible;
        InvalidateVisual();
    }

    public bool IsLayerVisible(string name) =>
        _layers.FirstOrDefault(item => item.Name == name)?.Visible ?? false;

    public void FitToData()
    {
        if (!_hasExtent || ActualWidth <= 1 || ActualHeight <= 1) return;

        _centerX = (_minX + _maxX) / 2d;
        _centerY = (_minY + _maxY) / 2d;
        var width = Math.Max(_maxX - _minX, 10d);
        var height = Math.Max(_maxY - _minY, 10d);
        _scale = Math.Min((ActualWidth - 100d) / width, (ActualHeight - 100d) / height);
        _scale = Math.Clamp(_scale, 0.0000001d, 100000d);
        InvalidateVisual();
    }

    public void ZoomIn() => ZoomAt(new Point(ActualWidth / 2d, ActualHeight / 2d), 1.5d);
    public void ZoomOut() => ZoomAt(new Point(ActualWidth / 2d, ActualHeight / 2d), 1d / 1.5d);

    private void ZoomAt(Point screenPoint, double factor)
    {
        if (!_hasExtent || _scale <= 0) return;
        var worldX = _centerX + (screenPoint.X - ActualWidth / 2d) / _scale;
        var worldY = _centerY - (screenPoint.Y - ActualHeight / 2d) / _scale;
        _scale = Math.Clamp(_scale * factor, 0.0000001d, 100000d);
        _centerX = worldX - (screenPoint.X - ActualWidth / 2d) / _scale;
        _centerY = worldY + (screenPoint.Y - ActualHeight / 2d) / _scale;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        drawingContext.DrawRectangle(new SolidColorBrush(Color.FromRgb(13, 21, 27)), null, bounds);

        if (!_hasExtent || ActualWidth <= 1 || ActualHeight <= 1)
        {
            DrawMessage(drawingContext, "Load a corridor and analysis output to view spatial features.");
            return;
        }

        DrawGrid(drawingContext);
        foreach (var layer in _layers.Where(item => item.Visible))
        {
            foreach (var feature in layer.Features)
            {
                var geometry = BuildScreenGeometry(feature);
                if (geometry is null) continue;

                var selected = ReferenceEquals(feature, _selectedFeature);
                var featureStroke = layer.Stroke;
                var featureFill = layer.Fill;
                if (layer.ClassifyPointCloudClasses && feature.GeometryType.Contains("Point", StringComparison.Ordinal)
                    && TryGetClassification(feature.Properties, out var classification))
                {
                    featureStroke = GetClassificationBrush(classification);
                    featureFill = featureStroke;
                }
                else if (layer.ClassifyVegetationChanges && feature.GeometryType.Contains("Point", StringComparison.Ordinal)
                    && TryGetChangeType(feature.Properties, out var changeType))
                {
                    featureStroke = GetChangeBrush(changeType);
                    featureFill = featureStroke;
                }
                var pen = selected
                    ? new Pen(new SolidColorBrush(Color.FromRgb(255, 211, 112)), 3d)
                    : new Pen(featureStroke, feature.GeometryType.Contains("Point", StringComparison.Ordinal) ? 1d : 2d);
                if (selected) pen.Freeze();

                Brush? fill = feature.GeometryType.Contains("Polygon", StringComparison.Ordinal)
                    ? featureFill
                    : feature.GeometryType.Contains("Point", StringComparison.Ordinal) ? featureFill : null;

                drawingContext.DrawGeometry(fill, pen, geometry);
            }
        }

        DrawScaleHint(drawingContext);
    }

    private static readonly Brush Class3Brush = CreateFrozenBrush(Color.FromRgb(94, 190, 117));
    private static readonly Brush Class4Brush = CreateFrozenBrush(Color.FromRgb(230, 178, 75));
    private static readonly Brush Class5Brush = CreateFrozenBrush(Color.FromRgb(225, 100, 88));
    private static readonly Brush OtherClassBrush = CreateFrozenBrush(Color.FromRgb(150, 171, 181));
    private static readonly Brush NewChangeBrush = CreateFrozenBrush(Color.FromRgb(72, 190, 230));
    private static readonly Brush RemovedChangeBrush = CreateFrozenBrush(Color.FromRgb(160, 160, 170));
    private static readonly Brush GrowthChangeBrush = CreateFrozenBrush(Color.FromRgb(239, 91, 83));
    private static readonly Brush ReductionChangeBrush = CreateFrozenBrush(Color.FromRgb(85, 190, 130));
    private static readonly Brush StableChangeBrush = CreateFrozenBrush(Color.FromRgb(226, 184, 86));

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush GetClassificationBrush(int classification) => classification switch
    {
        3 => Class3Brush,
        4 => Class4Brush,
        5 => Class5Brush,
        _ => OtherClassBrush
    };

    private static Brush GetChangeBrush(string changeType) => changeType switch
    {
        "new" => NewChangeBrush,
        "removed" => RemovedChangeBrush,
        "growth" => GrowthChangeBrush,
        "reduction" => ReductionChangeBrush,
        _ => StableChangeBrush
    };

    private static bool TryGetChangeType(JsonElement properties, out string changeType)
    {
        changeType = string.Empty;
        if (!properties.TryGetProperty("change_type", out var value)
            || value.ValueKind != JsonValueKind.String)
            return false;
        changeType = value.GetString()?.ToLowerInvariant() ?? string.Empty;
        return changeType is "new" or "removed" or "growth" or "reduction" or "stable";
    }

    private static bool TryGetClassification(JsonElement properties, out int classification)
    {
        classification = 0;
        foreach (var name in new[] { "classification", "class_code" })
        {
            if (properties.TryGetProperty(name, out var value)
                && (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out classification)
                    || value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out classification)))
                return true;
        }
        return false;
    }

    private MapFeature? _selectedFeature;

    private void DrawGrid(DrawingContext context)
    {
        var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(28, 43, 52)), 1);
        gridPen.Freeze();
        const double spacing = 80d;
        for (var x = 0d; x <= ActualWidth; x += spacing)
            context.DrawLine(gridPen, new Point(x, 0), new Point(x, ActualHeight));
        for (var y = 0d; y <= ActualHeight; y += spacing)
            context.DrawLine(gridPen, new Point(0, y), new Point(ActualWidth, y));
    }

    private void DrawScaleHint(DrawingContext context)
    {
        var text = new FormattedText(
            "WGS84  •  Web Mercator view",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            10,
            new SolidColorBrush(Color.FromRgb(150, 171, 181)),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        context.DrawText(text, new Point(12, ActualHeight - text.Height - 10));
    }

    private void DrawMessage(DrawingContext context, string message)
    {
        var text = new FormattedText(
            message,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            13,
            new SolidColorBrush(Color.FromRgb(176, 192, 202)),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        context.DrawText(text, new Point(24, Math.Max(24, ActualHeight / 2d - text.Height / 2d)));
    }

    private Geometry? BuildScreenGeometry(MapFeature feature)
    {
        var type = feature.GeometryType;
        if (type == "Point")
        {
            if (!TryReadScreenPoint(feature.Coordinates, out var point)) return null;
            return new EllipseGeometry(point, 6, 6);
        }

        if (type == "MultiPoint")
        {
            var group = new GeometryGroup();
            foreach (var coordinate in feature.Coordinates.EnumerateArray())
            {
                if (TryReadScreenPoint(coordinate, out var point))
                    group.Children.Add(new EllipseGeometry(point, 5, 5));
            }
            return group;
        }

        if (type == "LineString")
            return BuildPath(feature.Coordinates, false, false);

        if (type == "MultiLineString")
        {
            var group = new GeometryGroup();
            foreach (var line in feature.Coordinates.EnumerateArray())
                group.Children.Add(BuildPath(line, false, false));
            return group;
        }

        if (type == "Polygon")
            return BuildPolygon(feature.Coordinates);

        if (type == "MultiPolygon")
        {
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            foreach (var polygon in feature.Coordinates.EnumerateArray())
                group.Children.Add(BuildPolygon(polygon));
            return group;
        }

        return null;
    }

    private Geometry BuildPolygon(JsonElement rings)
    {
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        foreach (var ring in rings.EnumerateArray())
            group.Children.Add(BuildPath(ring, true, true));
        return group;
    }

    private Geometry BuildPath(JsonElement coordinates, bool closed, bool filled)
    {
        var points = new List<Point>();
        foreach (var coordinate in coordinates.EnumerateArray())
            if (TryReadScreenPoint(coordinate, out var point))
                points.Add(point);

        if (points.Count == 0) return Geometry.Empty;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], filled, closed);
            if (points.Count > 1)
                context.PolyLineTo(points.Skip(1).ToArray(), true, true);
        }
        geometry.Freeze();
        return geometry;
    }

    private bool TryReadScreenPoint(JsonElement coordinate, out Point screenPoint)
    {
        screenPoint = default;
        if (coordinate.ValueKind != JsonValueKind.Array || coordinate.GetArrayLength() < 2 ||
            coordinate[0].ValueKind != JsonValueKind.Number || coordinate[1].ValueKind != JsonValueKind.Number ||
            !TryProject(coordinate[0].GetDouble(), coordinate[1].GetDouble(), out var projected))
            return false;

        screenPoint = ToScreen(projected);
        return true;
    }

    private Point ToScreen(Point world) =>
        new(ActualWidth / 2d + (world.X - _centerX) * _scale,
            ActualHeight / 2d - (world.Y - _centerY) * _scale);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomAt(e.GetPosition(this), e.Delta > 0 ? 1.2d : 1d / 1.2d);
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Left) return;
        Focus();
        _isDragging = true;
        _dragged = false;
        _lastMousePosition = _mouseDownPosition = e.GetPosition(this);
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(this);
        var delta = position - _lastMousePosition;
        if (Math.Abs(position.X - _mouseDownPosition.X) + Math.Abs(position.Y - _mouseDownPosition.Y) > 4)
            _dragged = true;
        if (_dragged && _scale > 0)
        {
            _centerX -= delta.X / _scale;
            _centerY += delta.Y / _scale;
            InvalidateVisual();
        }
        _lastMousePosition = position;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != MouseButton.Left || !_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();
        Cursor = Cursors.Cross;
        if (!_dragged)
            SelectFeature(e.GetPosition(this));
        e.Handled = true;
    }

    private void SelectFeature(Point position)
    {
        MapFeature? selected = null;
        string? selectedLayer = null;

        foreach (var layer in _layers.Where(item => item.Visible).Reverse())
        {
            foreach (var feature in layer.Features.AsEnumerable().Reverse())
            {
                var geometry = BuildScreenGeometry(feature);
                if (geometry is null) continue;
                var hit = geometry.FillContains(position) ||
                          geometry.StrokeContains(new Pen(Brushes.White, 12d), position);
                if (!hit) continue;
                selected = feature;
                selectedLayer = layer.Name;
                break;
            }
            if (selected is not null) break;
        }

        _selectedFeature = selected;
        InvalidateVisual();
        FeatureSelected?.Invoke(this, selected is null || selectedLayer is null
            ? null
            : new MapFeatureSelectionEventArgs(selectedLayer, selected.GeometryType, ReadProperties(selected.Properties)));
    }

    private static IReadOnlyDictionary<string, string> ReadProperties(JsonElement properties)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties.EnumerateObject())
        {
            values[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                JsonValueKind.Null => "null",
                JsonValueKind.Undefined => string.Empty,
                _ => property.Value.ToString()
            };
        }
        return values;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_isDragging) Cursor = Cursors.Cross;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_hasExtent && sizeInfo.NewSize.Width > 1 && sizeInfo.NewSize.Height > 1)
            FitToData();
    }

    private sealed class MapLayer(
        string name,
        Brush stroke,
        Brush fill,
        bool visible,
        List<MapFeature> features,
        bool classifyPointCloudClasses,
        bool classifyVegetationChanges)
    {
        public string Name { get; } = name;
        public Brush Stroke { get; } = stroke;
        public Brush Fill { get; } = fill;
        public bool Visible { get; set; } = visible;
        public List<MapFeature> Features { get; } = features;
        public bool ClassifyPointCloudClasses { get; } = classifyPointCloudClasses;
        public bool ClassifyVegetationChanges { get; } = classifyVegetationChanges;
    }

    private sealed record MapFeature(
        string GeometryType,
        JsonElement Coordinates,
        JsonElement Properties,
        List<Point> ProjectedPoints);
}
