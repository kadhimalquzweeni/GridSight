using GridSight.Api;
using GridSight.Api.Storage;
using Xunit;

namespace GridSight.Tests;

public sealed class NetworkAssessmentPlannerTests
{
    [Fact]
    public void InheritsNetworkCorridorAndResolvesCircuitSpecificLatestSurveys()
    {
        var now = DateTimeOffset.UtcNow;
        var networkId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var circuitA = Guid.NewGuid();
        var circuitB = Guid.NewGuid();
        var assets = new[]
        {
            Asset(networkId, "Network", "North", null),
            Asset(routeId, "Route", "Route 1", networkId),
            Asset(circuitA, "Circuit", "Circuit A", routeId),
            Asset(circuitB, "Circuit", "Circuit B", routeId),
            Asset(Guid.NewGuid(), "Span", "A-1", circuitA),
            Asset(Guid.NewGuid(), "Span", "B-1", circuitB),
        };
        var corridor = Dataset(Guid.NewGuid(), "Corridor", "North corridor", null, 1);
        var oldA = Dataset(Guid.NewGuid(), "PointCloud", "Circuit A survey", new DateOnly(2025, 1, 1), 1);
        var currentA = Dataset(Guid.NewGuid(), "PointCloud", "Circuit A survey", new DateOnly(2026, 1, 1), 2);
        var currentB = Dataset(Guid.NewGuid(), "PointCloud", "Circuit B survey", new DateOnly(2026, 2, 1), 1);
        var links = new[]
        {
            Link(networkId, corridor.Id, "Corridor", now),
            Link(circuitA, oldA.Id, "Baseline", now.AddMinutes(1)),
            Link(circuitA, currentA.Id, "Current", now.AddMinutes(2)),
            Link(circuitB, currentB.Id, "Current", now.AddMinutes(3)),
        };

        var plans = NetworkAssessmentPlanner.Build(networkId, assets, links,
            [corridor, oldA, currentA, currentB], compareLatestSurveys: true);

        Assert.Equal(2, plans.Count);
        var a = Assert.Single(plans, item => item.CircuitId == circuitA);
        Assert.True(a.IsReady);
        Assert.Equal(corridor.Id, a.CorridorDatasetId);
        Assert.Equal(currentA.Id, a.InputDatasetId);
        Assert.Equal(oldA.Id, a.BaselinePointCloudDatasetId);
        var b = Assert.Single(plans, item => item.CircuitId == circuitB);
        Assert.True(b.IsReady);
        Assert.Equal(currentB.Id, b.InputDatasetId);
        Assert.Null(b.BaselinePointCloudDatasetId);
        Assert.Equal("Route 1", b.RouteName);
        Assert.Equal("North", b.NetworkName);
    }

    [Fact]
    public void ReportsCircuitsWithMissingDatasetsInsteadOfSilentlyDroppingThem()
    {
        var networkId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var circuitId = Guid.NewGuid();
        var assets = new[]
        {
            Asset(networkId, "Network", "North", null),
            Asset(routeId, "Route", "Route 1", networkId),
            Asset(circuitId, "Circuit", "Circuit A", routeId),
        };

        var plans = NetworkAssessmentPlanner.Build(networkId, assets, [],
            Array.Empty<GridSightDataset>(), compareLatestSurveys: false);

        var plan = Assert.Single(plans);
        Assert.False(plan.IsReady);
        Assert.Contains("No Corridor dataset", plan.SkipReason);
    }

    [Fact]
    public void RejectsSelectionThatContainsNoCircuits()
    {
        var networkId = Guid.NewGuid();
        var assets = new[] { Asset(networkId, "Network", "Empty network", null) };
        Assert.Throws<ArgumentException>(() => NetworkAssessmentPlanner.Build(networkId,
            assets, [], Array.Empty<GridSightDataset>(), compareLatestSurveys: false));
    }

    private static NetworkAsset Asset(Guid id, string type, string name, Guid? parent) =>
        new(id, type, name, parent, null, "In service", null, null, null,
            new Dictionary<string, string>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static NetworkDatasetAssociation Link(Guid assetId, Guid datasetId, string relationship, DateTimeOffset created) =>
        new(Guid.NewGuid(), assetId, datasetId, relationship, created);

    private static GridSightDataset Dataset(Guid id, string type, string name, DateOnly? date, int version) =>
        new(id, name, type, "source.geojson", id.ToString("N") + "/source.geojson",
            100, new string('a', 64), DateTimeOffset.UtcNow, date, version,
            type == "Corridor" ? 1 : null, type == "PointCloud" ? 1000UL : null, null);
}
