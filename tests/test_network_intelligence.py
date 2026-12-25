import json

import geopandas as gpd
import pandas as pd
import pytest
from shapely.geometry import LineString, Point

from gridsight_pipeline.network_intelligence import assess_network_vegetation_intelligence


def _inputs(tmp_path):
    work_csv = tmp_path / "vegetation_work_plan.csv"
    pd.DataFrame([
        {"span_id": "S-1", "corridor_id": "LINE-A", "priority": "Priority review",
         "nearest_conductor_segment_distance_3d_metres": 3.0},
        {"span_id": "S-2", "corridor_id": "LINE-A", "priority": "Monitor",
         "nearest_conductor_segment_distance_3d_metres": 30.0},
        {"span_id": "S-3", "corridor_id": "LINE-A", "priority": "No observations",
         "nearest_conductor_segment_distance_3d_metres": None},
    ]).to_csv(work_csv, index=False)
    work_geo = tmp_path / "vegetation_work_plan.geojson"
    gpd.GeoDataFrame(
        {"span_id": ["S-1", "S-2", "S-3"], "corridor_id": ["LINE-A"] * 3},
        geometry=[
            LineString([(-1.08, 53.96), (-1.079, 53.96)]),
            LineString([(-1.079, 53.96), (-1.078, 53.96)]),
            LineString([(-1.078, 53.96), (-1.077, 53.96)]),
        ],
        crs="EPSG:4326",
    ).to_file(work_geo, driver="GeoJSON")
    changes_geo = tmp_path / "vegetation_changes.geojson"
    gpd.GeoDataFrame(
        {"annualised_growth_source_units_per_year": [2.0, 1.0]},
        geometry=[Point(-1.0795, 53.96002), Point(-1.0785, 53.96002)],
        crs="EPSG:4326",
    ).to_file(changes_geo, driver="GeoJSON")
    quality = tmp_path / "survey_quality_summary.json"
    quality.write_text(json.dumps({
        "data_quality_score": 80.0,
        "warnings": ["Vertical reference not independently verified"],
    }), encoding="utf-8")
    return work_csv, work_geo, changes_geo, quality


def test_network_intelligence_fuses_clearance_growth_and_quality(tmp_path):
    work_csv, work_geo, changes_geo, quality = _inputs(tmp_path)
    result = assess_network_vegetation_intelligence(
        work_csv, work_geo, tmp_path / "out",
        change_geojson=changes_geo, quality_summary_json=quality,
    )

    frame = pd.read_csv(result["csv_path"]).set_index("span_id")
    assert result["span_count"] == 3
    assert result["scored_span_count"] == 3
    assert frame.loc["S-1", "positive_growth_cells"] >= 1
    assert frame.loc["S-1", "clearance_component_0_to_50"] == 50
    assert frame.loc["S-1", "survey_quality_component_0_to_20"] == 16
    assert frame.loc["S-3", "screening_score"] < 0 or pd.isna(frame.loc["S-3", "screening_score"]) is False
    summary = json.loads(result["summary_json_path"].read_text(encoding="utf-8"))
    assert summary["quality_score"] == 80
    assert "not an engineering risk score" in summary["limitations"][0]
    assert result["geojson_path"].is_file()


def test_missing_evidence_is_reported_and_not_scored_as_low_risk(tmp_path):
    work_csv, work_geo, _, _ = _inputs(tmp_path)
    result = assess_network_vegetation_intelligence(
        work_csv, work_geo, tmp_path / "out",
    )
    frame = pd.read_csv(result["csv_path"]).set_index("span_id")
    assert "growth" in frame.loc["S-1", "missing_evidence"]
    assert "survey_quality" in frame.loc["S-1", "missing_evidence"]
    assert frame.loc["S-3", "review_band"] == "Insufficient evidence"


@pytest.mark.parametrize("radius", [0, -1, float("nan"), float("inf")])
def test_growth_search_radius_must_be_finite_and_positive(tmp_path, radius):
    work_csv, work_geo, _, _ = _inputs(tmp_path)
    with pytest.raises(ValueError, match="growth_search_radius_metres"):
        assess_network_vegetation_intelligence(
            work_csv, work_geo, tmp_path / "out",
            growth_search_radius_metres=radius,
        )
