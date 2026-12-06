import laspy
import numpy as np
import pandas as pd
import pytest
from pyproj import CRS, Transformer
from gridsight_pipeline.point_cloud import analyse_point_cloud


def create_sample_las(path):
    transformer = Transformer.from_crs("EPSG:4326", "EPSG:32630", always_xy=True)
    x, y = transformer.transform([-1.075, -1.075, -1.075], [53.96005, 54.05, 53.96006])
    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs(CRS.from_epsg(32630))
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([min(x), min(y), 0.0])
    cloud = laspy.LasData(header)
    cloud.x = x
    cloud.y = y
    cloud.z = [24.0, 28.0, 18.0]
    cloud.classification = np.array([3, 5, 2], dtype=np.uint8)
    cloud.return_number = np.ones(3, dtype=np.uint8)
    cloud.number_of_returns = np.ones(3, dtype=np.uint8)
    cloud.write(path)


def test_point_cloud_pipeline_finds_nearby_vegetation_and_reports_corridor_metrics(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    corridor.write_text(
        '{"type":"FeatureCollection","name":"corridor",'
        '"crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},'
        '"features":[{"type":"Feature","properties":{"corridor_id":"LINE-A"},'
        '"geometry":{"type":"LineString","coordinates":[[-1.08,53.96],[-1.07,53.96]]}}]}',
        encoding="utf-8",
    )
    point_cloud = tmp_path / "sample.las"
    create_sample_las(point_cloud)
    output = tmp_path / "output"
    geojson, summary, count = analyse_point_cloud(
        corridor, point_cloud, output, buffer_meters=25, chunk_size=1
    )

    assert count == 1
    assert geojson.exists()
    assert summary.exists()
    corridor_summary_path = output / "corridor_lidar_summary.csv"
    assert corridor_summary_path.exists()

    corridor_summary = pd.read_csv(corridor_summary_path)
    assert len(corridor_summary) == 1
    assert corridor_summary.loc[0, "corridor_id"] == "LINE-A"
    assert corridor_summary.loc[0, "vegetation_points_within_buffer"] == 1
    assert corridor_summary.loc[0, "class_3_points"] == 1
    assert corridor_summary.loc[0, "z_min"] == pytest.approx(24.0)
    assert corridor_summary.loc[0, "z_max"] == pytest.approx(24.0)
    assert corridor_summary.loc[0, "points_with_ground_reference"] == 1
    assert corridor_summary.loc[0, "height_above_ground_mean_source_units"] == pytest.approx(6.0)
    assert corridor_summary.loc[0, "points_0_to_5m"] + corridor_summary.loc[0, "points_5_to_10m"] + corridor_summary.loc[0, "points_10_to_25m"] + corridor_summary.loc[0, "points_25_plus_m"] == 1


def test_corridor_summary_includes_corridors_without_matches(tmp_path):
    corridor = tmp_path / "corridors.geojson"
    corridor.write_text(
        '{"type":"FeatureCollection","name":"corridors",'
        '"crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},'
        '"features":['
        '{"type":"Feature","properties":{"corridor_id":"NEAR"},'
        '"geometry":{"type":"LineString","coordinates":[[-1.08,53.96],[-1.07,53.96]]}},'
        '{"type":"Feature","properties":{"corridor_id":"FAR"},'
        '"geometry":{"type":"LineString","coordinates":[[-1.08,54.2],[-1.07,54.2]]}}]}',
        encoding="utf-8",
    )
    point_cloud = tmp_path / "sample.las"
    create_sample_las(point_cloud)
    output = tmp_path / "output"

    _, _, count = analyse_point_cloud(corridor, point_cloud, output, buffer_meters=25)

    assert count == 1
    corridor_summary = pd.read_csv(output / "corridor_lidar_summary.csv")
    assert corridor_summary["corridor_id"].tolist() == ["NEAR", "FAR"]
    assert corridor_summary["vegetation_points_within_buffer"].tolist() == [1, 0]
    assert corridor_summary.loc[1, "vegetation_points_per_hectare"] == 0


def test_point_cloud_pipeline_rejects_invalid_chunk_size(tmp_path):
    with pytest.raises(ValueError, match="chunk_size"):
        analyse_point_cloud("unused.geojson", "unused.las", tmp_path, chunk_size=0)


def test_ground_search_distance_must_be_positive(tmp_path):
    with pytest.raises(ValueError, match="ground_search_distance"):
        analyse_point_cloud("unused.geojson", "unused.las", tmp_path, ground_search_distance=0)


def test_ground_class_cannot_also_be_a_vegetation_class(tmp_path):
    with pytest.raises(ValueError, match="cannot also"):
        analyse_point_cloud("unused.geojson", "unused.las", tmp_path, vegetation_classes=[2, 3])


def test_vegetation_classes_must_be_unique(tmp_path):
    with pytest.raises(ValueError, match="unique"):
        analyse_point_cloud("unused.geojson", "unused.las", tmp_path, vegetation_classes=[3, 3])
