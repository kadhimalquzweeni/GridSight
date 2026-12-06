using System.IO;
using System.Windows;
using System.Windows.Media;

namespace GridSight.Desktop.Views;

public partial class MapView : System.Windows.Controls.UserControl
{
    private const string CorridorLayerName = "Corridor";
    private const string ObservationLayerName = "Observations";
    private const string WorkPlanLayerName = "Vegetation work plan";
    private bool _hasWorkPlanLayer;

    public MapView()
    {
        InitializeComponent();
        MapCanvas.FeatureSelected += MapCanvas_FeatureSelected;
        Loaded += (_, _) => MapCanvas.FitToData();
    }

    public void LoadMap(string corridorGeoJsonPath, string? observationsGeoJsonPath, string? workPlanGeoJsonPath = null)
    {
        MapCanvas.ClearLayers();
        _hasWorkPlanLayer = false;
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

        MapCanvas.FitToData();
        UpdateLayerButtons();
        MapStatusText.Text = MapCanvas.FeatureCount.ToString() + " features loaded across " +
                             loadedLayers.Count.ToString() + " layers";
        MapSourceText.Text = "Corridor: " + corridorGeoJsonPath +
                             Environment.NewLine + "Observations: " +
                             (observationsGeoJsonPath ?? "Not available") +
                             Environment.NewLine + "Work plan: " +
                             (workPlanGeoJsonPath ?? "Not available");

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
        var corridorVisible = MapCanvas.IsLayerVisible(CorridorLayerName);
        var observationsVisible = MapCanvas.IsLayerVisible(ObservationLayerName);
        var workPlanVisible = MapCanvas.IsLayerVisible(WorkPlanLayerName);
        CorridorLayerButton.Content = (corridorVisible ? "●" : "○") + "  Corridor";
        CorridorLayerButton.Opacity = corridorVisible ? 1d : 0.55d;
        ObservationLayerButton.Content = (observationsVisible ? "●" : "○") + "  Observations";
        ObservationLayerButton.Opacity = observationsVisible ? 1d : 0.55d;
        WorkPlanLayerButton.IsEnabled = _hasWorkPlanLayer;
        WorkPlanLayerButton.Content = (workPlanVisible ? "●" : "○") + "  Work plan";
        WorkPlanLayerButton.Opacity = workPlanVisible ? 1d : 0.55d;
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

    private void FitButton_Click(object sender, RoutedEventArgs e) => MapCanvas.FitToData();
    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => MapCanvas.ZoomIn();
    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => MapCanvas.ZoomOut();
}
