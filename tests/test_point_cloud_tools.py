import json

import laspy
import numpy as np
import pytest
from pyproj import CRS


def create_sample_las(path):
    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs(CRS.from_epsg(32630))
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([500000.0, 5970000.0, 0.0])
    cloud = laspy.LasData(header)
    cloud.x = [500000.0, 500001.0, 500002.0, 500003.0, 500004.0]
    cloud.y = [5970000.0, 5970001.0, 5970002.0, 5970003.0, 5970004.0]
    cloud.z = [20.0, 21.0, 22.0, 23.0, 24.0]
    cloud.classification = np.array([2, 3, 4, 5, 1], dtype=np.uint8)
    cloud.return_number = np.ones(5, dtype=np.uint8)
    cloud.number_of_returns = np.ones(5, dtype=np.uint8)
    cloud.write(path)


def test_open3d_preview_rejects_invalid_sample_limit_before_importing_open3d(tmp_path):
    from gridsight_pipeline.point_cloud_tools import create_open3d_preview

    source = tmp_path / "sample.las"
    source.write_bytes(b"placeholder")
    with pytest.raises(ValueError, match="max_points"):
        create_open3d_preview(source, tmp_path / "preview.ply", max_points=0)


def test_open3d_preview_exports_a_bounded_classification_coloured_ply(tmp_path):
    pytest.importorskip("open3d")
    from gridsight_pipeline.point_cloud_tools import create_open3d_preview

    source = tmp_path / "sample.las"
    output = tmp_path / "preview.ply"
    create_sample_las(source)

    preview_path, metrics = create_open3d_preview(
        source, output, max_points=2, chunk_size=2
    )

    assert preview_path == output
    assert output.is_file()
    assert metrics["source_points"] == 5
    assert metrics["sampled_points"] == 2
    assert metrics["preview_points"] == 2


def test_pdal_summary_exports_pipeline_statistics(tmp_path):
    pytest.importorskip("pdal")
    from gridsight_pipeline.point_cloud_tools import generate_pdal_summary

    source = tmp_path / "sample.las"
    output = tmp_path / "pdal_summary.json"
    create_sample_las(source)

    summary_path, result = generate_pdal_summary(source, output)

    assert summary_path == output
    assert output.is_file()
    saved = json.loads(output.read_text(encoding="utf-8"))
    assert result["points_processed"] == 5
    assert saved["points_processed"] == 5
    assert saved["dimensions"] == ["X", "Y", "Z", "Classification"]



def test_desktop_preview_exports_native_binary_ply_without_open3d(tmp_path):
    from gridsight_pipeline.point_cloud_tools import create_desktop_preview

    source = tmp_path / "sample.las"
    output = tmp_path / "desktop_preview.ply"
    create_sample_las(source)

    preview_path, metrics = create_desktop_preview(
        source, output, max_points=3, chunk_size=2
    )

    raw = output.read_bytes()
    header, payload = raw.split(b"end_header\\n", maxsplit=1)
    assert preview_path == output
    assert b"format binary_little_endian 1.0" in header
    assert b"property double x" in header
    assert b"property uchar classification" in header
    assert metrics == {"source_points": 5, "preview_points": 3, "sampling_stride": 2}
    assert len(payload) == 3 * 28
    vertices = np.frombuffer(payload, dtype=[
        ("x", "<f8"), ("y", "<f8"), ("z", "<f8"),
        ("red", "u1"), ("green", "u1"), ("blue", "u1"),
        ("classification", "u1"),
    ])
    assert vertices["classification"].tolist() == [2, 4, 1]
    assert vertices["red"].tolist() == [125, 235, 140]
