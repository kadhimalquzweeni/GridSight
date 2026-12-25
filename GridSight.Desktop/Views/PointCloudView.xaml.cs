using Microsoft.Win32;
using System.Globalization;
using System.IO;
using Path = System.IO.Path;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Text.Json;
using GridSight.Desktop.Controls;

namespace GridSight.Desktop.Views;

public partial class PointCloudView : UserControl
{
    private readonly List<(double Chainage, double Elevation)> _profile = [];
    private string? _scenarioModelDirectory;
    private bool _loadingScenarios;
    private sealed record ScenarioOption(string Id, string Name, string Description, string ModelPath);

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
            PointCloudCanvas.ClearTerrainModel();
            PointCloudCanvas.ClearChangeModel();
            ClearScenarioManifest();
            _profile.Clear();
            DrawElevationProfile();
            PointCloudStatusText.Text = "No 3D preview found. Run a LiDAR analysis first.";
            return;
        }

        try
        {
            PointCloudCanvas.LoadPly(path);
            var directory = Path.GetDirectoryName(path)!;
            var networkPath = Path.Combine(directory, "network_model.json");
            if (File.Exists(networkPath))
            {
                PointCloudCanvas.LoadNetworkModel(networkPath);
                LoadScenarioManifest(directory);
                RefreshAssetRegister();
            }
            else
            {
                PointCloudCanvas.ClearNetworkModel();
                ClearScenarioManifest();
                RefreshAssetRegister();
            }

            var terrainPath = Path.Combine(directory, "terrain_model.json");
            if (File.Exists(terrainPath))
                PointCloudCanvas.LoadTerrainModel(terrainPath);
            else
                PointCloudCanvas.ClearTerrainModel();

            var changePath = Path.Combine(directory, "vegetation_change_model.json");
            if (File.Exists(changePath)) PointCloudCanvas.LoadChangeModel(changePath);
            else PointCloudCanvas.ClearChangeModel();
            RefreshAssetRegister();
            LoadElevationProfile(Path.Combine(directory, "elevation_profile.csv"));
            var scenarioLabel = ScenarioComboBox.SelectedItem is ScenarioOption selectedScenario ? $" • {selectedScenario.Name}" : string.Empty;
            PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points • {PointCloudCanvas.AssetCount:N0} inspectable assets • {PointCloudCanvas.TerrainLineCount:N0} terrain lines{scenarioLabel}";
        }
        catch (Exception exception)
        {
            PointCloudStatusText.Text = "Unable to load point cloud: " + exception.Message;
        }
    }

    private void LoadScenarioManifest(string directory)
    {
        var manifestPath = Path.Combine(directory, "conductor_scenarios.json");
        if (!File.Exists(manifestPath))
        {
            ClearScenarioManifest();
            return;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (!document.RootElement.TryGetProperty("scenarios", out var scenarios)
            || scenarios.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The conductor scenario manifest has no scenario list.");

        var options = scenarios.EnumerateArray().Select(item => new ScenarioOption(
            item.GetProperty("scenario_id").GetString() ?? string.Empty,
            item.GetProperty("scenario_name").GetString() ?? "Scenario",
            item.TryGetProperty("description", out var description) ? description.GetString() ?? string.Empty : string.Empty,
            item.GetProperty("model_path").GetString() ?? string.Empty)).ToArray();

        _scenarioModelDirectory = Path.GetFullPath(directory);
        _loadingScenarios = true;
        ScenarioComboBox.ItemsSource = options;
        ScenarioComboBox.DisplayMemberPath = nameof(ScenarioOption.Name);
        ScenarioComboBox.SelectedIndex = options.Length > 0 ? 0 : -1;
        ScenarioComboBox.IsEnabled = options.Length > 0;
        _loadingScenarios = false;
        if (ScenarioComboBox.SelectedItem is ScenarioOption selected)
            LoadScenarioModel(selected);
    }

    private void ClearScenarioManifest()
    {
        _loadingScenarios = true;
        ScenarioComboBox.ItemsSource = null;
        ScenarioComboBox.IsEnabled = false;
        _scenarioModelDirectory = null;
        _loadingScenarios = false;
    }

    private void ScenarioSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingScenarios || ScenarioComboBox.SelectedItem is not ScenarioOption selected)
            return;
        LoadScenarioModel(selected);
    }

    private void LoadScenarioModel(ScenarioOption scenario)
    {
        if (string.IsNullOrWhiteSpace(_scenarioModelDirectory))
            return;
        var root = Path.GetFullPath(_scenarioModelDirectory) + Path.DirectorySeparatorChar;
        var modelPath = Path.GetFullPath(Path.Combine(_scenarioModelDirectory, scenario.ModelPath));
        if (!modelPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The scenario model path escapes the analysis output directory.");
        PointCloudCanvas.LoadNetworkModel(modelPath);
        RefreshAssetRegister();
        PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points • {PointCloudCanvas.AssetCount:N0} assets • {scenario.Name}: {scenario.Description}";
    }

    private void LoadElevationProfile(string path)
    {
        _profile.Clear();
        if (!File.Exists(path))
        {
            TerrainProfileStatusText.Text = "No elevation profile found.";
            DrawElevationProfile();
            return;
        }

        var lines = File.ReadAllLines(path);
        if (lines.Length < 2)
        {
            TerrainProfileStatusText.Text = "Elevation profile contains no samples.";
            DrawElevationProfile();
            return;
        }

        var headers = lines[0].Split(',');
        var chainageIndex = Array.IndexOf(headers, "chainage_metres");
        var elevationIndex = Array.IndexOf(headers, "terrain_elevation_source_units");
        var corridorIndex = Array.IndexOf(headers, "corridor_id");
        var partIndex = Array.IndexOf(headers, "route_part");
        if (chainageIndex < 0 || elevationIndex < 0)
        {
            TerrainProfileStatusText.Text = "Elevation profile columns are not recognised.";
            DrawElevationProfile();
            return;
        }

        string? firstCorridor = null;
        string? firstPart = null;
        foreach (var line in lines.Skip(1))
        {
            var fields = line.Split(',');
            if (fields.Length <= Math.Max(chainageIndex, elevationIndex)) continue;
            if (corridorIndex >= 0 && fields.Length > corridorIndex)
            {
                firstCorridor ??= fields[corridorIndex];
                if (!string.Equals(fields[corridorIndex], firstCorridor, StringComparison.Ordinal)) continue;
            }
            if (partIndex >= 0 && fields.Length > partIndex)
            {
                firstPart ??= fields[partIndex];
                if (!string.Equals(fields[partIndex], firstPart, StringComparison.Ordinal)) continue;
            }
            if (double.TryParse(fields[chainageIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out var chainage)
                && double.TryParse(fields[elevationIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out var elevation)
                && double.IsFinite(chainage) && double.IsFinite(elevation))
                _profile.Add((chainage, elevation));
        }

        TerrainProfileStatusText.Text = _profile.Count == 0
            ? "No valid terrain samples are available."
            : $"{_profile.Count:N0} samples • {_profile.Min(item => item.Elevation):F2} to {_profile.Max(item => item.Elevation):F2} source Z units • first corridor route";
        DrawElevationProfile();
    }

    private void DrawElevationProfile()
    {
        if (TerrainProfileCanvas is null) return;
        TerrainProfileCanvas.Children.Clear();
        var width = TerrainProfileCanvas.ActualWidth;
        var height = TerrainProfileCanvas.ActualHeight;
        if (width < 80 || height < 45 || _profile.Count < 2) return;

        const double left = 52, right = 18, top = 12, bottom = 28;
        var plotWidth = width - left - right;
        var plotHeight = height - top - bottom;
        var minX = _profile.Min(item => item.Chainage);
        var maxX = _profile.Max(item => item.Chainage);
        var minY = _profile.Min(item => item.Elevation);
        var maxY = _profile.Max(item => item.Elevation);
        if (Math.Abs(maxX - minX) < 1e-9) maxX = minX + 1;
        if (Math.Abs(maxY - minY) < 1e-9) { minY -= 0.5; maxY += 0.5; }

        var axisPen = new Pen(Brushes.SlateGray, 1);
        TerrainProfileCanvas.Children.Add(new Line
        {
            X1 = left, Y1 = top, X2 = left, Y2 = top + plotHeight,
            Stroke = axisPen.Brush, StrokeThickness = 1
        });
        TerrainProfileCanvas.Children.Add(new Line
        {
            X1 = left, Y1 = top + plotHeight, X2 = left + plotWidth, Y2 = top + plotHeight,
            Stroke = axisPen.Brush, StrokeThickness = 1
        });

        var polyline = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(76, 190, 166)),
            StrokeThickness = 2.2,
            Points = new PointCollection(_profile.Select(item => new Point(
                left + (item.Chainage - minX) / (maxX - minX) * plotWidth,
                top + (maxY - item.Elevation) / (maxY - minY) * plotHeight)))
        };
        TerrainProfileCanvas.Children.Add(polyline);
        AddChartLabel($"Z {maxY:F2}", 4, top - 3);
        AddChartLabel($"Z {minY:F2}", 4, top + plotHeight - 14);
        AddChartLabel($"{minX:F0} m", left, top + plotHeight + 5);
        AddChartLabel($"{maxX:F0} m chainage", Math.Max(left + 10, left + plotWidth - 90), top + plotHeight + 5);
    }

    private void AddChartLabel(string text, double left, double top)
    {
        var label = new TextBlock { Text = text, FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(174, 191, 201)) };
        Canvas.SetLeft(label, left);
        Canvas.SetTop(label, top);
        TerrainProfileCanvas.Children.Add(label);
    }

    private void TerrainProfileCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawElevationProfile();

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
        SelectionTypeText.Text = asset.AssetType.Replace('_', ' ').ToUpperInvariant();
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
            ClearScenarioManifest();
            RefreshAssetRegister();
            PointCloudStatusText.Text = $"{PointCloudCanvas.PointCount:N0} points • {PointCloudCanvas.AssetCount:N0} inspectable assets";
        }
        catch (Exception exception)
        {
            PointCloudStatusText.Text = "Unable to load network model: " + exception.Message;
        }
    }

    private void OpenTerrain_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open GridSight terrain model",
            Filter = "GridSight terrain model (*.json)|*.json|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            PointCloudCanvas.LoadTerrainModel(dialog.FileName);
            PointCloudStatusText.Text = $"Loaded {PointCloudCanvas.TerrainLineCount:N0} terrain mesh lines";
        }
        catch (Exception exception)
        {
            PointCloudStatusText.Text = "Unable to load terrain model: " + exception.Message;
        }
    }

    private void OpenChanges_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Open GridSight vegetation change model", Filter = "GridSight change model (*.json)|*.json|All files (*.*)|*.*" };
        if (dialog.ShowDialog() != true) return;
        try { PointCloudCanvas.LoadChangeModel(dialog.FileName); RefreshAssetRegister(); PointCloudStatusText.Text = $"Loaded {PointCloudCanvas.AssetCount:N0} inspectable assets including survey changes"; }
        catch (Exception exception) { PointCloudStatusText.Text = "Unable to load vegetation change model: " + exception.Message; }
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
