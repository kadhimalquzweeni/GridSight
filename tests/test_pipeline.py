import json
import geopandas as gpd
import pytest
from shapely.geometry import LineString, Point, mapping
from gridsight_pipeline.pipeline import analyse_corridor


def write_geojson(path, features):
    path.write_text(json.dumps({
        "type": "FeatureCollection",
        "name": path.stem,
        "crs": {"type": "name", "properties": {"name": "urn:ogc:def:crs:OGC:1.3:CRS84"}},
        "features": [
            {"type": "Feature", "properties": props, "geometry": mapping(geom)}
            for geom, props in features
        ],
    }), encoding="utf-8")


def test_pipeline_exports_only_nearby_observations(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    vegetation = tmp_path / "vegetation.geojson"
    write_geojson(corridor, [(LineString([(-1.08, 53.96), (-1.07, 53.96)]), {"route": "A"})])
    write_geojson(vegetation, [
        (Point(-1.075, 53.96005), {"observation_id": "near"}),
        (Point(-1.075, 54.05), {"observation_id": "far"}),
    ])
    geojson, csv, count = analyse_corridor(corridor, vegetation, tmp_path / "out", 25)
    assert count == 1
    assert geojson.exists() and csv.exists()
    assert gpd.read_file(geojson)["observation_id"].tolist() == ["near"]


def test_pipeline_rejects_non_positive_buffer(tmp_path):
    with pytest.raises(ValueError, match="greater than zero"):
        analyse_corridor("unused.geojson", "unused.geojson", tmp_path, 0)
