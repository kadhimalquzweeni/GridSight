using System.Text.Json;

namespace GridSight.Api.Storage;

public sealed record NetworkAsset(Guid Id, string AssetType, string Name, Guid? ParentId,
    string? ExternalReference, string Status, string? GeometryGeoJson, Guid? FromSupportId,
    Guid? ToSupportId, Dictionary<string,string> Properties, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);
public sealed record NetworkDatasetAssociation(Guid Id, Guid NetworkAssetId, Guid DatasetId, string Relationship, DateTimeOffset CreatedAtUtc);
public sealed record NetworkAssetUpsertRequest(string AssetType, string Name, Guid? ParentId, string? ExternalReference,
    string? Status, string? GeometryGeoJson, Guid? FromSupportId, Guid? ToSupportId, Dictionary<string,string>? Properties);

public sealed class NetworkAssetCatalog : INetworkAssetCatalog
{
    private readonly string _root, _path;
    private readonly SemaphoreSlim _gate = new(1,1);
    private readonly List<NetworkAsset> _assets = [];
    private readonly List<NetworkDatasetAssociation> _links = [];
    private bool _initialized;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public NetworkAssetCatalog(string root) { _root=Path.GetFullPath(root); _path=Path.Combine(_root,"network-assets.json"); }

    public async Task InitializeAsync(CancellationToken token=default)
    {
        await _gate.WaitAsync(token);
        try {
            if (_initialized) return;
            Directory.CreateDirectory(_root);
            if (File.Exists(_path)) {
                await using var stream=File.OpenRead(_path);
                var state=await JsonSerializer.DeserializeAsync<State>(stream,JsonOptions,token);
                if(state is not null){_assets.AddRange(state.Assets??[]);_links.AddRange(state.Links??[]);}
            }
            _initialized=true;
        } finally {_gate.Release();}
    }
    private async Task Ready(CancellationToken token){if(!_initialized) await InitializeAsync(token);}
    public async Task<IReadOnlyList<NetworkAsset>> GetAssetsAsync(string? type=null,Guid? parentId=null,string? search=null,string? status=null,CancellationToken token=default)
    {
        await Ready(token); await _gate.WaitAsync(token);
        try {
            IEnumerable<NetworkAsset> q=_assets;
            if(!string.IsNullOrWhiteSpace(type)) q=q.Where(x=>x.AssetType.Equals(type,StringComparison.OrdinalIgnoreCase));
            if(parentId.HasValue) q=q.Where(x=>x.ParentId==parentId);
            if(!string.IsNullOrWhiteSpace(status)) q=q.Where(x=>x.Status.Equals(status,StringComparison.OrdinalIgnoreCase));
            if(!string.IsNullOrWhiteSpace(search)) q=q.Where(x=>x.Name.Contains(search,StringComparison.OrdinalIgnoreCase)||(x.ExternalReference?.Contains(search,StringComparison.OrdinalIgnoreCase)??false)||x.Properties.Any(p=>p.Key.Contains(search,StringComparison.OrdinalIgnoreCase)||p.Value.Contains(search,StringComparison.OrdinalIgnoreCase)));
            return q.OrderBy(x=>x.AssetType).ThenBy(x=>x.Name).ToArray();
        } finally {_gate.Release();}
    }
    public async Task<NetworkAsset?> GetAssetAsync(Guid id,CancellationToken token=default)
    { await Ready(token);await _gate.WaitAsync(token);try{return _assets.FirstOrDefault(x=>x.Id==id);}finally{_gate.Release();} }
    public async Task<NetworkAsset> CreateAsync(NetworkAssetUpsertRequest request,CancellationToken token=default)
    {
        await Ready(token);await _gate.WaitAsync(token);
        try {var n=Normalize(request);Validate(n,null);var now=DateTimeOffset.UtcNow;
            var a=new NetworkAsset(Guid.NewGuid(),n.Type,n.Name,n.Parent,n.Reference,n.Status,n.Geometry,n.From,n.To,n.Properties,now,now);
            _assets.Add(a);await Save(token);return a;
        } finally {_gate.Release();}
    }
    public async Task<NetworkAsset?> UpdateAsync(Guid id,NetworkAssetUpsertRequest request,CancellationToken token=default)
    {
        await Ready(token);await _gate.WaitAsync(token);
        try {var i=_assets.FindIndex(x=>x.Id==id);if(i<0)return null;var n=Normalize(request);Validate(n,id);var old=_assets[i];
            if(_assets.Any(x=>x.ParentId==id)&&(n.Type!=old.AssetType||n.Parent!=old.ParentId))throw new InvalidOperationException("An asset with children cannot change type or parent.");
            if(_assets.Any(x=>x.FromSupportId==id||x.ToSupportId==id)&&(n.Type!="Support"||n.Parent!=old.ParentId))throw new InvalidOperationException("A support referenced by a span cannot change type or circuit.");
            var a=old with {AssetType=n.Type,Name=n.Name,ParentId=n.Parent,ExternalReference=n.Reference,Status=n.Status,GeometryGeoJson=n.Geometry,FromSupportId=n.From,ToSupportId=n.To,Properties=n.Properties,UpdatedAtUtc=DateTimeOffset.UtcNow};
            _assets[i]=a;await Save(token);return a;
        } finally {_gate.Release();}
    }
    public async Task<bool> DeleteAsync(Guid id,CancellationToken token=default)
    {
        await Ready(token);await _gate.WaitAsync(token);
        try {
            if(!_assets.Any(x=>x.Id==id))return false;
            if(_assets.Any(x=>x.ParentId==id))throw new InvalidOperationException("This asset has child assets. Move or delete its children first.");
            if(_links.Any(x=>x.NetworkAssetId==id))throw new InvalidOperationException("This asset has linked survey datasets. Remove its dataset links first.");
            if(_assets.Any(x=>x.FromSupportId==id||x.ToSupportId==id))throw new InvalidOperationException("This support is referenced by a span. Update the span first.");
            _assets.RemoveAll(x=>x.Id==id);await Save(token);return true;
        } finally {_gate.Release();}
    }
    public async Task<IReadOnlyList<NetworkDatasetAssociation>> GetLinksAsync(Guid assetId,CancellationToken token=default)
    {await Ready(token);await _gate.WaitAsync(token);try{return _links.Where(x=>x.NetworkAssetId==assetId).ToArray();}finally{_gate.Release();}}
    public async Task<NetworkDatasetAssociation> AddLinkAsync(Guid assetId,Guid datasetId,string? relationship,CancellationToken token=default)
    {
        await Ready(token);await _gate.WaitAsync(token);
        try {if(!_assets.Any(x=>x.Id==assetId))throw new KeyNotFoundException("The network asset was not found.");
            if(_links.Any(x=>x.NetworkAssetId==assetId&&x.DatasetId==datasetId))throw new InvalidOperationException("This dataset is already linked to the selected asset.");
            var link=new NetworkDatasetAssociation(Guid.NewGuid(),assetId,datasetId,Text(relationship,80,"Survey"),DateTimeOffset.UtcNow);_links.Add(link);await Save(token);return link;
        } finally {_gate.Release();}
    }
    public async Task<bool> RemoveLinkAsync(Guid id,CancellationToken token=default)
    {await Ready(token);await _gate.WaitAsync(token);try{var removed=_links.RemoveAll(x=>x.Id==id)>0;if(removed)await Save(token);return removed;}finally{_gate.Release();}}

    private Normalized Normalize(NetworkAssetUpsertRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);var type=Text(r.AssetType,20,"Asset type");
        if(type is not("Network" or "Route" or "Circuit" or "Span" or "Support"))throw new ArgumentException("Asset type must be Network, Route, Circuit, Span or Support.");
        var name=Text(r.Name,160,"Asset name");var status=string.IsNullOrWhiteSpace(r.Status)?"In service":Text(r.Status,40,"Status");
        var reference=string.IsNullOrWhiteSpace(r.ExternalReference)?null:Text(r.ExternalReference,120,"External reference");
        var props=r.Properties??[];if(props.Count>60||props.Any(p=>string.IsNullOrWhiteSpace(p.Key)||p.Key.Length>80||p.Value is null||p.Value.Length>1000||p.Key.Any(char.IsControl)))throw new ArgumentException("Properties must have at most 60 entries, with printable names up to 80 characters and values up to 1,000 characters.");
        if(r.GeometryGeoJson is {Length:>2_000_000})throw new ArgumentException("Asset geometry cannot exceed 2 MB.");
        if(!string.IsNullOrWhiteSpace(r.GeometryGeoJson)){using var d=JsonDocument.Parse(r.GeometryGeoJson);var root=d.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("type",out var t)||!new[]{"Point","MultiPoint","LineString","MultiLineString","Polygon","MultiPolygon"}.Contains(t.GetString(),StringComparer.Ordinal)||!root.TryGetProperty("coordinates",out var coords)||coords.ValueKind!=JsonValueKind.Array)throw new ArgumentException("Geometry must be a GeoJSON geometry object with coordinates.");}
        if(type!="Span"&&(r.FromSupportId.HasValue||r.ToSupportId.HasValue))throw new ArgumentException("Only Span assets can reference support endpoints.");
        if(type=="Span"&&r.FromSupportId.HasValue!=r.ToSupportId.HasValue)throw new ArgumentException("A span must specify both support endpoints or neither.");
        return new(type,name,r.ParentId,reference,status,string.IsNullOrWhiteSpace(r.GeometryGeoJson)?null:r.GeometryGeoJson,r.FromSupportId,r.ToSupportId,props);
    }
    private void Validate(Normalized n,Guid? updating)
    {
        if(n.Type=="Network"){if(n.Parent.HasValue)throw new ArgumentException("A Network cannot have a parent.");}
        else {if(!n.Parent.HasValue)throw new ArgumentException($"{n.Type} requires a parent asset.");
            var p=_assets.FirstOrDefault(x=>x.Id==n.Parent.Value&&x.Id!=updating)??throw new ArgumentException("The selected parent asset does not exist.");
            var allowed=n.Type switch{"Route"=>p.AssetType=="Network","Circuit"=>p.AssetType=="Route","Span" or "Support"=>p.AssetType=="Circuit",_=>false};
            if(!allowed)throw new ArgumentException($"{n.Type} must be parented by the correct level of the Network > Route > Circuit hierarchy.");}
        if(n.From.HasValue){var from=_assets.FirstOrDefault(x=>x.Id==n.From.Value&&x.AssetType=="Support");var to=_assets.FirstOrDefault(x=>x.Id==n.To!.Value&&x.AssetType=="Support");
            if(from is null||to is null||from.Id==to.Id||from.ParentId!=n.Parent||to.ParentId!=n.Parent)throw new ArgumentException("Span endpoints must be two distinct Support assets belonging to the same circuit.");}
    }
    private async Task Save(CancellationToken token)
    {
        var tmp=_path+".tmp";await using(var stream=new FileStream(tmp,FileMode.Create,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous|FileOptions.WriteThrough)){
            await JsonSerializer.SerializeAsync(stream,new State(_assets.ToArray(),_links.ToArray()),JsonOptions,token);await stream.FlushAsync(token);}
        File.Move(tmp,_path,true);
    }
    private static string Text(string? s,int max,string field){s=s?.Trim();if(string.IsNullOrWhiteSpace(s)||s.Length>max||s.Any(char.IsControl))throw new ArgumentException($"{field} must contain 1-{max} printable characters.");return s;}
    private sealed record State(IReadOnlyList<NetworkAsset>? Assets,IReadOnlyList<NetworkDatasetAssociation>? Links);
    private sealed record Normalized(string Type,string Name,Guid? Parent,string? Reference,string Status,string? Geometry,Guid? From,Guid? To,Dictionary<string,string> Properties);
    public ValueTask DisposeAsync() { _gate.Dispose(); return ValueTask.CompletedTask; }
}