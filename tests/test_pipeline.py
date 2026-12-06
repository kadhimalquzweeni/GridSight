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
    corridor_summary = tmp_path / "out" / "corridor_summary.csv"
    assert corridor_summary.is_file()
    import pandas as pd
    corridor_rows = pd.read_csv(corridor_summary)
    assert corridor_rows.loc[0, "observations_within_buffer"] == 1
    assert corridor_rows.loc[0, "observations_5_to_10m"] == 1


def test_pipeline_rejects_non_positive_buffer(tmp_path):
    with pytest.raises(ValueError, match="greater than zero"):
        analyse_corridor("unused.geojson", "unused.geojson", tmp_path, 0)


def test_spatial_analysis_adds_distance_and_band(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    vegetation = tmp_path / "vegetation.geojson"
    write_geojson(corridor, [(LineString([(-1.08, 53.96), (-1.07, 53.96)]), {"corridor_id": "A"})])
    write_geojson(vegetation, [(Point(-1.075, 53.96005), {"observation_id": "near"})])
    geojson, _, count = analyse_corridor(corridor, vegetation, tmp_path / "out", 25)
    result = gpd.read_file(geojson)
    assert count == 1
    assert result.loc[0, "distance_to_corridor_metres"] == pytest.approx(5.5, abs=1.0)
    assert result.loc[0, "distance_band"] == "5-10 m"


def test_proximity_helper_rejects_mismatched_crs():
    import geopandas as gpd
    from gridsight_pipeline.spatial_analysis import add_corridor_proximity_metrics
    observations = gpd.GeoDataFrame({"corridor_id": [0]}, geometry=[Point(0, 0)], crs="EPSG:4326")
    corridors = gpd.GeoDataFrame(geometry=[LineString([(0, 0), (1, 1)])], crs="EPSG:3857")
    with pytest.raises(ValueError, match="same defined CRS"):
        add_corridor_proximity_metrics(observations, corridors, "corridor_id")


def test_visual_report_contains_embedded_map_and_tables(tmp_path):
    from gridsight_pipeline.reporting import generate_visual_report
    corridor = tmp_path / "corridor.geojson"
    vegetation = tmp_path / "vegetation.geojson"
    output = tmp_path / "out"
    write_geojson(corridor, [(LineString([(-1.08, 53.96), (-1.07, 53.96)]), {"corridor_id": "A"})])
    write_geojson(vegetation, [(Point(-1.075, 53.96005), {"observation_id": "near"})])
    geojson, summary, _ = analyse_corridor(corridor, vegetation, output, 25)
    stale_csv = output / "old-run.csv"
    stale_csv.write_text("old,data\\n1,2\\n", encoding="utf-8")
    map_path, report_path = generate_visual_report(corridor, geojson, output, [summary])
    assert map_path.is_file() and map_path.stat().st_size > 0
    assert report_path.is_file()
    report = report_path.read_text(encoding="utf-8")
    assert "data:image/png;base64," in report
    assert "summary.csv" in report
    assert "old-run.csv" not in report
    assert summary.is_file()
    corridor_preview = output / "corridor_preview.geojson"
    assert corridor_preview.is_file()
    assert gpd.read_file(corridor_preview).crs.to_epsg() == 4326
