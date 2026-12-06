using GridSight.Desktop.Controls;
using GridSight.Desktop.Services;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace GridSight.Desktop.Views;

public partial class DatasetBrowserView : System.Windows.Controls.UserControl
{
    private readonly ObservableCollection<DatasetDto> _datasets = [];
    private readonly List<DatasetDto> _allDatasets = [];
    private readonly ObservableCollection<DatasetDto> _versions = [];
    private readonly ObservableCollection<DatasetOverlapItemDto> _overlaps = [];
    private GridSightDatasetApiClient? _client;
    private DatasetDto? _selected;
    private DatasetDto? _corridor;
    private DatasetDto? _vegetation;
    private DatasetDto? _pointCloud;
    private Guid? _lastJobId;
    private bool _isRefreshing;

    public event EventHandler<string>? StatusChanged;

    public DatasetBrowserView()
    {
        InitializeComponent();
        DatasetsGrid.ItemsSource = _datasets;
        VersionsGrid.ItemsSource = _versions;
        OverlapsGrid.ItemsSource = _overlaps;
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

    private async void RefreshJob_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_client is null || _lastJobId is not { } id) return;
        try
        {
            var job = await _client.GetJobAsync(id);
            CurrentJobText.Text = $"Job {id}: {job.State}  •  {job.ProgressPercent}%  •  {job.Stage}";
        }
        catch (Exception exception) { CurrentJobText.Text = exception.Message; }
    }
}
