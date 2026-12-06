using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace GridSight.Desktop.Views;

public partial class PointCloudView : UserControl
{
    private string? _previewPath;

    public PointCloudView()
    {
        InitializeComponent();
        PointCloudCanvas.AssetSelected += ShowSelectedAsset;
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
                PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points • {PointCloudCanvas.AssetCount:N0} inspectable assets";
            }
            else
            {
                PointCloudCanvas.ClearNetworkModel();
                PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points loaded • No network model found";
            }
        }
        catch (Exception exception)
        {
            PointCloudStatusText.Text = "Unable to load point cloud: " + exception.Message;
        }
    }

    private void ShowSelectedAsset(Controls.AssetInspection? asset)
    {
        if (asset is null)
        {
            SelectionTitleText.Text = "Nothing selected";
            SelectionTypeText.Text = "Click a support, conductor or vegetation observation in the viewer.";
            SelectionDetailsText.Text = "Asset attributes will appear here.";
            return;
        }

        SelectionTitleText.Text = asset.AssetId;
        SelectionTypeText.Text = asset.AssetType.Replace('_', ' ').ToUpperInvariant();
        SelectionDetailsText.Text = string.Join(Environment.NewLine,
            asset.Properties.Where(pair => !pair.Key.Equals("asset_id", StringComparison.OrdinalIgnoreCase)
                && !pair.Key.Equals("vegetation_point_id", StringComparison.OrdinalIgnoreCase))
                .Select(pair => $"{FormatLabel(pair.Key)}: {pair.Value}"));
    }

    private static string FormatLabel(string value) =>
        string.Concat(value.Select((character, index) =>
            index > 0 && char.IsUpper(character) ? " " + character : character.ToString()));

    private void Layer_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox checkBox || checkBox.Tag is not string layer || PointCloudCanvas is null) return;
        PointCloudCanvas.SetLayerVisibility(layer, checkBox.IsChecked == true);
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        PointCloudCanvas.ClearSelection();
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
            PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points • {PointCloudCanvas.AssetCount:N0} inspectable assets";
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