namespace GridSight.Api.Storage;

public interface INetworkAssetCatalog : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken token = default);
    Task<IReadOnlyList<NetworkAsset>> GetAssetsAsync(string? type = null, Guid? parentId = null, string? search = null, string? status = null, CancellationToken token = default);
    Task<NetworkAsset?> GetAssetAsync(Guid id, CancellationToken token = default);
    Task<NetworkAsset> CreateAsync(NetworkAssetUpsertRequest request, CancellationToken token = default);
    Task<NetworkAsset?> UpdateAsync(Guid id, NetworkAssetUpsertRequest request, CancellationToken token = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken token = default);
    Task<IReadOnlyList<NetworkDatasetAssociation>> GetLinksAsync(Guid assetId, CancellationToken token = default);
    Task<NetworkDatasetAssociation> AddLinkAsync(Guid assetId, Guid datasetId, string? relationship, CancellationToken token = default);
    Task<bool> RemoveLinkAsync(Guid id, CancellationToken token = default);
}
