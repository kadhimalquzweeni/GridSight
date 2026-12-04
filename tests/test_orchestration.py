import json

import pytest

prefect = pytest.importorskip("prefect")

from gridsight_pipeline.orchestration import run_corridor_analysis


def _write_geojson(path, feature_collection):
    path.write_text(json.dumps(feature_collection), encoding="utf-8")


def test_orchestrated_vector_workflow_runs_analysis_and_reporting(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    vegetation = tmp_path / "vegetation.geojson"
    output = tmp_path / "output"

    _write_geojson(
        corridor,
        {
            "type": "FeatureCollection",
            "name": "corridor",
            "crs": {
                "type": "name",
                "properties": {"name": "urn:ogc:def:crs:OGC:1.3:CRS84"},
            },
            "features": [
                {
                    "type": "Feature",
                    "properties": {"corridor_id": "TEST-1"},
                    "geometry": {
                        "type": "LineString",
                        "coordinates": [[-1.08, 53.96], [-1.07, 53.96]],
                    },
                }
            ],
        },
    )
    _write_geojson(
        vegetation,
        {
            "type": "FeatureCollection",
            "name": "vegetation",
            "crs": {
                "type": "name",
                "properties": {"name": "urn:ogc:def:crs:OGC:1.3:CRS84"},
            },
            "features": [
                {
                    "type": "Feature",
                    "properties": {"observation_id": "TREE-1"},
                    "geometry": {"type": "Point", "coordinates": [-1.075, 53.96005]},
                }
            ],
        },
    )

    # Calling the flow function directly keeps this test local and avoids
    # requiring a running Prefect server or worker.
    result = run_corridor_analysis.fn(
        corridor_path=str(corridor),
        vegetation_path=str(vegetation),
        output_dir=str(output),
    )

    assert result["workflow"] == "vector"
    assert result["match_count"] == 1
    assert (output / "nearby_vegetation.geojson").is_file()
    assert (output / "summary.csv").is_file()
    assert (output / "corridor_summary.csv").is_file()
    assert (output / "corridor_map.png").is_file()
    assert (output / "report.html").is_file()


def test_orchestration_requires_exactly_one_analysis_input(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    corridor.write_text("{}", encoding="utf-8")

    with pytest.raises(ValueError, match="exactly one"):
        run_corridor_analysis.fn(corridor_path=str(corridor))
