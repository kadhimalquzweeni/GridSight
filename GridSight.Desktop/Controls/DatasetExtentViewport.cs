using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GridSight.Desktop.Controls;

public sealed record DatasetExtent(string Name, double MinX, double MinY, double MaxX, double MaxY, bool IsSelected);

public sealed class DatasetExtentViewport : FrameworkElement
{
    private IReadOnlyList<DatasetExtent> _extents = [];
    private string _crs = "No dataset selected";
    private string _units = string.Empty;

    public DatasetExtentViewport()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public void SetExtents(IEnumerable<DatasetExtent> extents, string crs, string units)
    {
        _extents = extents.ToArray();
        _crs = crs;
        _units = units;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(13, 21, 27)), null, new Rect(0, 0, ActualWidth, ActualHeight));
        var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(28, 43, 52)), 1);
        gridPen.Freeze();
        for (var x = 0d; x < ActualWidth; x += 64) dc.DrawLine(gridPen, new Point(x, 0), new Point(x, ActualHeight));
        for (var y = 0d; y < ActualHeight; y += 64) dc.DrawLine(gridPen, new Point(0, y), new Point(ActualWidth, y));

        if (_extents.Count == 0 || ActualWidth < 20 || ActualHeight < 20)
        {
            DrawText(dc, "Select a dataset with spatial metadata to inspect its coverage.", 13, new Point(18, Math.Max(18, ActualHeight / 2 - 10)), Color.FromRgb(176, 192, 202));
            return;
        }

        var minX = _extents.Min(e => e.MinX); var maxX = _extents.Max(e => e.MaxX);
        var minY = _extents.Min(e => e.MinY); var maxY = _extents.Max(e => e.MaxY);
        var spanX = Math.Max(maxX - minX, 1e-9); var spanY = Math.Max(maxY - minY, 1e-9);
        const double margin = 42;
        var scale = Math.Min(Math.Max(1, ActualWidth - margin * 2) / spanX, Math.Max(1, ActualHeight - margin * 2) / spanY);
        var drawWidth = spanX * scale; var drawHeight = spanY * scale;
        var offsetX = (ActualWidth - drawWidth) / 2; var offsetY = (ActualHeight - drawHeight) / 2;
        foreach (var extent in _extents)
        {
            var left = offsetX + (extent.MinX - minX) * scale;
            var top = ActualHeight - offsetY - (extent.MaxY - minY) * scale;
            var width = Math.Max(2, (extent.MaxX - extent.MinX) * scale);
            var height = Math.Max(2, (extent.MaxY - extent.MinY) * scale);
            var rect = new Rect(left, top, width, height);
            var stroke = extent.IsSelected ? Color.FromRgb(57, 182, 165) : Color.FromRgb(214, 154, 80);
            var fill = extent.IsSelected ? Color.FromArgb(45, 57, 182, 165) : Color.FromArgb(25, 214, 154, 80);
            var pen = new Pen(new SolidColorBrush(stroke), extent.IsSelected ? 2.8 : 1.4);
            pen.Freeze();
            dc.DrawRectangle(new SolidColorBrush(fill), pen, rect);
            DrawText(dc, extent.Name, 10, new Point(left + 3, Math.Max(3, top - 15)), stroke);
        }
        DrawText(dc, _crs + "  •  " + _units, 10, new Point(10, ActualHeight - 20), Color.FromRgb(176, 192, 202));
    }

    private void DrawText(DrawingContext dc, string text, double size, Point position, Color color)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size, new SolidColorBrush(color), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(formatted, position);
    }
}
