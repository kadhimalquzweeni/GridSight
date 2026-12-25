using System.Net.Http;
using System.IO;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GridSight.Desktop.Services;

public sealed class GridSightDatasetApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
    private readonly HttpClient _http;

    public GridSightDatasetApiClient(string baseUrl, string apiKey)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Enter a valid HTTP or HTTPS API address.", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length < 32)
            throw new ArgumentException("The API key must contain at least 32 characters.", nameof(apiKey));
        _http = new HttpClient { BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/") };
        _http.DefaultRequestHeaders.Add("X-GridSight-Api-Key", apiKey);
        _http.Timeout = TimeSpan.FromMinutes(15);
    }

    public async Task<NetworkAssessmentBatchDto> SubmitNetworkAssessmentAsync(
        NetworkAssessmentRequestDto request, CancellationToken token = default)
    {
        using var response = await _http.PostAsJsonAsync("api/v1/network/assessments", request, JsonOptions, token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<NetworkAssessmentBatchDto>(JsonOptions, token)
            ?? throw new InvalidDataException("The API returned an empty network assessment response.");
    }

    public async Task DownloadNetworkMapAsync(string destinationPath, Guid? networkId = null, CancellationToken token = default)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var query = networkId.HasValue ? "?networkId=" + Uri.EscapeDataString(networkId.Value.ToString()) + "&limit=20000" : "?limit=20000";
        using var response = await _http.GetAsync("api/v1/network/map" + query,
            HttpCompletionOption.ResponseHeadersRead, token);
        await EnsureSuccessAsync(response, token);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var destination = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, 1024 * 1024, token);
        await destination.FlushAsync(token);
    }

    public async Task<IReadOnlyList<NetworkAssetDto>> GetNetworkAssetsAsync(string? type = null, string? search = null, CancellationToken token = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(type)) query.Add("type=" + Uri.EscapeDataString(type));
        if (!string.IsNullOrWhiteSpace(search)) query.Add("search=" + Uri.EscapeDataString(search));
        var suffix = query.Count == 0 ? string.Empty : "?" + string.Join("&", query);
        using var response = await _http.GetAsync("api/v1/network/assets" + suffix, token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<List<NetworkAssetDto>>(JsonOptions, token) ?? [];
    }

    public async Task<NetworkAssetDto> SaveNetworkAssetAsync(Guid? id, NetworkAssetUpsertDto request, CancellationToken token = default)
    {
        using var response = id.HasValue
            ? await _http.PutAsJsonAsync("api/v1/network/assets/" + id.Value, request, JsonOptions, token)
            : await _http.PostAsJsonAsync("api/v1/network/assets", request, JsonOptions, token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<NetworkAssetDto>(JsonOptions, token)
            ?? throw new InvalidDataException("The API returned an empty network asset.");
    }

    public async Task DeleteNetworkAssetAsync(Guid id, CancellationToken token = default)
    {
        using var response = await _http.DeleteAsync("api/v1/network/assets/" + id, token);
        await EnsureSuccessAsync(response, token);
    }

    public async Task<IReadOnlyList<NetworkDatasetLinkDto>> GetNetworkDatasetLinksAsync(Guid assetId, CancellationToken token = default)
    {
        using var response = await _http.GetAsync("api/v1/network/assets/" + assetId + "/datasets", token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<List<NetworkDatasetLinkDto>>(JsonOptions, token) ?? [];
    }

    public async Task AddNetworkDatasetLinkAsync(Guid assetId, Guid datasetId, string relationship, CancellationToken token = default)
    {
        using var response = await _http.PostAsJsonAsync("api/v1/network/assets/" + assetId + "/datasets",
            new NetworkDatasetLinkRequestDto { DatasetId = datasetId, Relationship = relationship }, JsonOptions, token);
        await EnsureSuccessAsync(response, token);
    }

    public async Task RemoveNetworkDatasetLinkAsync(Guid linkId, CancellationToken token = default)
    {
        using var response = await _http.DeleteAsync("api/v1/network/dataset-links/" + linkId, token);
        await EnsureSuccessAsync(response, token);
    }

    public async Task<IReadOnlyList<DatasetDto>> GetDatasetsAsync(string? type, string? name, CancellationToken token = default)
    {
        var query = new List<string> { "limit=500" };
        if (!string.IsNullOrWhiteSpace(type)) query.Add("datasetType=" + Uri.EscapeDataString(type));
        if (!string.IsNullOrWhiteSpace(name)) query.Add("name=" + Uri.EscapeDataString(name));
        using var response = await _http.GetAsync("api/v1/datasets?" + string.Join("&", query), token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<List<DatasetDto>>(JsonOptions, token) ?? [];
    }

    public async Task DownloadDatasetAsync(Guid id, string destinationPath, CancellationToken token = default)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var response = await _http.GetAsync($"api/v1/datasets/{id}/content",
            HttpCompletionOption.ResponseHeadersRead, token);
        await EnsureSuccessAsync(response, token);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var destination = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, 1024 * 1024, token);
        await destination.FlushAsync(token);
    }

    public async Task DownloadPointCloudPreviewAsync(Guid id, string destinationPath, int maximumPoints = 100_000, CancellationToken token = default)
    {
        if (maximumPoints is < 1_000 or > 250_000)
            throw new ArgumentOutOfRangeException(nameof(maximumPoints), "Preview point limit must be between 1,000 and 250,000.");
        var fullPath = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var response = await _http.GetAsync(
            $"api/v1/datasets/{id}/point-cloud-preview?maxPoints={maximumPoints}",
            HttpCompletionOption.ResponseHeadersRead, token);
        await EnsureSuccessAsync(response, token);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var destination = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, 1024 * 1024, token);
        await destination.FlushAsync(token);
    }

    public async Task<DatasetPreviewDto> GetPreviewAsync(Guid id, CancellationToken token = default)
    {
        using var response = await _http.GetAsync($"api/v1/datasets/{id}/preview", token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<DatasetPreviewDto>(JsonOptions, token)
            ?? throw new InvalidDataException("The API returned an empty dataset preview.");
    }

    public async Task<IReadOnlyList<DatasetDto>> GetVersionsAsync(Guid id, CancellationToken token = default)
    {
        using var response = await _http.GetAsync($"api/v1/datasets/{id}/versions", token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<List<DatasetDto>>(JsonOptions, token) ?? [];
    }

    public async Task<DatasetOverlapDto> GetOverlapsAsync(Guid id, CancellationToken token = default)
    {
        using var response = await _http.GetAsync($"api/v1/datasets/{id}/overlaps", token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<DatasetOverlapDto>(JsonOptions, token)
            ?? throw new InvalidDataException("The API returned an empty overlap response.");
    }

    public async Task<DatasetJobDto> SubmitAnalysisAsync(DatasetAnalysisRequest request, CancellationToken token = default)
    {
        using var response = await _http.PostAsJsonAsync("api/v1/jobs", request, JsonOptions, token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<DatasetJobDto>(JsonOptions, token)
            ?? throw new InvalidDataException("The API returned an empty job response.");
    }

    public async Task<IReadOnlyList<DatasetArtifactDto>> GetArtifactsAsync(Guid runId, CancellationToken token = default)
    {
        using var response = await _http.GetAsync($"api/v1/runs/{runId}/artifacts", token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<List<DatasetArtifactDto>>(JsonOptions, token) ?? [];
    }

    public async Task DownloadArtifactAsync(Guid runId, string fileName, string destinationPath, CancellationToken token = default)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var response = await _http.GetAsync(
            $"api/v1/runs/{runId}/artifacts/{Uri.EscapeDataString(fileName)}",
            HttpCompletionOption.ResponseHeadersRead, token);
        await EnsureSuccessAsync(response, token);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var destination = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, 1024 * 1024, token);
        await destination.FlushAsync(token);
    }

    public async Task<DatasetJobDto> GetJobAsync(Guid id, CancellationToken token = default)
    {
        using var response = await _http.GetAsync($"api/v1/jobs/{id}", token);
        await EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<DatasetJobDto>(JsonOptions, token)
            ?? throw new InvalidDataException("The API returned an empty job response.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(token);
        var message = body;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error)) message = error.GetString() ?? body;
            else if (document.RootElement.TryGetProperty("detail", out var detail)) message = detail.GetString() ?? body;
        }
        catch (JsonException) { }
        throw new HttpRequestException($"GridSight API returned {(int)response.StatusCode} ({response.ReasonPhrase}): {message}");
    }

    public void Dispose() => _http.Dispose();
}

public sealed record DatasetDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DatasetType { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public DateTimeOffset UploadedAtUtc { get; init; }
    public DateOnly? SurveyDate { get; init; }
    public int Version { get; init; }
    public long? FeatureCount { get; init; }
    public ulong? PointCount { get; init; }
    public DatasetSpatialDto? SpatialMetadata { get; init; }
    public string DisplayType => DatasetType;
    public string DisplayVersion => "v" + Version;
    public string DisplaySize => SizeBytes >= 1024L * 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024 * 1024):0.00} GB"
        : SizeBytes >= 1024L * 1024 ? $"{SizeBytes / (1024d * 1024):0.0} MB" : $"{SizeBytes / 1024d:0} KB";
    public string DisplayCount => PointCount.HasValue ? PointCount.Value.ToString("N0") + " points"
        : FeatureCount.HasValue ? FeatureCount.Value.ToString("N0") + " features" : "—";
}

public sealed record DatasetSpatialDto
{
    public string CoordinateReferenceSystem { get; init; } = "Unknown";
    public string HorizontalUnits { get; init; } = "Unknown";
    public string VerticalUnits { get; init; } = "Unknown";
    public double MinX { get; init; }
    public double MinY { get; init; }
    public double MaxX { get; init; }
    public double MaxY { get; init; }
    public double? MinZ { get; init; }
    public double? MaxZ { get; init; }
    public string ExtentType { get; init; } = string.Empty;
}

public sealed record DatasetPreviewDto
{
    public Guid DatasetId { get; init; }
    public string CoordinateReferenceSystem { get; init; } = string.Empty;
    public string HorizontalUnits { get; init; } = string.Empty;
    public string VerticalUnits { get; init; } = string.Empty;
    public double[] Bounds { get; init; } = [];
    public string PreviewKind { get; init; } = string.Empty;
    public string Note { get; init; } = string.Empty;
}

public sealed record DatasetOverlapDto
{
    public Guid SourceDatasetId { get; init; }
    public string SourceCoordinateReferenceSystem { get; init; } = string.Empty;
    public List<DatasetOverlapItemDto> Comparisons { get; init; } = [];
}

public sealed record DatasetOverlapItemDto
{
    public Guid DatasetId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DatasetType { get; init; } = string.Empty;
    public int Version { get; init; }
    public bool Comparable { get; init; }
    public double? OverlapArea { get; init; }
    public double? OverlapPercentOfSmallerExtent { get; init; }
    public string Reason { get; init; } = string.Empty;
}

public sealed record DatasetJobDto
{
    public Guid JobId { get; init; }
    public Guid Id { get; init; }
    public string State { get; init; } = string.Empty;
    public int ProgressPercent { get; init; }
    public string Stage { get; init; } = string.Empty;
    public string? Error { get; init; }
    public Guid? RunId { get; init; }
}

public sealed record DatasetArtifactDto
{
    public string FileName { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public DateTimeOffset LastModifiedUtc { get; init; }
}

public sealed record DatasetAnalysisRequest
{
    public Guid? CorridorDatasetId { get; init; }
    public Guid? VegetationDatasetId { get; init; }
    public Guid? PointCloudDatasetId { get; init; }
    public double BufferMeters { get; init; } = 25;
    public Guid? BaselinePointCloudDatasetId { get; init; }
    public string? BaselineSurveyDate { get; init; }
    public string? SurveyDate { get; init; }
    public double ChangeCellSizeMetres { get; init; } = 2;
    public double ChangeHeightThresholdSourceUnits { get; init; } = 0.5;
    public bool ConfirmVerticalReferenceCompatibility { get; init; }
}

public sealed record NetworkAssetDto
{
    public Guid Id { get; init; }
    public string AssetType { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public Guid? ParentId { get; init; }
    public string? ExternalReference { get; init; }
    public string Status { get; init; } = string.Empty;
    public string? GeometryGeoJson { get; init; }
    public Guid? FromSupportId { get; init; }
    public Guid? ToSupportId { get; init; }
    public Dictionary<string, string> Properties { get; init; } = [];
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}
public sealed record NetworkAssetUpsertDto
{
    public string AssetType { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public Guid? ParentId { get; init; }
    public string? ExternalReference { get; init; }
    public string? Status { get; init; }
    public string? GeometryGeoJson { get; init; }
    public Guid? FromSupportId { get; init; }
    public Guid? ToSupportId { get; init; }
    public Dictionary<string, string>? Properties { get; init; }
}
public sealed record NetworkDatasetLinkRequestDto { public Guid DatasetId { get; init; } public string Relationship { get; init; } = "Survey"; }
public sealed record NetworkDatasetLinkDto
{
    public Guid Id { get; init; }
    public Guid NetworkAssetId { get; init; }
    public Guid DatasetId { get; init; }
    public string Relationship { get; init; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DatasetType { get; init; } = string.Empty;
    public DateOnly? SurveyDate { get; init; }
    public int Version { get; init; }
}

public sealed record NetworkAssessmentRequestDto
{
    public Guid AssetId { get; init; }
    public bool CompareLatestSurveys { get; init; }
    public bool ConfirmVerticalReferenceCompatibility { get; init; }
    public double BufferMeters { get; init; } = 25;
}
public sealed record NetworkAssessmentBatchDto
{
    public Guid AssessmentId { get; init; }
    public Guid SelectedAssetId { get; init; }
    public int RequestedCircuitCount { get; init; }
    public int QueuedCircuitCount { get; init; }
    public int QueuedJobCount { get; init; }
    public int SkippedCircuitCount { get; init; }
    public List<NetworkAssessmentJobDto> Jobs { get; init; } = [];
    public List<NetworkAssessmentSkippedDto> Skipped { get; init; } = [];
}
public sealed record NetworkAssessmentJobDto
{
    public List<Guid> CircuitIds { get; init; } = [];
    public List<string> CircuitNames { get; init; } = [];
    public string RouteName { get; init; } = string.Empty;
    public string NetworkName { get; init; } = string.Empty;
    public Guid JobId { get; init; }
    public string? InputDatasetType { get; init; }
    public Guid? InputDatasetId { get; init; }
    public Guid? BaselinePointCloudDatasetId { get; init; }
}
public sealed record NetworkAssessmentSkippedDto
{
    public Guid CircuitId { get; init; }
    public string CircuitName { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}
