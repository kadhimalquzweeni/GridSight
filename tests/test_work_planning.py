import json

import geopandas as gpd
import laspy
import numpy as np
import pandas as pd
import pytest
from pyproj import CRS, Transformer

from gridsight_pipeline.network_model import analyse_network_clearance
from gridsight_pipeline.work_planning import _point_segment_distance, assess_span_work_plan


def _write_test_inputs(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    corridor.write_text(
        '{"type":"FeatureCollection","name":"corridor",'
        '"crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},'
        '"features":[{"type":"Feature","properties":{"corridor_id":"LINE-A"},'
        '"geometry":{"type":"LineString","coordinates":[[-1.08,53.96],[-1.07,53.96]]}}]}',
        encoding="utf-8",
    )
    transformer = Transformer.from_crs("EPSG:4326", "EPSG:32630", always_xy=True)
    x, y = transformer.transform([-1.075] * 3, [53.96005, 53.96006, 53.96007])
    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs(CRS.from_epsg(32630))
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([min(x), min(y), 0.0])
    cloud = laspy.LasData(header)
    cloud.x, cloud.y, cloud.z = x, y, [112.0, 112.0, 112.0]
    cloud.classification = np.array([2, 2, 2], dtype=np.uint8)
    cloud.return_number = np.ones(3, dtype=np.uint8)
    cloud.number_of_returns = np.ones(3, dtype=np.uint8)
    point_cloud = tmp_path / "ground.las"
    cloud.write(point_cloud)

    vegetation = tmp_path / "vegetation.geojson"
    vegetation.write_text(
        '{"type":"FeatureCollection","name":"vegetation",'
        '"crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},'
        '"features":[{"type":"Feature","properties":{"point_cloud_point_id":10,'
        '"classification":5,"z_coordinate":125.0},'
        '"geometry":{"type":"Point","coordinates":[-1.075,53.96005]}}]}',
        encoding="utf-8",
    )
    return corridor, vegetation, point_cloud


def test_point_to_segment_projection_finds_interior_closest_point():
    distance, fraction, closest = _point_segment_distance(
        np.asarray([5.0, 3.0, 4.0]),
        np.asarray([0.0, 0.0, 4.0]),
        np.asarray([10.0, 0.0, 4.0]),
    )

    assert distance == pytest.approx(3.0)
    assert fraction == pytest.approx(0.5)
    assert closest.tolist() == pytest.approx([5.0, 0.0, 4.0])


def test_span_work_plan_assigns_observations_and_writes_outputs(tmp_path):
    corridor, vegetation, point_cloud = _write_test_inputs(tmp_path)
    network = analyse_network_clearance(
        corridor, vegetation, point_cloud, tmp_path / "output",
        pole_spacing_metres=250.0,
    )

    result = assess_span_work_plan(
        network["model_path"], network["assets_path"], tmp_path / "output",
        priority_review_distance_metres=5.0,
        planned_review_distance_metres=10.0,
    )

    assert result["span_count"] == network["conductor_span_count"]
    assert result["observation_count"] == 1
    for key in (
        "observations_csv_path", "work_plan_csv_path", "work_plan_geojson_path",
        "summary_csv_path", "summary_json_path",
    ):
        assert result[key].is_file()

    observations = pd.read_csv(result["observations_csv_path"])
    assert observations.loc[0, "span_id"].startswith("LINE-A-R01-S")
    assert observations.loc[0, "conductor_asset_id"].startswith(observations.loc[0, "span_id"])
    assert observations.loc[0, "distance_to_conductor_segment_3d_metres"] >= 0
    assert observations.loc[0, "distance_method"].startswith("3D point-to-segment")

    work_plan = pd.read_csv(result["work_plan_csv_path"])
    assert len(work_plan) == network["conductor_span_count"]
    assert work_plan["work_order"].tolist() == list(range(1, len(work_plan) + 1))
    assert set(work_plan["priority"]).issubset(
        {"Priority review", "Planned review", "Monitor", "No observations"}
    )

    geojson = gpd.read_file(result["work_plan_geojson_path"])
    assert len(geojson) == network["conductor_span_count"]
    assert "work_item_id" in geojson.columns

    model = json.loads(network["model_path"].read_text(encoding="utf-8"))
    assert model["work_plan"]["items"]
    assert model["vegetation_observations"][0]["span_id"] == observations.loc[0, "span_id"]


@pytest.mark.parametrize(
    "high,planned",
    [(0.0, 10.0), (5.0, 5.0), (10.0, 5.0), (float("nan"), 10.0)],
)
def test_span_work_plan_rejects_invalid_priority_bands(tmp_path, high, planned):
    with pytest.raises(ValueError):
        assess_span_work_plan(
            "missing.json", "missing.geojson", tmp_path,
            priority_review_distance_metres=high,
            planned_review_distance_metres=planned,
        )
