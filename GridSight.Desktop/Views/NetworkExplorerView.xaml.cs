using System;
using System.IO;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using GridSight.Desktop.Services;

namespace GridSight.Desktop.Views;

public partial class NetworkExplorerView : UserControl
{
    private readonly ObservableCollection<NetworkAssetDto> _assets=[];
    private readonly ObservableCollection<NetworkDatasetLinkDto> _links=[];
    private GridSightDatasetApiClient? _client;
    private IReadOnlyList<DatasetDto> _datasets=[];
    private NetworkAssetDto? _selected;
    private bool _refreshing;
    public event Action<string>? StatusChanged;
    public event Action<string>? NetworkMapReady;
    public NetworkExplorerView()
    {
        InitializeComponent();AssetsGrid.ItemsSource=_assets;LinksGrid.ItemsSource=_links;
        ApiKeyBox.Password=Environment.GetEnvironmentVariable("GRIDSIGHT_API_KEY")??string.Empty;
        ApiAddressBox.Text=Environment.GetEnvironmentVariable("GRIDSIGHT_API_URL")??"http://127.0.0.1:5080";
    }
    public async Task ActivateAsync()
    {
        if(_client is null&&!string.IsNullOrWhiteSpace(ApiKeyBox.Password))await ConnectAsync();
        else if(_client is not null)await RefreshAsync();
    }
    private async void Connect_Click(object sender,RoutedEventArgs e)=>await ConnectAsync();
    private async void Refresh_Click(object sender,RoutedEventArgs e)=>await RefreshAsync();
    private async void OpenNetworkMap_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("Connect to the API first."); return; }
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GridSight", "NetworkMap", "network-assets.geojson");
            SetStatus("Loading network asset geometries from PostGIS…");
            await _client.DownloadNetworkMapAsync(path);
            NetworkMapReady?.Invoke(path);
            SetStatus("Network map loaded.");
        }
        catch (Exception exception) { SetStatus(exception.Message); }
    }
    private async void Search_Click(object sender,RoutedEventArgs e)=>await RefreshAsync();
    private async void Filter_Changed(object sender,SelectionChangedEventArgs e){if(_client is not null&&IsLoaded&&!_refreshing)await RefreshAsync();}
    private async Task ConnectAsync()
    {
        try{_client?.Dispose();_client=new GridSightDatasetApiClient(ApiAddressBox.Text.Trim(),ApiKeyBox.Password);SetStatus("Connecting…");await RefreshAsync();}
        catch(Exception ex){SetStatus(ex.Message);}
    }
    private async Task RefreshAsync()
    {
        if(_client is null){SetStatus("Enter the API key and connect.");return;}if(_refreshing)return;
        _refreshing=true;RefreshButton.IsEnabled=false;
        try{
            var type=(TypeFilterCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();if(type=="All types")type=null;
            var oldId=_selected?.Id;var assets=await _client.GetNetworkAssetsAsync(type,SearchBox.Text.Trim());
            _assets.Clear();foreach(var a in assets)_assets.Add(a);
            _selected=oldId.HasValue?_assets.FirstOrDefault(x=>x.Id==oldId):null;AssetsGrid.SelectedItem=_selected;
            if(_selected is null){ClearEditor();_links.Clear();}else await LoadSelectedAsync(_selected);
            _datasets=await _client.GetDatasetsAsync(null,null);DatasetCombo.ItemsSource=_datasets;
            SetStatus($"{_assets.Count:N0} assets loaded • {_datasets.Count:N0} registered datasets available.");
        }catch(Exception ex){SetStatus(ex.Message);}
        finally{_refreshing=false;RefreshButton.IsEnabled=true;}
    }
    private async void AssetsGrid_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {if(AssetsGrid.SelectedItem is NetworkAssetDto a&&!_refreshing){_selected=a;await LoadSelectedAsync(a);}}
    private async Task LoadSelectedAsync(NetworkAssetDto a)
    {
        NameBox.Text=a.Name;AssetTypeCombo.SelectedIndex=Array.IndexOf(new[]{"Network","Route","Circuit","Span","Support"},a.AssetType);
        ReferenceBox.Text=a.ExternalReference??"";ParentIdBox.Text=a.ParentId?.ToString()??"";StatusBox.Text=a.Status;
        FromSupportBox.Text=a.FromSupportId?.ToString()??"";ToSupportBox.Text=a.ToSupportId?.ToString()??"";
        GeometryBox.Text=a.GeometryGeoJson??"";PropertiesBox.Text=JsonSerializer.Serialize(a.Properties,new JsonSerializerOptions{WriteIndented=true});
        SaveButton.Content="Save changes";DeleteButton.IsEnabled=true;
        AssessSelectedButton.IsEnabled=a.AssetType is "Network" or "Route" or "Circuit";
        _links.Clear();foreach(var link in await _client!.GetNetworkDatasetLinksAsync(a.Id))_links.Add(link);
    }
    private void ClearEditor()
    {_selected=null;NameBox.Clear();AssetTypeCombo.SelectedIndex=0;ReferenceBox.Clear();ParentIdBox.Clear();StatusBox.Text="In service";FromSupportBox.Clear();ToSupportBox.Clear();GeometryBox.Clear();PropertiesBox.Text="{}";SaveButton.Content="Create asset";DeleteButton.IsEnabled=false;AssessSelectedButton.IsEnabled=false;}
    private void New_Click(object sender,RoutedEventArgs e){AssetsGrid.SelectedItem=null;ClearEditor();NameBox.Focus();}
    private async void Save_Click(object sender,RoutedEventArgs e)
    {
        if(_client is null){SetStatus("Connect to the API first.");return;}
        try{
            var type=(AssetTypeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString()??"";
            var props=JsonSerializer.Deserialize<Dictionary<string,string>>(string.IsNullOrWhiteSpace(PropertiesBox.Text)?"{}":PropertiesBox.Text)??[];
            var request=new NetworkAssetUpsertDto{AssetType=type,Name=NameBox.Text.Trim(),ParentId=ParseGuid(ParentIdBox.Text,"Parent asset ID"),ExternalReference=Null(ReferenceBox.Text),Status=StatusBox.Text.Trim(),GeometryGeoJson=Null(GeometryBox.Text),FromSupportId=type=="Span"?ParseGuid(FromSupportBox.Text,"From support ID"):null,ToSupportId=type=="Span"?ParseGuid(ToSupportBox.Text,"To support ID"):null,Properties=props};
            var saved=await _client.SaveNetworkAssetAsync(_selected?.Id,request);_selected=saved;SetStatus($"{saved.AssetType} '{saved.Name}' saved.");await RefreshAsync();AssetsGrid.SelectedItem=_assets.FirstOrDefault(x=>x.Id==saved.Id);
        }catch(Exception ex){SetStatus(ex.Message);}
    }
    private async void Delete_Click(object sender,RoutedEventArgs e)
    {
        if(_client is null||_selected is null)return;
        try{await _client.DeleteNetworkAssetAsync(_selected.Id);_selected=null;SetStatus("Asset deleted.");await RefreshAsync();}
        catch(Exception ex){SetStatus(ex.Message);}
    }
    private async void AssessSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _selected is null)
        {
            SetStatus("Connect to the API and select a Network, Route or Circuit first.");
            return;
        }
        if (_selected.AssetType is not ("Network" or "Route" or "Circuit"))
        {
            SetStatus("Select a Network, Route or Circuit to assess its child circuits.");
            return;
        }
        if (!double.TryParse(AssessmentBufferBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var buffer)
            || !double.IsFinite(buffer) || buffer <= 0 || buffer > 500)
        {
            SetStatus("Assessment buffer must be a number greater than 0 and no more than 500 metres.");
            return;
        }
        var compare = CompareLatestSurveysCheckBox.IsChecked == true;
        var confirm = ConfirmVerticalReferenceCheckBox.IsChecked == true;
        if (compare && !confirm)
        {
            SetStatus("Confirm compatible vertical units and reference before comparing repeat surveys.");
            return;
        }
        AssessSelectedButton.IsEnabled = false;
        try
        {
            SetStatus($"Resolving linked surveys and queueing circuits under '{_selected.Name}'…");
            var result = await _client.SubmitNetworkAssessmentAsync(new NetworkAssessmentRequestDto
            {
                AssetId = _selected.Id,
                CompareLatestSurveys = compare,
                ConfirmVerticalReferenceCompatibility = confirm,
                BufferMeters = buffer
            });
            var lines = new List<string>
            {
                $"Network assessment {result.AssessmentId}",
                $"Circuits found: {result.RequestedCircuitCount} • Queued: {result.QueuedCircuitCount} across {result.QueuedJobCount} jobs • Skipped: {result.SkippedCircuitCount}"
            };
            lines.AddRange(result.Jobs.Select(job => $"QUEUED  {string.Join(", ", job.CircuitNames)}  •  {job.InputDatasetType}  •  {(job.BaselinePointCloudDatasetId.HasValue ? "repeat-survey comparison" : "current survey only")}  •  job {job.JobId}"));
            lines.AddRange(result.Skipped.Select(item => $"SKIPPED  {item.CircuitName}  •  {item.Reason}"));
            SetStatus(string.Join(Environment.NewLine, lines));
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message);
        }
        finally
        {
            AssessSelectedButton.IsEnabled = _selected?.AssetType is "Network" or "Route" or "Circuit";
        }
    }

    private async void LinkDataset_Click(object sender,RoutedEventArgs e)
    {
        if(_client is null||_selected is null||DatasetCombo.SelectedItem is not DatasetDto dataset){SetStatus("Select an asset and a registered survey dataset first.");return;}
        try{await _client.AddNetworkDatasetLinkAsync(_selected.Id,dataset.Id,string.IsNullOrWhiteSpace(RelationshipBox.Text)?"Survey":RelationshipBox.Text.Trim());await LoadSelectedAsync(_selected);SetStatus($"Linked '{dataset.Name}' to {_selected.Name}.");}
        catch(Exception ex){SetStatus(ex.Message);}
    }
    private async void UnlinkDataset_Click(object sender,RoutedEventArgs e)
    {
        if(_client is null||LinksGrid.SelectedItem is not NetworkDatasetLinkDto link)return;
        try{await _client.RemoveNetworkDatasetLinkAsync(link.Id);await LoadSelectedAsync(_selected!);SetStatus("Survey link removed.");}
        catch(Exception ex){SetStatus(ex.Message);}
    }
    private static Guid? ParseGuid(string s,string field){if(string.IsNullOrWhiteSpace(s))return null;return Guid.TryParse(s.Trim(),out var id)?id:throw new ArgumentException($"{field} must be a valid GUID.");}
    private static string? Null(string s)=>string.IsNullOrWhiteSpace(s)?null:s.Trim();
    private void SetStatus(string s){StatusText.Text=s;StatusChanged?.Invoke(s);}
}