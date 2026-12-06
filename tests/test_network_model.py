import json

import laspy
import numpy as np
import pandas as pd
import pytest
from pyproj import CRS, Transformer

from gridsight_pipeline.network_model import analyse_network_clearance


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
    x, y = transformer.transform([-1.075, -1.075, -1.075], [53.96005, 53.96006, 53.96007])
    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs(CRS.from_epsg(32630))
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([min(x), min(y), 0.0])
    cloud = laspy.LasData(header)
    cloud.x = x
    cloud.y = y
    cloud.z = [112.0, 112.0, 112.0]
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


def test_network_model_generates_supports_conductors_and_clearance_outputs(tmp_path):
    corridor, vegetation, point_cloud = _write_test_inputs(tmp_path)
    result = analyse_network_clearance(
        corridor, vegetation, point_cloud, tmp_path / "output",
        pole_spacing_metres=250.0,
    )

    assert result["support_structure_count"] >= 2
    assert result["conductor_span_count"] >= 1
    assert result["vegetation_points_assessed"] == 1
    for key in ("assets_path", "clearance_path", "summary_path", "model_path"):
        assert result[key].is_file()

    model = json.loads(result["model_path"].read_text(encoding="utf-8"))
    assert model["model_type"] == "synthetic_overhead_network"
    assert len(model["structures"]) >= 2
    assert len(model["conductors"]) == result["conductor_span_count"] * 3
    assert all(len(coordinate) == 3 for conductor in model["conductors"] for coordinate in conductor["coordinates"])
    assert len(model["vegetation_observations"]) == 1
    observation = model["vegetation_observations"][0]
    assert observation["vegetation_point_id"] == "10"
    assert len(observation["coordinates"][0]) == 3
    assert observation["nearest_conductor_distance_3d_metres"] >= 0

    summary = pd.read_csv(result["summary_path"])
    assert summary.loc[0, "corridor_id"] == "LINE-A"
    assert summary.loc[0, "vegetation_points_assessed"] == 1
    assert summary.loc[0, "nearest_conductor_distance_3d_metres"] >= 0


def test_network_model_rejects_invalid_spacing(tmp_path):
    with pytest.raises(ValueError, match="pole_spacing_metres"):
        analyse_network_clearance(
            "unused.geojson", "unused.geojson", "unused.las", tmp_path,
            pole_spacing_metres=0,
        )
