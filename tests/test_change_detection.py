import json
import laspy
import numpy as np
import pytest
from pyproj import CRS, Transformer
from gridsight_pipeline.change_detection import analyse_vegetation_change
from scripts.create_repeat_survey import create_repeat_survey


def _write_corridor(path):
    path.write_text(json.dumps({"type":"FeatureCollection","features":[{"type":"Feature","properties":{"corridor_id":"TEST-1"},"geometry":{"type":"LineString","coordinates":[[-1.0,52.0],[-0.999,52.0]]}}]}), encoding="utf-8")


def _write_cloud(path, height=8.0, vegetation_count=100, seed=1):
    rng = np.random.default_rng(seed)
    crs = CRS.from_epsg(32630)
    transformer = Transformer.from_crs("EPSG:4326", crs, always_xy=True)
    x0, y0 = transformer.transform(-1.0, 52.0)
    gx, gy = x0 + rng.uniform(0, 70, 3000), y0 + rng.uniform(-20, 20, 3000)
    gz = 110 + rng.normal(0, 0.04, len(gx))
    vx, vy = x0 + rng.uniform(5, 65, vegetation_count), y0 + rng.uniform(-8, 8, vegetation_count)
    vz = 110 + height + rng.normal(0, 0.05, vegetation_count)
    x, y, z = np.r_[gx,vx], np.r_[gy,vy], np.r_[gz,vz]
    classes = np.r_[np.full(len(gx),2,dtype=np.uint8),np.full(len(vx),5,dtype=np.uint8)]
    header=laspy.LasHeader(point_format=3,version="1.2")
    header.add_crs(crs)
    header.scales=np.array([0.001,0.001,0.001])
    header.offsets=np.array([x.min(),y.min(),z.min()])
    cloud=laspy.LasData(header); cloud.x=x; cloud.y=y; cloud.z=z; cloud.classification=classes
    cloud.write(path)


def test_repeat_survey_detects_height_growth_and_writes_outputs(tmp_path):
    corridor=tmp_path/"corridor.geojson"; baseline=tmp_path/"baseline.las"; current=tmp_path/"current.las"
    _write_corridor(corridor); _write_cloud(baseline,7.0,seed=4); _write_cloud(current,9.0,seed=4)
    result=analyse_vegetation_change(corridor,baseline,current,tmp_path/"output","2025-01-01","2026-01-01",
        cell_size_metres=8,height_threshold_source_units=0.5)
    assert result["change_cells"] > 0
    assert result["csv_path"].is_file() and result["geojson_path"].is_file()
    summary=json.loads(result["summary_path"].read_text(encoding="utf-8"))
    assert summary["change_counts"]["growth"] > 0
    assert json.loads(result["model_path"].read_text(encoding="utf-8"))["model_type"]=="gridsight_vegetation_change"


def test_change_detection_rejects_non_increasing_dates(tmp_path):
    with pytest.raises(ValueError,match="later than"):
        analyse_vegetation_change("unused.geojson","unused.las","unused.las",tmp_path,"2026-01-01","2026-01-01")


def test_repeat_survey_generator_creates_controlled_changes(tmp_path):
    baseline=tmp_path/"baseline.las"; repeat=tmp_path/"repeat.las"
    _write_cloud(baseline,8.0,vegetation_count=100,seed=8)
    _,metrics=create_repeat_survey(baseline,repeat,seed=10)
    assert repeat.is_file() and metrics["removed_returns"]>0
    assert metrics["growth_adjusted_returns"]>0 and metrics["new_synthetic_returns"]>0
