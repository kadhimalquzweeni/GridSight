using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace GridSight.Desktop.Controls;

public sealed class PointCloudViewport : FrameworkElement
{
    private readonly List<CloudPoint> _points = [];
    private double _centerX, _centerY, _centerZ, _extent = 1;
    private double _yaw = -0.65, _pitch = 0.55, _zoom = 1;
    private Vector _pan;
    private Point _lastMouse;
    private MouseButton? _dragButton;

    public int PointCount => _points.Count;
    public event EventHandler? ViewChanged;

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
            var x = reader.ReadDouble();
            var y = reader.ReadDouble();
            var z = reader.ReadDouble();
            var red = reader.ReadByte();
            var green = reader.ReadByte();
            var blue = reader.ReadByte();
            var classification = reader.ReadByte();
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) continue;
            points.Add(new CloudPoint(x, y, z, Color.FromRgb(red, green, blue), classification));
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
        }

        _points.Clear();
        _points.AddRange(points);
        if (_points.Count > 0)
        {
            _centerX = (minX + maxX) / 2;
            _centerY = (minY + maxY) / 2;
            _centerZ = (minZ + maxZ) / 2;
            _extent = Math.Max(1, Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ)));
        }
        ResetView();
    }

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

    public void ResetView()
    {
        _yaw = -0.65;
        _pitch = 0.55;
        _zoom = 1;
        _pan = new Vector();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(10, 17, 23)), null, new Rect(0, 0, ActualWidth, ActualHeight));
        DrawGrid(dc);
        if (_points.Count == 0)
        {
            DrawLabel(dc, "Load a LAS / LAZ analysis to inspect its 3D point cloud.", 18, 18);
            return;
        }

        var cosYaw = Math.Cos(_yaw); var sinYaw = Math.Sin(_yaw);
        var cosPitch = Math.Cos(_pitch); var sinPitch = Math.Sin(_pitch);
        var fit = Math.Min(Math.Max(ActualWidth - 100, 50), Math.Max(ActualHeight - 100, 50)) / _extent * _zoom;
        var cx = ActualWidth / 2 + _pan.X;
        var cy = ActualHeight / 2 + _pan.Y;
        foreach (var point in _points)
        {
            var x = point.X - _centerX;
            var y = point.Y - _centerY;
            var z = point.Z - _centerZ;
            var rotatedX = x * cosYaw - y * sinYaw;
            var rotatedY = x * sinYaw + y * cosYaw;
            var screenY = rotatedY * cosPitch - z * sinPitch;
            var depth = rotatedY * sinPitch + z * cosPitch;
            var px = cx + rotatedX * fit;
            var py = cy - screenY * fit;
            if (px < -3 || px > ActualWidth + 3 || py < -3 || py > ActualHeight + 3) continue;
            var shade = Math.Clamp(0.72 + (depth / _extent) * 0.35, 0.45, 1.15);
            var colour = Color.FromRgb((byte)Math.Clamp(point.Colour.R * shade, 0, 255),
                (byte)Math.Clamp(point.Colour.G * shade, 0, 255),
                (byte)Math.Clamp(point.Colour.B * shade, 0, 255));
            dc.DrawEllipse(new SolidColorBrush(colour), null, new Point(px, py), 1.6, 1.6);
        }

        DrawLabel(dc, $"{_points.Count:N0} points  •  drag: orbit  •  right-drag: pan  •  wheel: zoom", 14, 14);
        DrawAxis(dc);
    }

    private void DrawGrid(DrawingContext dc)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(27, 43, 53)), 1);
        pen.Freeze();
        for (var x = 0d; x < ActualWidth; x += 70) dc.DrawLine(pen, new Point(x, 0), new Point(x, ActualHeight));
        for (var y = 0d; y < ActualHeight; y += 70) dc.DrawLine(pen, new Point(0, y), new Point(ActualWidth, y));
    }

    private void DrawAxis(DrawingContext dc)
    {
        var origin = new Point(48, ActualHeight - 48);
        var penX = new Pen(new SolidColorBrush(Color.FromRgb(214, 112, 100)), 2);
        var penY = new Pen(new SolidColorBrush(Color.FromRgb(84, 185, 135)), 2);
        var penZ = new Pen(new SolidColorBrush(Color.FromRgb(100, 160, 220)), 2);
        dc.DrawLine(penX, origin, new Point(origin.X + 28, origin.Y));
        dc.DrawLine(penY, origin, new Point(origin.X, origin.Y - 28));
        dc.DrawLine(penZ, origin, new Point(origin.X + 18, origin.Y - 18));
        DrawLabel(dc, "X", origin.X + 30, origin.Y - 8);
        DrawLabel(dc, "Y", origin.X - 5, origin.Y - 43);
        DrawLabel(dc, "Z", origin.X + 20, origin.Y - 34);
    }

    private static void DrawLabel(DrawingContext dc, string value, double x, double y)
    {
        var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, new SolidColorBrush(Color.FromRgb(177, 195, 205)),
            VisualTreeHelper.GetDpi(Application.Current.MainWindow ?? new Window()).PixelsPerDip);
        dc.DrawText(text, new Point(x, y));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        _dragButton = e.ChangedButton;
        _lastMouse = e.GetPosition(this);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragButton is null || e.LeftButton != MouseButtonState.Pressed && e.RightButton != MouseButtonState.Pressed) return;
        var current = e.GetPosition(this);
        var delta = current - _lastMouse;
        _lastMouse = current;
        if (_dragButton == MouseButton.Left)
        {
            _yaw += delta.X * 0.008;
            _pitch = Math.Clamp(_pitch + delta.Y * 0.008, -1.5, 1.5);
        }
        else
        {
            _pan += (Vector)delta;
        }
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        _dragButton = null;
        ReleaseMouseCapture();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.18 : 1 / 1.18), 0.05, 40);
        InvalidateVisual();
        e.Handled = true;
    }

    private sealed record CloudPoint(double X, double Y, double Z, Color Colour, byte Classification);
}
