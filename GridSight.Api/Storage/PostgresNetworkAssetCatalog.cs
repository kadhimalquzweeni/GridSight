using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GridSight.Api.Storage;

/// <summary>A network asset matched by a PostGIS proximity query.</summary>
public sealed record NetworkAssetSpatialMatch(NetworkAsset Asset, double DistanceMetres);

/// <summary>PostGIS-backed network asset register. All geometries are stored in WGS84.</summary>
public sealed class PostgresNetworkAssetCatalog : INetworkAssetCatalog
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _legacyPath;
    private readonly SemaphoreSlim _migrationGate = new(1, 1);
    private bool _initialized;

    public PostgresNetworkAssetCatalog(string connectionString, string legacyRoot)
    {
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _legacyPath = Path.Combine(Path.GetFullPath(legacyRoot), "network-assets.json");
    }

    public async Task InitializeAsync(CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token);
        try
        {
            if (_initialized) return;
            await using var connection = await _dataSource.OpenConnectionAsync(token);
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE EXTENSION IF NOT EXISTS postgis;
                    CREATE TABLE IF NOT EXISTS network_assets (
                        id UUID PRIMARY KEY,
                        asset_type TEXT NOT NULL CHECK (asset_type IN ('Network','Route','Circuit','Span','Support')),
                        name TEXT NOT NULL,
                        parent_id UUID NULL REFERENCES network_assets(id) ON DELETE RESTRICT,
                        external_reference TEXT NULL,
                        status TEXT NOT NULL,
                        geometry geometry(Geometry,4326) NULL,
                        from_support_id UUID NULL REFERENCES network_assets(id) ON DELETE RESTRICT,
                        to_support_id UUID NULL REFERENCES network_assets(id) ON DELETE RESTRICT,
                        properties JSONB NOT NULL DEFAULT '{}'::jsonb,
                        created_at_utc TIMESTAMPTZ NOT NULL,
                        updated_at_utc TIMESTAMPTZ NOT NULL,
                        CHECK ((asset_type = 'Network' AND parent_id IS NULL) OR (asset_type <> 'Network' AND parent_id IS NOT NULL)),
                        CHECK ((asset_type = 'Span') OR (from_support_id IS NULL AND to_support_id IS NULL)),
                        CHECK ((from_support_id IS NULL) = (to_support_id IS NULL)),
                        CHECK (from_support_id IS NULL OR from_support_id <> to_support_id)
                    );
                    CREATE TABLE IF NOT EXISTS network_dataset_associations (
                        id UUID PRIMARY KEY,
                        network_asset_id UUID NOT NULL REFERENCES network_assets(id) ON DELETE RESTRICT,
                        dataset_id UUID NOT NULL,
                        relationship TEXT NOT NULL,
                        created_at_utc TIMESTAMPTZ NOT NULL,
                        UNIQUE(network_asset_id, dataset_id)
                    );
                    CREATE INDEX IF NOT EXISTS ix_network_assets_parent ON network_assets(parent_id);
                    CREATE INDEX IF NOT EXISTS ix_network_assets_type_status ON network_assets(asset_type, status);
                    CREATE INDEX IF NOT EXISTS ix_network_assets_geometry ON network_assets USING GIST(geometry);
                    CREATE INDEX IF NOT EXISTS ix_network_assets_geography ON network_assets USING GIST ((geometry::geography));
                    CREATE INDEX IF NOT EXISTS ix_network_dataset_associations_asset ON network_dataset_associations(network_asset_id);
                    CREATE INDEX IF NOT EXISTS ix_network_dataset_associations_dataset ON network_dataset_associations(dataset_id);
                    """;
                await command.ExecuteNonQueryAsync(token);
            }
            await MigrateLegacyJsonAsync(connection, token);
            _initialized = true;
        }
        finally { _migrationGate.Release(); }
    }

    private async Task MigrateLegacyJsonAsync(NpgsqlConnection connection, CancellationToken token)
    {
        if (!File.Exists(_legacyPath)) return;
        await using var stream = File.OpenRead(_legacyPath);
        var state = await JsonSerializer.DeserializeAsync<LegacyState>(stream, cancellationToken: token);
        if (state is null || ((state.Assets?.Count ?? 0) == 0 && (state.Links?.Count ?? 0) == 0)) return;

        await using var transaction = await connection.BeginTransactionAsync(token);
        foreach (var asset in (state.Assets ?? []).OrderBy(x => x.AssetType switch { "Network" => 0, "Route" => 1, "Circuit" => 2, "Support" => 3, "Span" => 4, _ => 5 }))
            await InsertAssetAsync(connection, (NpgsqlTransaction)transaction, asset, token);
        foreach (var link in state.Links ?? [])
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (NpgsqlTransaction)transaction;
            command.CommandText = """
                INSERT INTO network_dataset_associations(id, network_asset_id, dataset_id, relationship, created_at_utc)
                VALUES (@id,@asset,@dataset,@relationship,@created)
                ON CONFLICT(network_asset_id,dataset_id) DO NOTHING;
                """;
            command.Parameters.AddWithValue("id", link.Id);
            command.Parameters.AddWithValue("asset", link.NetworkAssetId);
            command.Parameters.AddWithValue("dataset", link.DatasetId);
            command.Parameters.AddWithValue("relationship", link.Relationship);
            command.Parameters.AddWithValue("created", link.CreatedAtUtc);
            await command.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        // Keep the source JSON as a backup; migration is idempotent and never deletes user data.
    }

    public async Task<IReadOnlyList<NetworkAsset>> GetAssetsAsync(string? type = null, Guid? parentId = null,
        string? search = null, string? status = null, CancellationToken token = default)
    {
        await EnsureReady(token);
        var items = new List<NetworkAsset>();
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,asset_type,name,parent_id,external_reference,status,
                CASE WHEN geometry IS NULL THEN NULL ELSE ST_AsGeoJSON(geometry)::text END,
                from_support_id,to_support_id,properties::text,created_at_utc,updated_at_utc
            FROM network_assets
            WHERE (@type IS NULL OR asset_type ILIKE @type)
              AND (@parent IS NULL OR parent_id=@parent)
              AND (@status IS NULL OR status ILIKE @status)
              AND (@search IS NULL OR name ILIKE @pattern OR COALESCE(external_reference,'') ILIKE @pattern
                   OR properties::text ILIKE @pattern)
            ORDER BY asset_type,name;
            """;
        command.Parameters.Add("type", NpgsqlDbType.Text).Value = (object?)type ?? DBNull.Value;
        command.Parameters.Add("parent", NpgsqlDbType.Uuid).Value = (object?)parentId ?? DBNull.Value;
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = (object?)status ?? DBNull.Value;
        command.Parameters.Add("search", NpgsqlDbType.Text).Value = (object?)search ?? DBNull.Value;
        command.Parameters.Add("pattern", NpgsqlDbType.Text).Value = "%" + (search ?? "") + "%";
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) items.Add(ReadAsset(reader));
        return items;
    }

    public async Task<NetworkAsset?> GetAssetAsync(Guid id, CancellationToken token = default)
    {
        await EnsureReady(token);
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectAssetSql + " WHERE id=@id;";
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadAsset(reader) : null;
    }

    public async Task<NetworkAsset> CreateAsync(NetworkAssetUpsertRequest request, CancellationToken token = default)
    {
        await EnsureReady(token);
        var normalized = Normalize(request);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await ValidateRelationshipsAsync(connection, (NpgsqlTransaction)transaction, normalized, null, token);
        var asset = new NetworkAsset(id, normalized.Type, normalized.Name, normalized.Parent,
            normalized.Reference, normalized.Status, normalized.Geometry, normalized.From, normalized.To,
            normalized.Properties, now, now);
        await InsertAssetAsync(connection, (NpgsqlTransaction)transaction, asset, token);
        await transaction.CommitAsync(token);
        return asset;
    }

    public async Task<NetworkAsset?> UpdateAsync(Guid id, NetworkAssetUpsertRequest request, CancellationToken token = default)
    {
        await EnsureReady(token);
        var n = Normalize(request);
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var old = await GetAssetInTransactionAsync(connection, (NpgsqlTransaction)transaction, id, token);
        if (old is null) return null;
        await ValidateRelationshipsAsync(connection, (NpgsqlTransaction)transaction, n, id, token);
        await using (var guard = connection.CreateCommand())
        {
            guard.Transaction = (NpgsqlTransaction)transaction;
            guard.CommandText = """
                SELECT
                  EXISTS(SELECT 1 FROM network_assets WHERE parent_id=@id) AS has_children,
                  EXISTS(SELECT 1 FROM network_assets WHERE from_support_id=@id OR to_support_id=@id) AS has_spans
                """;
            guard.Parameters.AddWithValue("id", id);
            await using var reader = await guard.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            if (reader.GetBoolean(0) && (n.Type != old.AssetType || n.Parent != old.ParentId))
                throw new InvalidOperationException("An asset with children cannot change type or parent.");
            if (reader.GetBoolean(1) && (n.Type != "Support" || n.Parent != old.ParentId))
                throw new InvalidOperationException("A support referenced by a span cannot change type or circuit.");
        }
        var updated = old with { AssetType=n.Type, Name=n.Name, ParentId=n.Parent, ExternalReference=n.Reference,
            Status=n.Status, GeometryGeoJson=n.Geometry, FromSupportId=n.From, ToSupportId=n.To,
            Properties=n.Properties, UpdatedAtUtc=DateTimeOffset.UtcNow };
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (NpgsqlTransaction)transaction;
            AddAssetParameters(command, updated);
            command.CommandText = """
                UPDATE network_assets SET asset_type=@type,name=@name,parent_id=@parent,external_reference=@reference,
                  status=@status,geometry=@geometry,from_support_id=@from,to_support_id=@to,
                  properties=CAST(@properties AS jsonb),updated_at_utc=@updated WHERE id=@id;
                """;
            await command.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return updated;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken token = default)
    {
        await EnsureReady(token);
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM network_assets a WHERE id=@id
              AND NOT EXISTS(SELECT 1 FROM network_assets c WHERE c.parent_id=a.id)
              AND NOT EXISTS(SELECT 1 FROM network_assets s WHERE s.from_support_id=a.id OR s.to_support_id=a.id)
              AND NOT EXISTS(SELECT 1 FROM network_dataset_associations d WHERE d.network_asset_id=a.id);
            """;
        command.Parameters.AddWithValue("id", id);
        var count = await command.ExecuteNonQueryAsync(token);
        if (count == 1) return true;
        if (await GetAssetAsync(id, token) is null) return false;
        throw new InvalidOperationException("This asset has child assets, linked datasets or span references. Remove those relationships first.");
    }

    public async Task<IReadOnlyList<NetworkDatasetAssociation>> GetLinksAsync(Guid assetId, CancellationToken token = default)
    {
        await EnsureReady(token);
        var links = new List<NetworkDatasetAssociation>();
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,network_asset_id,dataset_id,relationship,created_at_utc FROM network_dataset_associations WHERE network_asset_id=@id ORDER BY created_at_utc DESC;";
        command.Parameters.AddWithValue("id", assetId);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            links.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),reader.GetString(3),reader.GetFieldValue<DateTimeOffset>(4)));
        return links;
    }

    public async Task<NetworkDatasetAssociation> AddLinkAsync(Guid assetId, Guid datasetId, string? relationship, CancellationToken token = default)
    {
        await EnsureReady(token);
        var link = new NetworkDatasetAssociation(Guid.NewGuid(),assetId,datasetId,string.IsNullOrWhiteSpace(relationship)?"Survey":relationship.Trim(),DateTimeOffset.UtcNow);
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO network_dataset_associations(id,network_asset_id,dataset_id,relationship,created_at_utc) VALUES(@id,@asset,@dataset,@relationship,@created) RETURNING id;";
        command.Parameters.AddWithValue("id",link.Id);
        command.Parameters.AddWithValue("asset",assetId);
        command.Parameters.AddWithValue("dataset",datasetId);
        command.Parameters.AddWithValue("relationship",link.Relationship);
        command.Parameters.AddWithValue("created",link.CreatedAtUtc);
        await command.ExecuteScalarAsync(token);
        return link;
    }

    public async Task<bool> RemoveLinkAsync(Guid id, CancellationToken token = default)
    {
        await EnsureReady(token);
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM network_dataset_associations WHERE id=@id;";
        command.Parameters.AddWithValue("id",id);
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<string> GetAssetsGeoJsonAsync(string? type = null, Guid? networkId = null,
        double? minX = null, double? minY = null, double? maxX = null, double? maxY = null,
        int limit = 5000, CancellationToken token = default)
    {
        await EnsureReady(token);
        if (limit is < 1 or > 20000) throw new ArgumentOutOfRangeException(nameof(limit));
        var bounds = new[] { minX, minY, maxX, maxY };
        var hasAnyBound = bounds.Any(value => value.HasValue);
        if (hasAnyBound && (bounds.Any(value => !value.HasValue)
            || !bounds.All(value => double.IsFinite(value!.Value))
            || minX!.Value >= maxX!.Value || minY!.Value >= maxY!.Value
            || minX.Value < -180 || maxX.Value > 180 || minY.Value < -90 || maxY.Value > 90))
            throw new ArgumentException("A valid WGS84 bounding box is required.");

        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(type)) filters.Add("a.asset_type=@type");
        if (networkId.HasValue)
            filters.Add("(a.id=@network OR a.parent_id=@network OR a.parent_id IN " +
                "(SELECT id FROM network_assets WHERE parent_id=@network) OR a.parent_id IN " +
                "(SELECT c.id FROM network_assets c JOIN network_assets r ON c.parent_id=r.id WHERE r.parent_id=@network))");
        if (hasAnyBound)
            filters.Add("a.geometry IS NOT NULL AND a.geometry && ST_MakeEnvelope(@minX,@minY,@maxX,@maxY,4326)");
        var where = filters.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", filters);

        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH selected AS (
              SELECT a.* FROM network_assets a
              {where}
              ORDER BY a.asset_type,a.name LIMIT @limit
            )
            SELECT jsonb_build_object('type','FeatureCollection','features',
              COALESCE(jsonb_agg(jsonb_build_object('type','Feature','id',id,
                'geometry',ST_AsGeoJSON(geometry)::jsonb,
                'properties',properties || jsonb_build_object('asset_id',id,'asset_type',asset_type,
                  'name',name,'status',status,'parent_id',parent_id,'external_reference',external_reference))), '[]'::jsonb))::text
            FROM selected WHERE geometry IS NOT NULL;
            """;
        if (!string.IsNullOrWhiteSpace(type)) command.Parameters.AddWithValue("type", type);
        if (networkId.HasValue) command.Parameters.AddWithValue("network", networkId.Value);
        if (hasAnyBound)
        {
            command.Parameters.AddWithValue("minX", minX!.Value);
            command.Parameters.AddWithValue("minY", minY!.Value);
            command.Parameters.AddWithValue("maxX", maxX!.Value);
            command.Parameters.AddWithValue("maxY", maxY!.Value);
        }
        command.Parameters.AddWithValue("limit", limit);
        return (string)(await command.ExecuteScalarAsync(token) ?? """{"type":"FeatureCollection","features":[]}""");
    }

    public async Task<IReadOnlyList<NetworkAssetSpatialMatch>> FindNearestAssetsAsync(string pointGeoJson,
        string? assetType = null, double maximumDistanceMetres = 500, int limit = 25,
        CancellationToken token = default)
    {
        await EnsureReady(token);
        if (string.IsNullOrWhiteSpace(pointGeoJson) || pointGeoJson.Length > 10000)
            throw new ArgumentException("A GeoJSON Point is required.");
        if (!double.IsFinite(maximumDistanceMetres) || maximumDistanceMetres <= 0 || maximumDistanceMetres > 100000)
            throw new ArgumentOutOfRangeException(nameof(maximumDistanceMetres), "Maximum distance must be greater than zero and no more than 100,000 metres.");
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 100.");

        using (var document = JsonDocument.Parse(pointGeoJson))
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || type.GetString() != "Point" || !root.TryGetProperty("coordinates", out var coordinates)
                || coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() < 2
                || coordinates[0].ValueKind != JsonValueKind.Number || coordinates[1].ValueKind != JsonValueKind.Number)
                throw new ArgumentException("A GeoJSON Point with longitude and latitude coordinates is required.");
            var longitude = coordinates[0].GetDouble();
            var latitude = coordinates[1].GetDouble();
            if (!double.IsFinite(longitude) || !double.IsFinite(latitude)
                || longitude is < -180 or > 180 || latitude is < -90 or > 90)
                throw new ArgumentException("Point coordinates must be valid WGS84 longitude and latitude.");
        }

        var matches = new List<NetworkAssetSpatialMatch>();
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH query_point AS (
                SELECT ST_SetSRID(ST_GeomFromGeoJSON(@point),4326)::geography AS geog
            )
            SELECT a.id,a.asset_type,a.name,a.parent_id,a.external_reference,a.status,
                ST_AsGeoJSON(a.geometry)::text,a.from_support_id,a.to_support_id,a.properties::text,
                a.created_at_utc,a.updated_at_utc,
                ST_Distance(a.geometry::geography,q.geog) AS distance_metres
            FROM network_assets a CROSS JOIN query_point q
            WHERE a.geometry IS NOT NULL
              AND (@type IS NULL OR a.asset_type=@type)
              AND ST_DWithin(a.geometry::geography,q.geog,@distance)
            ORDER BY ST_Distance(a.geometry::geography,q.geog),a.name
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("point", pointGeoJson);
        command.Parameters.AddWithValue("type", (object?)assetType ?? DBNull.Value);
        command.Parameters.AddWithValue("distance", maximumDistanceMetres);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            matches.Add(new NetworkAssetSpatialMatch(ReadAsset(reader), reader.GetDouble(12)));
        return matches;
    }

    private async Task EnsureReady(CancellationToken token) { if (!_initialized) await InitializeAsync(token); }

    private const string SelectAssetSql = """
        SELECT id,asset_type,name,parent_id,external_reference,status,
          CASE WHEN geometry IS NULL THEN NULL ELSE ST_AsGeoJSON(geometry)::text END,
          from_support_id,to_support_id,properties::text,created_at_utc,updated_at_utc
        FROM network_assets
        """;

    private async Task<NetworkAsset?> GetAssetInTransactionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        await using var command=connection.CreateCommand(); command.Transaction=transaction;
        command.CommandText=SelectAssetSql+" WHERE id=@id;"; command.Parameters.AddWithValue("id",id);
        await using var reader=await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)?ReadAsset(reader):null;
    }

    private async Task ValidateRelationshipsAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,Normalized n,Guid? updating,CancellationToken token)
    {
        if(n.Type=="Network") { if(n.Parent.HasValue) throw new ArgumentException("A Network cannot have a parent."); }
        else
        {
            if(!n.Parent.HasValue) throw new ArgumentException($"{n.Type} requires a parent asset.");
            await using var parent=connection.CreateCommand(); parent.Transaction=transaction;
            parent.CommandText = updating.HasValue
                ? "SELECT asset_type FROM network_assets WHERE id=@id AND id<>@updating;"
                : "SELECT asset_type FROM network_assets WHERE id=@id;";
            parent.Parameters.AddWithValue("id", n.Parent.Value);
            if (updating.HasValue) parent.Parameters.AddWithValue("updating", updating.Value);
            var type=(string?)await parent.ExecuteScalarAsync(token);
            var valid=n.Type switch { "Route"=>type=="Network","Circuit"=>type=="Route","Span" or "Support"=>type=="Circuit",_=>false };
            if(!valid) throw new ArgumentException($"{n.Type} must be parented by the correct level of the Network > Route > Circuit hierarchy.");
        }
        if(n.From.HasValue)
        {
            await using var endpoints=connection.CreateCommand(); endpoints.Transaction=transaction;
            endpoints.CommandText="SELECT COUNT(*) FROM network_assets WHERE id=ANY(@ids) AND asset_type='Support' AND parent_id=@circuit;";
            endpoints.Parameters.AddWithValue("ids",new[]{n.From.Value,n.To!.Value}); endpoints.Parameters.AddWithValue("circuit",n.Parent!.Value);
            if((long)(await endpoints.ExecuteScalarAsync(token)??0L)!=2) throw new ArgumentException("Span endpoints must be two distinct Support assets belonging to the same circuit.");
        }
    }

    private static Normalized Normalize(NetworkAssetUpsertRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var type=Required(r.AssetType,20,"Asset type");
        if(type is not ("Network" or "Route" or "Circuit" or "Span" or "Support")) throw new ArgumentException("Unsupported network asset type.");
        var name=Required(r.Name,160,"Asset name");
        var status=string.IsNullOrWhiteSpace(r.Status)?"In service":Required(r.Status,40,"Status");
        var reference=string.IsNullOrWhiteSpace(r.ExternalReference)?null:Required(r.ExternalReference,120,"External reference");
        var properties=r.Properties??new Dictionary<string,string>();
        if(properties.Count>60||properties.Any(p=>string.IsNullOrWhiteSpace(p.Key)||p.Key.Length>80||p.Value is null||p.Value.Length>1000||p.Key.Any(char.IsControl)))
            throw new ArgumentException("Asset properties exceed the supported limits.");
        if(r.GeometryGeoJson is {Length:>2_000_000}) throw new ArgumentException("Asset geometry cannot exceed 2 MB.");
        string? geometry=null;
        if(!string.IsNullOrWhiteSpace(r.GeometryGeoJson))
        {
            using var doc=JsonDocument.Parse(r.GeometryGeoJson);
            if(doc.RootElement.ValueKind!=JsonValueKind.Object||!doc.RootElement.TryGetProperty("type",out var t)||
               !new[]{"Point","MultiPoint","LineString","MultiLineString","Polygon","MultiPolygon"}.Contains(t.GetString(),StringComparer.Ordinal)||
               !doc.RootElement.TryGetProperty("coordinates",out var coords)||coords.ValueKind!=JsonValueKind.Array)
                throw new ArgumentException("Geometry must be a supported GeoJSON geometry object.");
            geometry=doc.RootElement.GetRawText();
        }
        if(type!="Span"&&(r.FromSupportId.HasValue||r.ToSupportId.HasValue)) throw new ArgumentException("Only Span assets can reference support endpoints.");
        if(type=="Span"&&r.FromSupportId.HasValue!=r.ToSupportId.HasValue) throw new ArgumentException("A span must specify both support endpoints or neither.");
        if(r.FromSupportId==r.ToSupportId&&r.FromSupportId.HasValue) throw new ArgumentException("A span must connect two distinct supports.");
        return new(type,name,r.ParentId,reference,status,geometry,r.FromSupportId,r.ToSupportId,properties);
    }

    private static async Task InsertAssetAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,NetworkAsset asset,CancellationToken token)
    {
        await using var command=connection.CreateCommand(); command.Transaction=transaction;
        AddAssetParameters(command,asset);
        command.CommandText="""
            INSERT INTO network_assets(id,asset_type,name,parent_id,external_reference,status,geometry,
              from_support_id,to_support_id,properties,created_at_utc,updated_at_utc)
            VALUES(@id,@type,@name,@parent,@reference,@status,
              CASE WHEN @geometry IS NULL THEN NULL ELSE ST_SetSRID(ST_GeomFromGeoJSON(@geometry),4326) END,
              @from,@to,CAST(@properties AS jsonb),@created,@updated)
            ON CONFLICT(id) DO NOTHING;
            """;
        await command.ExecuteNonQueryAsync(token);
    }

    private static void AddAssetParameters(NpgsqlCommand command,NetworkAsset a)
    {
        command.Parameters.AddWithValue("id",a.Id);
        command.Parameters.AddWithValue("type",a.AssetType);
        command.Parameters.AddWithValue("name",a.Name);
        command.Parameters.AddWithValue("parent",(object?)a.ParentId??DBNull.Value);
        command.Parameters.AddWithValue("reference",(object?)a.ExternalReference??DBNull.Value);
        command.Parameters.AddWithValue("status",a.Status);
        command.Parameters.Add("geometry", NpgsqlDbType.Text).Value = (object?)a.GeometryGeoJson ?? DBNull.Value;
        command.Parameters.AddWithValue("from",(object?)a.FromSupportId??DBNull.Value);
        command.Parameters.AddWithValue("to",(object?)a.ToSupportId??DBNull.Value);
        command.Parameters.AddWithValue("properties",JsonSerializer.Serialize(a.Properties));
        command.Parameters.AddWithValue("created",a.CreatedAtUtc);
        command.Parameters.AddWithValue("updated",a.UpdatedAtUtc);
    }

    private static NetworkAsset ReadAsset(NpgsqlDataReader r)
        => new(r.GetGuid(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetGuid(3),
            r.IsDBNull(4)?null:r.GetString(4),r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),
            r.IsDBNull(7)?null:r.GetGuid(7),r.IsDBNull(8)?null:r.GetGuid(8),
            JsonSerializer.Deserialize<Dictionary<string,string>>(r.GetString(9))??new(),
            r.GetFieldValue<DateTimeOffset>(10),r.GetFieldValue<DateTimeOffset>(11));

    private static string Required(string? value,int max,string field)
    {
        value=value?.Trim();
        if(string.IsNullOrWhiteSpace(value)||value.Length>max||value.Any(char.IsControl))
            throw new ArgumentException($"{field} must contain 1-{max} printable characters.");
        return value;
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
    private sealed record LegacyState(IReadOnlyList<NetworkAsset>? Assets,IReadOnlyList<NetworkDatasetAssociation>? Links);
    private sealed record Normalized(string Type,string Name,Guid? Parent,string? Reference,string Status,string? Geometry,Guid? From,Guid? To,Dictionary<string,string> Properties);
}
