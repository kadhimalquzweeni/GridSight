using System.IO;
using System.Windows;
using System.Windows.Media;

namespace GridSight.Desktop.Views;

public partial class MapView : System.Windows.Controls.UserControl
{
    private const string CorridorLayerName = "Corridor";
    private const string ObservationLayerName = "Observations";
    private const string WorkPlanLayerName = "Vegetation work plan";
    private const string IntelligenceLayerName = "Network vegetation intelligence";
    private bool _hasIntelligenceLayer;
    private bool _hasWorkPlanLayer;
    private bool _hasNetworkLayer;

    public MapView()
    {
        InitializeComponent();
        MapCanvas.FeatureSelected += MapCanvas_FeatureSelected;
        Loaded += (_, _) => MapCanvas.FitToData();
    }

    public void LoadNetworkMap(string networkGeoJsonPath)
    {
        MapCanvas.ClearLayers();
        _hasNetworkLayer = false;
        NetworkLayerButton.Visibility = Visibility.Collapsed;
        CorridorLayerButton.Visibility = Visibility.Visible;
        ObservationLayerButton.Visibility = Visibility.Visible;
        WorkPlanLayerButton.Visibility = Visibility.Visible;
        _hasWorkPlanLayer = false;
        _hasNetworkLayer = false;
        _hasIntelligenceLayer = false;
        IntelligenceLayerButton.Visibility = Visibility.Collapsed;
        IntelligenceLayerButton.IsEnabled = false;
        FeatureNameText.Text = "No asset selected";
        FeatureTypeText.Text = "Select a network asset on the map.";
        FeatureDetailsText.Text = "Click a support, span or other mapped asset to inspect its attributes.";
        if (!File.Exists(networkGeoJsonPath))
            throw new FileNotFoundException("The network map GeoJSON was not found.", networkGeoJsonPath);
        MapCanvas.AddGeoJsonLayer("Network assets", networkGeoJsonPath,
            Color.FromRgb(57, 182, 165), Color.FromArgb(80, 57, 182, 165), maximumFeatures: 20000);
        _hasNetworkLayer = true;
        NetworkLayerButton.Visibility = Visibility.Visible;
        CorridorLayerButton.Visibility = Visibility.Collapsed;
        ObservationLayerButton.Visibility = Visibility.Collapsed;
        WorkPlanLayerButton.Visibility = Visibility.Collapsed;
        MapCanvas.FitToData();
        NetworkLayerButton.IsEnabled = true;
        MapStatusText.Text = $"{MapCanvas.FeatureCount:N0} network assets loaded from PostGIS.";
        MapSourceText.Text = "Source: PostgreSQL / PostGIS network asset register" +
            Environment.NewLine + networkGeoJsonPath;
        NetworkLayerButton.Content = "●  Network assets";
        NetworkLayerButton.Opacity = 1d;
    }

    public void LoadMap(string corridorGeoJsonPath, string? observationsGeoJsonPath, string? workPlanGeoJsonPath = null, string? intelligenceGeoJsonPath = null)
    {
        MapCanvas.ClearLayers();
        _hasNetworkLayer = false;
        NetworkLayerButton.Visibility = Visibility.Collapsed;
        CorridorLayerButton.Visibility = Visibility.Visible;
        ObservationLayerButton.Visibility = Visibility.Visible;
        WorkPlanLayerButton.Visibility = Visibility.Visible;
        _hasWorkPlanLayer = false;
        _hasIntelligenceLayer = false;
        IntelligenceLayerButton.Visibility = Visibility.Visible;
        FeatureNameText.Text = "No feature selected";
        FeatureTypeText.Text = "Select a point, line or polygon on the map.";
        FeatureDetailsText.Text = "Click a map feature to inspect its attributes.";
        var loadedLayers = new List<string>();
        var errors = new List<string>();

        if (File.Exists(corridorGeoJsonPath))
        {
            try
            {
                MapCanvas.AddGeoJsonLayer(
                    CorridorLayerName,
                    corridorGeoJsonPath,
                    Color.FromRgb(57, 182, 165),
                    Color.FromArgb(52, 57, 182, 165));
                loadedLayers.Add("corridor");
            }
            catch (Exception exception)
            {
                errors.Add("Corridor: " + exception.Message);
            }
        }
        else
        {
            errors.Add("Corridor preview GeoJSON was not found.");
        }

        if (!string.IsNullOrWhiteSpace(observationsGeoJsonPath) && File.Exists(observationsGeoJsonPath))
        {
            try
            {
                MapCanvas.AddGeoJsonLayer(
                    ObservationLayerName,
                    observationsGeoJsonPath,
                    Color.FromRgb(214, 154, 80),
                    Color.FromArgb(220, 238, 174, 105));
                loadedLayers.Add("observations");
            }
            catch (Exception exception)
            {
                errors.Add("Observations: " + exception.Message);
            }
        }
        else
        {
            errors.Add("No observation GeoJSON was found in the output directory.");
        }

        if (!string.IsNullOrWhiteSpace(workPlanGeoJsonPath) && File.Exists(workPlanGeoJsonPath))
        {
            try
            {
                MapCanvas.AddGeoJsonLayer(
                    WorkPlanLayerName,
                    workPlanGeoJsonPath,
                    Color.FromRgb(229, 111, 91),
                    Color.FromArgb(48, 229, 111, 91));
                loadedLayers.Add("vegetation work plan");
                _hasWorkPlanLayer = true;
            }
            catch (Exception exception)
            {
                errors.Add("Vegetation work plan: " + exception.Message);
            }
        }

        if (!string.IsNullOrWhiteSpace(intelligenceGeoJsonPath) && File.Exists(intelligenceGeoJsonPath))
        {
            try
            {
                MapCanvas.AddGeoJsonLayer(
                    IntelligenceLayerName,
                    intelligenceGeoJsonPath,
                    Color.FromRgb(181, 154, 216),
                    Color.FromArgb(72, 181, 154, 216));
                loadedLayers.Add("network vegetation intelligence");
                _hasIntelligenceLayer = true;
            }
            catch (Exception exception)
            {
                errors.Add("Network vegetation intelligence: " + exception.Message);
            }
        }

        MapCanvas.FitToData();
        UpdateLayerButtons();
        MapStatusText.Text = MapCanvas.FeatureCount.ToString() + " features loaded across " +
                             loadedLayers.Count.ToString() + " layers";
        MapSourceText.Text = "Corridor: " + corridorGeoJsonPath +
                             Environment.NewLine + "Observations: " +
                             (observationsGeoJsonPath ?? "Not available") +
                             Environment.NewLine + "Work plan: " +
                             (workPlanGeoJsonPath ?? "Not available") +
                             Environment.NewLine + "Network intelligence: " +
                             (intelligenceGeoJsonPath ?? "Not available");

        if (errors.Count > 0)
            MapStatusText.Text += "  •  " + string.Join("  •  ", errors);
    }

    private void MapCanvas_FeatureSelected(object? sender, GridSight.Desktop.Controls.MapFeatureSelectionEventArgs? e)
    {
        if (e is null)
        {
            FeatureNameText.Text = "No feature selected";
            FeatureTypeText.Text = "Select a point, line or polygon on the map.";
            FeatureDetailsText.Text = "Click a map feature to inspect its attributes.";
            return;
        }

        FeatureNameText.Text = e.LayerName;
        FeatureTypeText.Text = e.GeometryType + " feature";
        FeatureDetailsText.Text = e.Properties.Count == 0
            ? "This feature has no properties."
            : string.Join(Environment.NewLine, e.Properties.Select(property => property.Key + "  :  " + property.Value));
    }

    private void UpdateLayerButtons()
    {
        var networkVisible = MapCanvas.IsLayerVisible("Network assets");
        NetworkLayerButton.IsEnabled = _hasNetworkLayer;
        NetworkLayerButton.Content = (networkVisible ? "●" : "○") + "  Network assets";
        NetworkLayerButton.Opacity = networkVisible ? 1d : 0.55d;
        var corridorVisible = MapCanvas.IsLayerVisible(CorridorLayerName);
        var observationsVisible = MapCanvas.IsLayerVisible(ObservationLayerName);
        var workPlanVisible = MapCanvas.IsLayerVisible(WorkPlanLayerName);
        var intelligenceVisible = MapCanvas.IsLayerVisible(IntelligenceLayerName);
        CorridorLayerButton.Content = (corridorVisible ? "●" : "○") + "  Corridor";
        CorridorLayerButton.Opacity = corridorVisible ? 1d : 0.55d;
        ObservationLayerButton.Content = (observationsVisible ? "●" : "○") + "  Observations";
        ObservationLayerButton.Opacity = observationsVisible ? 1d : 0.55d;
        WorkPlanLayerButton.IsEnabled = _hasWorkPlanLayer;
        WorkPlanLayerButton.Content = (workPlanVisible ? "●" : "○") + "  Work plan";
        WorkPlanLayerButton.Opacity = workPlanVisible ? 1d : 0.55d;
        IntelligenceLayerButton.IsEnabled = _hasIntelligenceLayer;
        IntelligenceLayerButton.Content = (intelligenceVisible ? "●" : "○") + "  Intelligence";
        IntelligenceLayerButton.Opacity = intelligenceVisible ? 1d : 0.55d;
    }

    private void NetworkLayerButton_Click(object sender, RoutedEventArgs e)
    {
        MapCanvas.SetLayerVisibility("Network assets", !MapCanvas.IsLayerVisible("Network assets"));
        UpdateLayerButtons();
    }

    private void CorridorLayerButton_Click(object sender, RoutedEventArgs e)
    {
        MapCanvas.SetLayerVisibility(CorridorLayerName, !MapCanvas.IsLayerVisible(CorridorLayerName));
        UpdateLayerButtons();
    }

    private void ObservationLayerButton_Click(object sender, RoutedEventArgs e)
    {
        MapCanvas.SetLayerVisibility(ObservationLayerName, !MapCanvas.IsLayerVisible(ObservationLayerName));
        UpdateLayerButtons();
    }

    private void WorkPlanLayerButton_Click(object sender, RoutedEventArgs e)
    {
        MapCanvas.SetLayerVisibility(WorkPlanLayerName, !MapCanvas.IsLayerVisible(WorkPlanLayerName));
        UpdateLayerButtons();
    }

    private void IntelligenceLayerButton_Click(object sender, RoutedEventArgs e)
    {
        MapCanvas.SetLayerVisibility(IntelligenceLayerName, !MapCanvas.IsLayerVisible(IntelligenceLayerName));
        UpdateLayerButtons();
    }

    private void FitButton_Click(object sender, RoutedEventArgs e) => MapCanvas.FitToData();
    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => MapCanvas.ZoomIn();
    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => MapCanvas.ZoomOut();
}
