using GridSight.Api.Storage;

namespace GridSight.Api;

public sealed record NetworkCircuitAssessmentPlan(
    Guid CircuitId, string CircuitName, string RouteName, string NetworkName,
    Guid? CorridorDatasetId, Guid? InputDatasetId, string? InputDatasetType,
    Guid? BaselinePointCloudDatasetId, string? SkipReason)
{
    public bool IsReady => SkipReason is null && CorridorDatasetId.HasValue && InputDatasetId.HasValue;
}

public static class NetworkAssessmentPlanner
{
    public static IReadOnlyList<NetworkCircuitAssessmentPlan> Build(
        Guid selectedAssetId,
        IReadOnlyList<NetworkAsset> assets,
        IReadOnlyList<NetworkDatasetAssociation> links,
        IReadOnlyList<GridSightDataset> datasets,
        bool compareLatestSurveys)
    {
        var byId = assets.ToDictionary(asset => asset.Id);
        if (!byId.TryGetValue(selectedAssetId, out var selected))
            throw new KeyNotFoundException("The selected network asset was not found.");

        var descendants = new HashSet<Guid> { selectedAssetId };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var asset in assets)
                if (asset.ParentId.HasValue && descendants.Contains(asset.ParentId.Value)
                    && descendants.Add(asset.Id)) changed = true;
        }

        var circuits = assets.Where(asset => asset.AssetType == "Circuit" && descendants.Contains(asset.Id))
            .OrderBy(asset => asset.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (circuits.Length == 0)
            throw new ArgumentException("The selected Network, Route or Circuit contains no registered circuits.");

        var datasetById = datasets.ToDictionary(dataset => dataset.Id);
        var linksByAsset = links.GroupBy(link => link.NetworkAssetId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var plans = new List<NetworkCircuitAssessmentPlan>();

        foreach (var circuit in circuits)
        {
            var ancestry = new List<NetworkAsset> { circuit };
            var parentId = circuit.ParentId;
            while (parentId.HasValue && byId.TryGetValue(parentId.Value, out var parent))
            {
                ancestry.Add(parent);
                parentId = parent.ParentId;
            }
            var route = ancestry.FirstOrDefault(asset => asset.AssetType == "Route");
            var network = ancestry.FirstOrDefault(asset => asset.AssetType == "Network");

            // Circuit-specific links win over inherited route/network links. Span links
            // are also considered, but support-level links are deliberately excluded.
            var scope = new Dictionary<Guid, int>();
            for (var i = 0; i < ancestry.Count; i++) scope[ancestry[i].Id] = i;
            foreach (var asset in assets.Where(asset => asset.AssetType == "Span"
                && asset.ParentId == circuit.Id)) scope[asset.Id] = 20;
            var linked = scope.SelectMany(pair => linksByAsset.TryGetValue(pair.Key, out var values)
                    ? values.Select(link => (Link: link, Rank: pair.Value))
                    : [])
                .Where(item => datasetById.ContainsKey(item.Link.DatasetId))
                .OrderBy(item => item.Rank).ThenBy(item => item.Link.CreatedAtUtc)
                .ToArray();

            var corridor = linked.Where(item => datasetById[item.Link.DatasetId].DatasetType == "Corridor")
                .Select(item => datasetById[item.Link.DatasetId]).FirstOrDefault();
            var pointCloudLinks = linked.Where(item => datasetById[item.Link.DatasetId].DatasetType == "PointCloud")
                .GroupBy(item => item.Link.DatasetId).Select(group => group.OrderBy(item => item.Rank).First())
                .Select(item => (Dataset: datasetById[item.Link.DatasetId], item.Link.Relationship, item.Rank))
                .ToArray();
            var baselineMarked = pointCloudLinks.Where(item => item.Relationship.Contains("baseline", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Rank).ThenBy(item => item.Dataset.SurveyDate).FirstOrDefault();
            var currentMarked = pointCloudLinks.Where(item => item.Relationship.Contains("current", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Rank).ThenByDescending(item => item.Dataset.SurveyDate).FirstOrDefault();
            var currentCandidates = pointCloudLinks.Where(item =>
                !item.Relationship.Contains("baseline", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Rank).ThenByDescending(item => item.Dataset.SurveyDate).ToArray();
            var current = currentMarked.Dataset is not null ? currentMarked.Dataset
                : currentCandidates.FirstOrDefault().Dataset;
            GridSightDataset? baseline = compareLatestSurveys ? baselineMarked.Dataset : null;
            if (baseline is null && compareLatestSurveys && current is not null)
                baseline = pointCloudLinks.Where(item => item.Dataset.Id != current.Id)
                    .OrderBy(item => item.Rank).ThenByDescending(item => item.Dataset.SurveyDate)
                    .Select(item => item.Dataset).FirstOrDefault();

            GridSightDataset? vegetation = linked.Where(item => datasetById[item.Link.DatasetId].DatasetType == "Vegetation")
                .Select(item => datasetById[item.Link.DatasetId]).FirstOrDefault();
            var input = current ?? vegetation;
            var inputType = current is not null ? "PointCloud" : vegetation is not null ? "Vegetation" : null;
            string? skip = corridor is null ? "No Corridor dataset is linked to this circuit, its route, network or spans."
                : input is null ? "No PointCloud or Vegetation dataset is linked to this circuit, its route, network or spans."
                : null;
            if (compareLatestSurveys && inputType == "PointCloud" && baseline is null)
                skip = "Repeat-survey comparison was requested, but no baseline PointCloud dataset could be resolved.";
            plans.Add(new NetworkCircuitAssessmentPlan(circuit.Id, circuit.Name, route?.Name ?? "Unassigned route",
                network?.Name ?? "Unassigned network", corridor?.Id, input?.Id, inputType,
                baseline?.Id, skip));
        }
        return plans;
    }
}
