using GridSight.Desktop.Controls;
using GridSight.Desktop.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Globalization;
using System.Text;

namespace GridSight.Desktop.Views;

public partial class DatasetBrowserView : System.Windows.Controls.UserControl
{
    private readonly ObservableCollection<DatasetDto> _datasets = [];
    private readonly List<DatasetDto> _allDatasets = [];
    private readonly ObservableCollection<DatasetDto> _versions = [];
    private readonly ObservableCollection<DatasetOverlapItemDto> _overlaps = [];
    private readonly HashSet<Guid> _mapLayerIds = [];
    private readonly HashSet<Guid> _mapRunLayerIds = [];
    private readonly Dictionary<string, bool> _mapLayerVisibility = new(StringComparer.Ordinal);
    private GridSightDatasetApiClient? _client;
    private DatasetDto? _selected;
    private DatasetDto? _corridor;
    private DatasetDto? _vegetation;
    private DatasetDto? _pointCloud;
    private Guid? _lastJobId;
    private Guid? _comparisonCurrentDatasetId;
    private bool _isRefreshing;

    public event EventHandler<string>? StatusChanged;
    public event Action<string>? PointCloudPreviewReady;

    public DatasetBrowserView()
    {
        InitializeComponent();
        DatasetsGrid.ItemsSource = _datasets;
        VersionsGrid.ItemsSource = _versions;
        OverlapsGrid.ItemsSource = _overlaps;
        FeatureMapViewport.FeatureSelected += FeatureMapViewport_FeatureSelected;
        ApiKeyBox.Password = Environment.GetEnvironmentVariable("GRIDSIGHT_API_KEY") ?? string.Empty;
        ApiAddressBox.Text = Environment.GetEnvironmentVariable("GRIDSIGHT_API_URL") ?? "http://127.0.0.1:5080";
        CoverageViewport.SetExtents([], "No dataset selected", string.Empty);
    }

    private async void ConnectButton_Click(object sender, System.Windows.RoutedEventArgs e) => await ConnectAsync();
    private async void RefreshButton_Click(object sender, System.Windows.RoutedEventArgs e) => await RefreshAsync();

    public async Task ActivateAsync()
    {
        if (_client is null && !string.IsNullOrWhiteSpace(ApiKeyBox.Password)) await ConnectAsync();
        else if (_client is null) CatalogueStatusText.Text = "Enter the API key, then select Connect. The key can also be supplied through GRIDSIGHT_API_KEY.";
        else await RefreshAsync();
    }

    private async Task ConnectAsync()
    {
        try
        {
            _client?.Dispose();
            _client = new GridSightDatasetApiClient(ApiAddressBox.Text.Trim(), ApiKeyBox.Password);
            CatalogueStatusText.Text = "Connecting to GridSight API…";
            ConnectButton.IsEnabled = false;
            await RefreshAsync();
        }
        catch (Exception exception) { CatalogueStatusText.Text = exception.Message; }
        finally { ConnectButton.IsEnabled = true; }
    }

    private async Task RefreshAsync()
    {
        if (_isRefreshing) return;
        if (_client is null)
        {
            await ConnectAsync();
            return;
        }
        _isRefreshing = true;
        RefreshButton.IsEnabled = false;
        try
        {
            var type = (TypeFilterCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString();
            if (type == "All types") type = null;
            var selectedId = _selected?.Id;
            var allDatasets = await _client.GetDatasetsAsync(null, null);
            _allDatasets.Clear();
            _allDatasets.AddRange(allDatasets);
            var mapDatasets = _allDatasets.Where(IsWgs84GeoJson).ToArray();
            MapDatasetCombo.ItemsSource = mapDatasets;
            if (MapDatasetCombo.SelectedItem is null && mapDatasets.Length > 0)
                MapDatasetCombo.SelectedItem = mapDatasets.FirstOrDefault(item => item.Id == _selected?.Id) ?? mapDatasets[0];
            var datasets = _allDatasets.Where(item =>
                (string.IsNullOrWhiteSpace(type) || item.DatasetType.Equals(type, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(NameFilterBox.Text) || item.Name.Contains(NameFilterBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            _datasets.Clear();
            foreach (var dataset in datasets) _datasets.Add(dataset);
            _selected = selectedId.HasValue ? _datasets.FirstOrDefault(d => d.Id == selectedId.Value) : null;
            if (_selected is null && _datasets.Count > 0) _selected = _datasets[0];
            DatasetsGrid.SelectedItem = _selected;
            CatalogueStatusText.Text = $"{_datasets.Count:N0} datasets loaded from API.";
            if (_selected is not null) await LoadSelectedAsync(_selected);
            else ClearSelection();
            StatusChanged?.Invoke(this, CatalogueStatusText.Text);
        }
        catch (Exception exception)
        {
            CatalogueStatusText.Text = exception.Message;
            StatusChanged?.Invoke(this, exception.Message);
        }
        finally
        {
            _isRefreshing = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private async void ApplyFilter_Click(object sender, System.Windows.RoutedEventArgs e) => await RefreshAsync();

    private async void TypeFilter_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_client is not null && IsLoaded && !_isRefreshing) await RefreshAsync();
    }

    private async void DatasetsGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DatasetsGrid.SelectedItem is not DatasetDto selected || _isRefreshing) return;
        _selected = selected;
        await LoadSelectedAsync(selected);
    }

    private async Task LoadSelectedAsync(DatasetDto dataset)
    {
        if (_client is null) return;
        try
        {
            DatasetDetailsBox.Text = BuildDetails(dataset);
            _versions.Clear();
            _overlaps.Clear();
            var spatial = dataset.SpatialMetadata;
            if (spatial is not null)
            {
                CoverageCrsText.Text = spatial.CoordinateReferenceSystem;
                var preview = await _client.GetPreviewAsync(dataset.Id);
                var matching = _allDatasets.Where(item => item.SpatialMetadata is { } metadata
                    && metadata.CoordinateReferenceSystem == preview.CoordinateReferenceSystem
                    && metadata.HorizontalUnits == preview.HorizontalUnits).ToArray();
                var extents = matching.Select(item =>
                {
                    var bounds = item.SpatialMetadata!;
                    return new DatasetExtent(item.Name + " v" + item.Version, bounds.MinX, bounds.MinY,
                        bounds.MaxX, bounds.MaxY, item.Id == dataset.Id);
                }).ToList();
                CoverageViewport.SetExtents(extents, preview.CoordinateReferenceSystem, preview.HorizontalUnits);
            }
            else
            {
                CoverageCrsText.Text = "No spatial metadata";
                CoverageViewport.SetExtents([], "No spatial metadata", string.Empty);
            }

            var versions = await _client.GetVersionsAsync(dataset.Id);
            foreach (var version in versions) _versions.Add(version);
            var overlaps = await _client.GetOverlapsAsync(dataset.Id);
            foreach (var overlap in overlaps.Comparisons) _overlaps.Add(overlap);
        }
        catch (Exception exception)
        {
            CatalogueStatusText.Text = "Dataset details: " + exception.Message;
        }
    }

    private static bool IsWgs84GeoJson(DatasetDto dataset) =>
        dataset.DatasetType is "Corridor" or "Vegetation"
        && dataset.SpatialMetadata?.CoordinateReferenceSystem.StartsWith("OGC:CRS84", StringComparison.OrdinalIgnoreCase) == true
        && (Path.GetExtension(dataset.FileName).Equals(".geojson", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(dataset.FileName).Equals(".json", StringComparison.OrdinalIgnoreCase));

    private async void AddMapLayer_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_client is null) { CatalogueStatusText.Text = "Connect to the API before adding map layers."; return; }
        if (MapDatasetCombo.SelectedItem is not DatasetDto dataset)
        {
            CatalogueStatusText.Text = "Select a WGS84 GeoJSON dataset to add to the feature map.";
            return;
        }
        if (!IsWgs84GeoJson(dataset))
        {
            CatalogueStatusText.Text = "The feature map currently supports RFC 7946 WGS84 GeoJSON. Other CRS datasets remain available in the native-coordinate coverage view.";
            return;
        }
        if (_mapLayerIds.Contains(dataset.Id))
        {
            CatalogueStatusText.Text = "This dataset is already loaded as a map layer.";
            return;
        }
        if (dataset.SizeBytes > 128L * 1024 * 1024)
        {
            CatalogueStatusText.Text = "This GeoJSON exceeds the 128 MB interactive map loading limit.";
            return;
        }

        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "GridSightDatasetMap", Guid.NewGuid().ToString("N"));
        var temporaryPath = Path.Combine(temporaryDirectory, Path.GetFileName(dataset.FileName));
        try
        {
            CatalogueStatusText.Text = $"Downloading {dataset.Name} for map display…";
            await _client.DownloadDatasetAsync(dataset.Id, temporaryPath);
            var layerName = $"{dataset.Name} v{dataset.Version} [{dataset.Id.ToString("N")[..8]}]";
            var corridor = dataset.DatasetType.Equals("Corridor", StringComparison.OrdinalIgnoreCase);
            var previousFeatureCount = FeatureMapViewport.FeatureCount;
            FeatureMapViewport.AddGeoJsonLayer(layerName, temporaryPath,
                corridor ? Color.FromRgb(57, 182, 165) : Color.FromRgb(214, 154, 80),
                corridor ? Color.FromArgb(52, 57, 182, 165) : Color.FromArgb(48, 214, 154, 80),
                maximumFeatures: 20000);
            _mapLayerIds.Add(dataset.Id);
            _mapLayerVisibility[layerName] = true;
            LoadedMapLayersList.Items.Add(new MapLayerEntry($"{dataset.Name} v{dataset.Version}", layerName, true));
            FeatureMapViewport.FitToData();
            var shown = FeatureMapViewport.FeatureCount - previousFeatureCount;
            var total = dataset.FeatureCount;
            FeatureMapSelectionText.Text = total.HasValue && total.Value > shown
                ? $"{shown:N0} features displayed (interactive limit); source contains {total.Value:N0}."
                : $"{shown:N0} features loaded. Click a feature to inspect its attributes.";
            CatalogueStatusText.Text = $"Added {dataset.Name} v{dataset.Version} to the feature map.";
        }
        catch (Exception exception)
        {
            CatalogueStatusText.Text = "Could not add map layer: " + exception.Message;
        }
        finally
        {
            try { if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, recursive: true); }
            catch (IOException) { }
        }
    }

    private void ToggleMapLayerVisibility(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (LoadedMapLayersList.SelectedItem is not MapLayerEntry entry) return;
        var visible = !entry.IsVisible;
        FeatureMapViewport.SetLayerVisibility(entry.LayerName, visible);
        LoadedMapLayersList.Items[LoadedMapLayersList.SelectedIndex] = entry with { IsVisible = visible };
        FeatureMapSelectionText.Text = $"{entry.DisplayName}: {(visible ? "visible" : "hidden")}. Double-click a layer to toggle visibility.";
    }

    private void ClearMapLayers_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        FeatureMapViewport.ClearLayers();
        LoadedMapLayersList.Items.Clear();
        _mapLayerIds.Clear();
        _mapLayerVisibility.Clear();
        FeatureMapSelectionText.Text = "Map layers cleared. Add a WGS84 GeoJSON dataset to inspect its features.";
    }

    private void FitFeatureMap_Click(object sender, System.Windows.RoutedEventArgs e) => FeatureMapViewport.FitToData();

    private void FeatureMapViewport_FeatureSelected(object? sender, MapFeatureSelectionEventArgs? e)
    {
        if (e is null)
        {
            FeatureMapSelectionText.Text = "No feature selected. Click a point, line or polygon to inspect its attributes.";
            return;
        }
        var details = e.Properties.Take(5).Select(property => $"{property.Key}: {property.Value}");
        FeatureMapSelectionText.Text = $"{e.LayerName} • {e.GeometryType} • {string.Join("  |  ", details)}";
    }

    private sealed record MapLayerEntry(string DisplayName, string LayerName, bool IsVisible)
    {
        public string VisibilityLabel => IsVisible ? "●" : "○";
    }

    private static string BuildDetails(DatasetDto dataset)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DATASET");
        sb.AppendLine($"Name             : {dataset.Name}");
        sb.AppendLine($"Type             : {dataset.DatasetType}");
        sb.AppendLine($"Version          : {dataset.Version}");
        sb.AppendLine($"Original file    : {dataset.FileName}");
        sb.AppendLine($"Size             : {dataset.DisplaySize}");
        sb.AppendLine($"Survey date      : {dataset.SurveyDate?.ToString("yyyy-MM-dd") ?? "Not supplied"}");
        sb.AppendLine($"Uploaded (UTC)   : {dataset.UploadedAtUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Features / points: {dataset.DisplayCount}");
        sb.AppendLine($"SHA-256          : {dataset.Sha256}");
        if (dataset.SpatialMetadata is { } spatial)
        {
            sb.AppendLine();
            sb.AppendLine("SPATIAL METADATA");
            sb.AppendLine($"CRS              : {spatial.CoordinateReferenceSystem}");
            sb.AppendLine($"Horizontal units : {spatial.HorizontalUnits}");
            sb.AppendLine($"Vertical units   : {spatial.VerticalUnits}");
            sb.AppendLine($"Extent type      : {spatial.ExtentType}");
            sb.AppendLine($"Minimum X/Y      : {spatial.MinX.ToString("G12", CultureInfo.InvariantCulture)}, {spatial.MinY.ToString("G12", CultureInfo.InvariantCulture)}");
            sb.AppendLine($"Maximum X/Y      : {spatial.MaxX.ToString("G12", CultureInfo.InvariantCulture)}, {spatial.MaxY.ToString("G12", CultureInfo.InvariantCulture)}");
            sb.AppendLine($"Minimum Z        : {spatial.MinZ?.ToString("G12", CultureInfo.InvariantCulture) ?? "Not available"}");
            sb.AppendLine($"Maximum Z        : {spatial.MaxZ?.ToString("G12", CultureInfo.InvariantCulture) ?? "Not available"}");
        }
        else sb.AppendLine("\nNo spatial metadata is available for this dataset.");
        return sb.ToString();
    }

    private void ClearSelection()
    {
        DatasetDetailsBox.Clear();
        _versions.Clear();
        _overlaps.Clear();
        CoverageCrsText.Text = "No dataset selected";
        CoverageViewport.SetExtents([], "No dataset selected", string.Empty);
    }

    private DatasetDto? SelectedOfType(string type) =>
        _selected is not null && _selected.DatasetType.Equals(type, StringComparison.OrdinalIgnoreCase) ? _selected : null;

    private void SetCorridor_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (SelectedOfType("Corridor") is not { } item) { CatalogueStatusText.Text = "Select a Corridor dataset first."; return; }
        _corridor = item; UpdateAnalysisSelection();
    }

    private void SetVegetation_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (SelectedOfType("Vegetation") is not { } item) { CatalogueStatusText.Text = "Select a Vegetation dataset first."; return; }
        _vegetation = item; _pointCloud = null; UpdateAnalysisSelection();
    }

    private void SetPointCloud_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (SelectedOfType("PointCloud") is not { } item) { CatalogueStatusText.Text = "Select a PointCloud dataset first."; return; }
        _pointCloud = item; _vegetation = null; UpdateAnalysisSelection();
    }

    private void ClearAssignments_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _corridor = null; _vegetation = null; _pointCloud = null;
        UpdateAnalysisSelection();
    }

    private void UpdateAnalysisSelection()
    {
        var input = _vegetation is not null ? $"Vegetation: {_vegetation.Name} v{_vegetation.Version}"
            : _pointCloud is not null ? $"LiDAR: {_pointCloud.Name} v{_pointCloud.Version}" : "Input: none";
        AnalysisSelectionText.Text = $"Corridor: {_corridor?.Name ?? "none"}  •  {input}";
        CatalogueStatusText.Text = "Dataset selections updated.";
    }

    private async void SubmitAnalysis_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            if (!double.TryParse(BufferMetersBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var buffer)
                || !double.IsFinite(buffer) || buffer <= 0)
                throw new InvalidOperationException("Buffer distance must be a finite number greater than zero.");
            if (_client is null) throw new InvalidOperationException("Connect to the GridSight API first.");
            if (_corridor is null) throw new InvalidOperationException("Choose a Corridor dataset using Set as corridor.");
            if (_vegetation is null && _pointCloud is null) throw new InvalidOperationException("Choose a Vegetation or PointCloud dataset.");
            var request = new DatasetAnalysisRequest
            {
                CorridorDatasetId = _corridor.Id,
                VegetationDatasetId = _vegetation?.Id,
                PointCloudDatasetId = _pointCloud?.Id,
                BufferMeters = buffer
            };
            var job = await _client.SubmitAnalysisAsync(request);
            _lastJobId = job.JobId != Guid.Empty ? job.JobId : job.Id;
            CurrentJobText.Text = $"Job {_lastJobId}: {job.State}";
            RefreshJobButton.IsEnabled = _lastJobId.HasValue;
            CatalogueStatusText.Text = "Analysis submitted to the GridSight API worker.";
            StatusChanged?.Invoke(this, CatalogueStatusText.Text);
        }
        catch (Exception exception)
        {
            CatalogueStatusText.Text = exception.Message;
            StatusChanged?.Invoke(this, exception.Message);
        }
    }

    private async void OpenPointCloudPreview_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_client is null) { CatalogueStatusText.Text = "Connect to the GridSight API first."; return; }
        if (SelectedOfType("PointCloud") is not { } dataset)
        {
            CatalogueStatusText.Text = "Select a PointCloud dataset first.";
            return;
        }

        var previewDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GridSight", "DatasetPreviews", dataset.Id.ToString("N"));
        var previewPath = Path.Combine(previewDirectory, "point_cloud_preview.ply");
        try
        {
            CatalogueStatusText.Text = $"Generating a sampled 3D preview for {dataset.Name}…";
            await _client.DownloadPointCloudPreviewAsync(dataset.Id, previewPath, 100_000);
            PointCloudPreviewReady?.Invoke(previewPath);
            CatalogueStatusText.Text = $"{dataset.Name}: 3D preview loaded. The source survey remains unchanged.";
            StatusChanged?.Invoke(this, CatalogueStatusText.Text);
        }
        catch (Exception exception)
        {
            CatalogueStatusText.Text = "Could not create the 3D preview: " + exception.Message;
            StatusChanged?.Invoke(this, CatalogueStatusText.Text);
        }
    }

    private async void ComparePreviousSurvey_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_client is null) { CatalogueStatusText.Text = "Connect to the GridSight API first."; return; }
        if (_corridor is null) { CatalogueStatusText.Text = "Assign a Corridor dataset before comparing surveys."; return; }
        if (SelectedOfType("PointCloud") is not { } current)
        {
            CatalogueStatusText.Text = "Select the current PointCloud survey in the catalogue first.";
            return;
        }

        var baseline = _allDatasets
            .Where(item => item.DatasetType.Equals("PointCloud", StringComparison.OrdinalIgnoreCase)
                && item.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase)
                && item.Id != current.Id && item.SurveyDate.HasValue
                && current.SurveyDate.HasValue && item.SurveyDate.Value < current.SurveyDate.Value)
            .OrderByDescending(item => item.SurveyDate)
            .FirstOrDefault();
        if (baseline is null || current.SurveyDate is null)
        {
            CatalogueStatusText.Text = "No earlier survey with a recorded survey date was found for this dataset name.";
            return;
        }

        var before = baseline.SpatialMetadata;
        var after = current.SpatialMetadata;
        if (before is null || after is null
            || !(before.CoordinateReferenceSystem.StartsWith("EPSG:", StringComparison.Ordinal)
                || before.CoordinateReferenceSystem.StartsWith("LAS WKT CRS VLR:", StringComparison.Ordinal))
            || !(after.CoordinateReferenceSystem.StartsWith("EPSG:", StringComparison.Ordinal)
                || after.CoordinateReferenceSystem.StartsWith("LAS WKT CRS VLR:", StringComparison.Ordinal))
            || !before.CoordinateReferenceSystem.Equals(after.CoordinateReferenceSystem, StringComparison.Ordinal)
            || !before.HorizontalUnits.Equals(after.HorizontalUnits, StringComparison.Ordinal)
            || before.HorizontalUnits is "Unknown" or "Unspecified LAS source units")
        {
            CatalogueStatusText.Text = "Surveys cannot be compared: matching declared horizontal CRS and units are required.";
            return;
        }

        var verticalKnown = !before.VerticalUnits.Contains("Not determined", StringComparison.OrdinalIgnoreCase)
            && !after.VerticalUnits.Contains("Not determined", StringComparison.OrdinalIgnoreCase)
            && !before.VerticalUnits.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            && !after.VerticalUnits.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
        if (verticalKnown && !before.VerticalUnits.Equals(after.VerticalUnits, StringComparison.Ordinal))
        {
            CatalogueStatusText.Text = "Surveys declare different vertical units; comparison is blocked.";
            return;
        }
        if (!verticalKnown && ConfirmVerticalReferenceCheck.IsChecked != true)
        {
            CatalogueStatusText.Text = "Confirm the surveys use the same vertical units and datum before submitting the comparison.";
            return;
        }

        try
        {
            _pointCloud = current;
            _comparisonCurrentDatasetId = current.Id;
            var request = new DatasetAnalysisRequest
            {
                CorridorDatasetId = _corridor.Id,
                PointCloudDatasetId = current.Id,
                BaselinePointCloudDatasetId = baseline.Id,
                BaselineSurveyDate = baseline.SurveyDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                SurveyDate = current.SurveyDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                BufferMeters = 25,
                ConfirmVerticalReferenceCompatibility = ConfirmVerticalReferenceCheck.IsChecked == true
            };
            var job = await _client.SubmitAnalysisAsync(request);
            _lastJobId = job.JobId != Guid.Empty ? job.JobId : job.Id;
            CurrentJobText.Text = $"Survey comparison {_lastJobId}: {job.State}";
            RefreshJobButton.IsEnabled = _lastJobId.HasValue;
            CatalogueStatusText.Text = $"Comparing {baseline.SurveyDate:yyyy-MM-dd} with {current.SurveyDate:yyyy-MM-dd}. Change results are grid-cell observations, not individual-tree tracking.";
            StatusChanged?.Invoke(this, CatalogueStatusText.Text);
        }
        catch (Exception exception)
        {
            CatalogueStatusText.Text = "Could not submit survey comparison: " + exception.Message;
            StatusChanged?.Invoke(this, CatalogueStatusText.Text);
        }
    }

    private async void RefreshJob_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_client is null || _lastJobId is not { } id) return;
        try
        {
            var job = await _client.GetJobAsync(id);
            CurrentJobText.Text = $"Job {id}: {job.State}  •  {job.ProgressPercent}%  •  {job.Stage}";
            if (job.State.Equals("Succeeded", StringComparison.OrdinalIgnoreCase)
                && job.RunId is { } runId && !_mapRunLayerIds.Contains(runId))
            {
                var artifacts = await _client.GetArtifactsAsync(runId);
                var changeModel = artifacts.FirstOrDefault(item =>
                    item.FileName.Equals("vegetation_change_model.json", StringComparison.OrdinalIgnoreCase));
                if (changeModel is not null && changeModel.SizeBytes <= 64L * 1024 * 1024)
                {
                    var currentDatasetId = _comparisonCurrentDatasetId ?? _selected?.Id;
                    if (currentDatasetId.HasValue)
                    {
                        var previewDirectory = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "GridSight", "DatasetPreviews", currentDatasetId.Value.ToString("N"));
                        Directory.CreateDirectory(previewDirectory);
                        var modelPath = Path.Combine(previewDirectory, "vegetation_change_model.json");
                        await _client.DownloadArtifactAsync(runId, changeModel.FileName, modelPath);
                        var previewPath = Path.Combine(previewDirectory, "point_cloud_preview.ply");
                        if (!File.Exists(previewPath))
                            await _client.DownloadPointCloudPreviewAsync(currentDatasetId.Value, previewPath, 100_000);
                        PointCloudPreviewReady?.Invoke(previewPath);
                        CatalogueStatusText.Text = "Repeat-survey change model loaded into the 3D viewer.";
                    }
                }
                var changeGeoJson = artifacts.FirstOrDefault(item =>
                    item.FileName.Equals("vegetation_changes.geojson", StringComparison.OrdinalIgnoreCase));
                if (changeGeoJson is not null && changeGeoJson.SizeBytes <= 128L * 1024 * 1024)
                {
                    var temporaryDirectory = Path.Combine(Path.GetTempPath(), "GridSightDatasetMap", Guid.NewGuid().ToString("N"));
                    var temporaryPath = Path.Combine(temporaryDirectory, "vegetation_changes.geojson");
                    try
                    {
                        await _client.DownloadArtifactAsync(runId, changeGeoJson.FileName, temporaryPath);
                        var layerName = $"Survey changes [{runId.ToString("N")[..8]}]";
                        var previousFeatureCount = FeatureMapViewport.FeatureCount;
                        FeatureMapViewport.AddGeoJsonLayer(layerName, temporaryPath,
                            Color.FromRgb(226, 184, 86), Color.FromArgb(190, 226, 184, 86),
                            maximumFeatures: 20000, classifyVegetationChanges: true);
                        LoadedMapLayersList.Items.Add(new MapLayerEntry(layerName, layerName, true));
                        FeatureMapViewport.FitToData();
                        var shown = FeatureMapViewport.FeatureCount - previousFeatureCount;
                        FeatureMapSelectionText.Text = $"Repeat-survey changes: {shown:N0} grid cells • new cyan, removed grey, growth red, reduction green, stable amber. Click a cell to inspect its attributes.";
                        _mapRunLayerIds.Add(runId);
                    }
                    finally
                    {
                        try { if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, recursive: true); }
                        catch (IOException) { }
                    }
                }

                var lidarArtifact = artifacts.FirstOrDefault(item =>
                    item.FileName.Equals("nearby_lidar_vegetation.geojson", StringComparison.OrdinalIgnoreCase));
                if (lidarArtifact is not null && lidarArtifact.SizeBytes <= 128L * 1024 * 1024)
                {
                    var temporaryDirectory = Path.Combine(Path.GetTempPath(), "GridSightDatasetMap", Guid.NewGuid().ToString("N"));
                    var temporaryPath = Path.Combine(temporaryDirectory, "nearby_lidar_vegetation.geojson");
                    try
                    {
                        await _client.DownloadArtifactAsync(runId, lidarArtifact.FileName, temporaryPath);
                        var layerName = $"LiDAR vegetation run [{runId.ToString("N")[..8]}]";
                        var previousFeatureCount = FeatureMapViewport.FeatureCount;
                        FeatureMapViewport.AddGeoJsonLayer(layerName, temporaryPath,
                            Color.FromRgb(225, 100, 88), Color.FromArgb(225, 225, 100, 88),
                            maximumFeatures: 20000, classifyPointCloudClasses: true);
                        _mapRunLayerIds.Add(runId);
                        LoadedMapLayersList.Items.Add(new MapLayerEntry($"LiDAR run {runId.ToString("N")[..8]}", layerName, true));
                        FeatureMapViewport.FitToData();
                        var shown = FeatureMapViewport.FeatureCount - previousFeatureCount;
                        FeatureMapSelectionText.Text = $"LiDAR vegetation: {shown:N0} classified points • class 3 green, class 4 amber, class 5 red. Click a point to inspect its attributes.";
                    }
                    finally
                    {
                        try { if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, recursive: true); }
                        catch (IOException) { }
                    }
                }
                else
                {
                    FeatureMapSelectionText.Text = "Analysis completed. No LiDAR vegetation GeoJSON artifact was produced for this run.";
                }
            }
        }
        catch (Exception exception) { CurrentJobText.Text = exception.Message; }
    }
}
