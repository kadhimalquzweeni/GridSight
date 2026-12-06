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
            PointCloudCanvas.ClearNetworkModel();
            PointCloudStatusText.Text = "No 3D preview found. Run a LiDAR analysis first.";
            return;
        }

        try
        {
            PointCloudCanvas.LoadPly(path);
            var networkPath = Path.Combine(Path.GetDirectoryName(path)!, "network_model.json");
            if (File.Exists(networkPath))
            {
                PointCloudCanvas.LoadNetworkModel(networkPath);
                PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points  •  {PointCloudCanvas.NetworkLineCount:N0} network lines loaded";
            }
            else
            {
                PointCloudCanvas.ClearNetworkModel();
                PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points loaded  •  No network model found";
            }
        }
        catch (Exception exception)
        {
            PointCloudStatusText.Text = "Unable to load point cloud: " + exception.Message;
        }
    }

    private void ResetView_Click(object sender, RoutedEventArgs e) => PointCloudCanvas.ResetView();

    private void OpenNetwork_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open GridSight synthetic network model",
            Filter = "GridSight network model (*.json)|*.json|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            PointCloudCanvas.LoadNetworkModel(dialog.FileName);
            PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points  •  {PointCloudCanvas.NetworkLineCount:N0} network lines loaded";
        }
        catch (Exception exception)
        {
            PointCloudStatusText.Text = "Unable to load network model: " + exception.Message;
        }
    }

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