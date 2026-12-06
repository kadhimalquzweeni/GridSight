using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Text.Json;
using GridSight.Desktop.Controls;

namespace GridSight.Desktop.Views;

public partial class PointCloudView : UserControl
{
    public PointCloudView()
    {
        InitializeComponent();
        PointCloudCanvas.AssetSelected += ShowSelectedAsset;
    }

    public void LoadPreview(string path)
    {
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
                RefreshAssetRegister();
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

    private void ShowSelectedAsset(AssetInspection? asset)
    {
        if (asset is null)
        {
            SelectionTitleText.Text = "Nothing selected";
            SelectionTypeText.Text = "Click a support, conductor or vegetation observation in the viewer.";
            SelectionDetailsText.Text = "Asset attributes will appear here.";
            return;
        }

        if (AssetRegisterList.SelectedItem is not AssetInspection selected || selected.AssetId != asset.AssetId)
            AssetRegisterList.SelectedItem = AssetRegisterList.Items.Cast<AssetInspection>().FirstOrDefault(item => item.AssetId == asset.AssetId);
        SelectionTitleText.Text = asset.AssetId;
        SelectionTypeText = asset.AssetType.Replace('_', ' ').ToUpperInvariant();
        SelectionDetailsText.Text = string.Join(Environment.NewLine,
            asset.Properties.Where(pair => !pair.Key.Equals("asset_id", StringComparison.OrdinalIgnoreCase)
                && !pair.Key.Equals("vegetation_point_id", StringComparison.OrdinalIgnoreCase))
                .Select(pair => $"{FormatLabel(pair.Key)}: {pair.Value}"));
    }

    private static string FormatLabel(string value) =>
        string.Concat(value.Select((character, index) =>
            index > 0 && char.IsUpper(character) ? " " + character : character.ToString()));

    private void RefreshAssetRegister(string? search = null)
    {
        var query = (search ?? AssetSearchBox.Text).Trim();
        var assets = PointCloudCanvas.GetInspectableAssets();
        AssetRegisterList.ItemsSource = string.IsNullOrWhiteSpace(query)
            ? assets
            : assets.Where(asset => asset.AssetId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || asset.AssetType.Contains(query, StringComparison.OrdinalIgnoreCase)
                || asset.Properties.Any(property => property.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || property.Value.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private void AssetSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (AssetRegisterList is null || PointCloudCanvas is null) return;
        RefreshAssetRegister(AssetSearchBox.Text);
    }

    private void AssetRegisterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AssetRegisterList.SelectedItem is AssetInspection asset && asset.AssetId != PointCloudCanvas.SelectedAssetId)
            PointCloudCanvas.SelectAsset(asset.AssetId);
    }

    private void ExportSelectedAsset_Click(object sender, RoutedEventArgs e)
    {
        var selected = PointCloudCanvas.GetInspectableAssets()
            .FirstOrDefault(asset => asset.AssetId == PointCloudCanvas.SelectedAssetId);
        if (selected is null)
        {
            PointCloudStatusText.Text = "Select an asset before exporting its details.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export selected GridSight asset",
            FileName = $"{selected.AssetId}.json",
            Filter = "JSON file (*.json)|*.json"
        };
        if (dialog.ShowDialog() != true) return;
        var export = new
        {
            selected.AssetId,
            selected.AssetType,
            Attributes = selected.Properties,
            Notice = "Synthetic educational data only. Not an engineering or electrical safety assessment."
        };
        File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true }));
        PointCloudStatusText.Text = $"Exported {selected.AssetId} to {dialog.FileName}";
    }

    private void Layer_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox checkBox || checkBox.Tag is not string layer || PointCloudCanvas is null) return;
        PointCloudCanvas.SetLayerVisibility(layer, checkBox.IsChecked == true);
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        PointCloudCanvas.ClearSelection();
        AssetRegisterList.SelectedItem = null;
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
            RefreshAssetRegister();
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