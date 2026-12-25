import json
import laspy
import numpy as np
import pandas as pd
import pytest
from pyproj import CRS, Transformer
from gridsight_pipeline.network_model import analyse_network_clearance
from gridsight_pipeline.conductor_scenarios import generate_conductor_scenarios

def _inputs(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    corridor.write_text('{"type":"FeatureCollection","name":"corridor","crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},"features":[{"type":"Feature","properties":{"corridor_id":"LINE-A"},"geometry":{"type":"LineString","coordinates":[[-1.08,53.96],[-1.07,53.96]]}}]}', encoding="utf-8")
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
    las_path = tmp_path / "ground.las"
    cloud.write(las_path)
    vegetation = tmp_path / "vegetation.geojson"
    vegetation.write_text('{"type":"FeatureCollection","name":"vegetation","crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},"features":[{"type":"Feature","properties":{"point_cloud_point_id":10,"classification":5,"z_coordinate":125.0},"geometry":{"type":"Point","coordinates":[-1.075,53.96005]}}]}', encoding="utf-8")
    return corridor, vegetation, las_path

def test_scenarios_generate_comparison_work_plan_and_viewer_models(tmp_path):
    corridor, vegetation, point_cloud = _inputs(tmp_path)
    network = analyse_network_clearance(corridor, vegetation, point_cloud, tmp_path / "out", pole_spacing_metres=250.0)
    result = generate_conductor_scenarios(network["model_path"], tmp_path / "out")
    assert result["scenario_count"] == 4
    assert result["scenario_observation_count"] == 4
    manifest = json.loads(result["manifest_path"].read_text(encoding="utf-8"))
    assert [s["scenario_id"] for s in manifest["scenarios"]] == ["reference", "high_temperature", "high_wind", "combined_stress"]
    for scenario in manifest["scenarios"]:
        model = json.loads((tmp_path / "out" / scenario["model_path"]).read_text(encoding="utf-8"))
        assert model["scenario"]["scenario_id"] == scenario["scenario_id"]
        assert len(model["conductors"]) == len(json.loads(network["model_path"].read_text(encoding="utf-8"))["conductors"])
        assert model["vegetation_observations"][0]["nearest_conductor_distance_3d_metres"] >= 0
    observations = pd.read_csv(result["observations_csv_path"])
    assert set(observations.scenario_id) == {"reference", "high_temperature", "high_wind", "combined_stress"}
    assert set(observations.distance_band).issubset({"review", "monitor", "outside"})
    distance_comparison = observations.pivot(
        index="vegetation_point_id", columns="scenario_id",
        values="nearest_conductor_distance_3d_metres",
    )
    assert distance_comparison.loc[10, "high_temperature"] < distance_comparison.loc[10, "reference"]
    assert distance_comparison.loc[10, "high_wind"] != distance_comparison.loc[10, "reference"]
    for scenario in manifest["scenarios"]:
        assert (tmp_path / "out" / scenario["flat_model_file"]).is_file()
    assert len(pd.read_csv(result["comparison_csv_path"])) == 4
    assert len(pd.read_csv(result["work_plan_csv_path"])) >= 4

def test_scenarios_reject_invalid_distance_bands(tmp_path):
    with pytest.raises(ValueError, match="monitor_distance_metres"):
        generate_conductor_scenarios("missing.json", tmp_path, review_distance_metres=10, monitor_distance_metres=5)
