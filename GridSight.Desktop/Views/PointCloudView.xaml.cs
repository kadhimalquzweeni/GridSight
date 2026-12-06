using Microsoft.Win32;
using System.IO;
using System.Windows;

namespace GridSight.Desktop.Views;

public partial class PointCloudView : System.Windows.Controls.UserControl
{
    private string? _previewPath;

    public PointCloudView()
    {
        InitializeComponent();
    }

    public void LoadPreview(string path)
    {
        _previewPath = path;
        if (!File.Exists(path))
        {
            PointCloudStatusText.Text = "No 3D preview found. Run a LiDAR analysis first.";
            return;
        }

        try
        {
            PointCloudCanvas.LoadPly(path);
            PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points loaded  •  {path}";
        }
        catch (Exception exception)
        {
            PointCloudStatusText.Text = "Unable to load point cloud: " + exception.Message;
        }
    }

    private void ResetView_Click(object sender, RoutedEventArgs e) => PointCloudCanvas.ResetView();

    private void OpenPly_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open GridSight PLY point cloud",
            Filter = "PLY point clouds (*.ply)|*.ply|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true) LoadPreview(dialog.FileName);
    }
}