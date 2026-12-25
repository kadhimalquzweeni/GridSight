using GridSight.Api.Storage;
using Xunit;

namespace GridSight.Tests;

[Collection("PostGIS network asset catalogue")]
public sealed class PostgresNetworkAssetCatalogTests
{
    [Fact]
    public async Task PersistsHierarchyAndQueriesSpatialAssetsThroughPostgis()
    {
        var connectionString = Environment.GetEnvironmentVariable("GRIDSIGHT_POSTGRES_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var root = Path.Combine(Path.GetTempPath(), "GridSightPostgresNetworkTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var catalog = new PostgresNetworkAssetCatalog(connectionString, root);
        await catalog.InitializeAsync();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var network = await catalog.CreateAsync(new("Network", "Integration network " + suffix, null, null, null, null, null, null, null));
        var route = await catalog.CreateAsync(new("Route", "Integration route " + suffix, network.Id, null, null, null, null, null, null));
        var circuit = await catalog.CreateAsync(new("Circuit", "Integration circuit " + suffix, route.Id, null, null, null, null, null, null));
        var first = await catalog.CreateAsync(new("Support", "Support A " + suffix, circuit.Id, null, null,
            """{"type":"Point","coordinates":[-1.5,54.2]}""", null, null, null));
        var second = await catalog.CreateAsync(new("Support", "Support B " + suffix, circuit.Id, null, null,
            """{"type":"Point","coordinates":[-1.49,54.21]}""", null, null, null));
        var span = await catalog.CreateAsync(new("Span", "Span A-B " + suffix, circuit.Id, null, null,
            """{"type":"LineString","coordinates":[[-1.5,54.2],[-1.49,54.21]]}""", first.Id, second.Id, null));

        try
        {
            var links = await catalog.AddLinkAsync(span.Id, Guid.NewGuid(), "LiDAR survey");
            Assert.Equal(span.Id, links.NetworkAssetId);
            Assert.Single(await catalog.GetLinksAsync(span.Id));

            var featureCollection = await catalog.GetAssetsGeoJsonAsync(networkId: network.Id);
            using var document = System.Text.Json.JsonDocument.Parse(featureCollection);
            Assert.Equal("FeatureCollection", document.RootElement.GetProperty("type").GetString());
            Assert.Equal(3, document.RootElement.GetProperty("features").GetArrayLength());

            var nearest = await catalog.FindNearestAssetsAsync(
                """{"type":"Point","coordinates":[-1.5,54.2]}""", "Support", 10, 5);
            Assert.Equal(first.Id, Assert.Single(nearest).Asset.Id);
            Assert.InRange(nearest[0].DistanceMetres, 0, 0.01);

            Assert.Equal(6, (await catalog.GetAssetsAsync(search: suffix)).Count);
            await catalog.RemoveLinkAsync(links.Id);
        }
        finally
        {
            foreach (var link in await catalog.GetLinksAsync(span.Id))
                await catalog.RemoveLinkAsync(link.Id);
            await catalog.DeleteAsync(span.Id);
            await catalog.DeleteAsync(second.Id);
            await catalog.DeleteAsync(first.Id);
            await catalog.DeleteAsync(circuit.Id);
            await catalog.DeleteAsync(route.Id);
            await catalog.DeleteAsync(network.Id);
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task MigratesLegacyJsonAssetsAndDatasetLinksToPostgis()
    {
        var connectionString = Environment.GetEnvironmentVariable("GRIDSIGHT_POSTGRES_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var root = Path.Combine(Path.GetTempPath(), "GridSightPostgresNetworkMigration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var network = new NetworkAsset(Guid.NewGuid(), "Network", "Legacy migration " + Guid.NewGuid().ToString("N")[..8],
            null, null, "In service", null, null, null, new(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var link = new NetworkDatasetAssociation(Guid.NewGuid(), network.Id, Guid.NewGuid(), "Legacy survey", DateTimeOffset.UtcNow);
        var json = System.Text.Json.JsonSerializer.Serialize(new { Assets = new[] { network }, Links = new[] { link } });
        await File.WriteAllTextAsync(Path.Combine(root, "network-assets.json"), json);

        await using var catalog = new PostgresNetworkAssetCatalog(connectionString, root);
        await catalog.InitializeAsync();
        try
        {
            Assert.Equal(network.Id, (await catalog.GetAssetAsync(network.Id))?.Id);
            Assert.Equal(link.Id, Assert.Single(await catalog.GetLinksAsync(network.Id)).Id);
        }
        finally
        {
            await catalog.RemoveLinkAsync(link.Id);
            await catalog.DeleteAsync(network.Id);
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}

[CollectionDefinition("PostGIS network asset catalogue", DisableParallelization = true)]
public sealed class PostgisNetworkAssetCollection { }
