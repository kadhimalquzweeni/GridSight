import laspy
import numpy as np
import pytest
from pyproj import Transformer
from gridsight_pipeline.point_cloud import analyse_point_cloud


def create_sample_las(path):
    transformer = Transformer.from_crs("EPSG:4326", "EPSG:32630", always_xy=True)
    x, y = transformer.transform([-1.075, -1.075], [53.96005, 54.05])
    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs("EPSG:32630")
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([min(x), min(y), 0.0])
    cloud = laspy.LasData(header)
    cloud.x = x
    cloud.y = y
    cloud.z = [24.0, 28.0]
    cloud.classification = np.array([3, 5], dtype=np.uint8)
    cloud.return_number = np.ones(2, dtype=np.uint8)
    cloud.number_of_returns = np.ones(2, dtype=np.uint8)
    cloud.write(path)


def test_point_cloud_pipeline_finds_nearby_vegetation(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    corridor.write_text(
        '{"type":"FeatureCollection","name":"corridor",'
        '"crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},'
        '"features":[{"type":"Feature","properties":{},'
        '"geometry":{"type":"LineString","coordinates":[[-1.08,53.96],[-1.07,53.96]]}}]}',
        encoding="utf-8",
    )
    point_cloud = tmp_path / "sample.las"
    create_sample_las(point_cloud)
    geojson, summary, count = analyse_point_cloud(
        corridor, point_cloud, tmp_path / "output", buffer_meters=25, chunk_size=1
    )
    assert count == 1
    assert geojson.exists()
    assert summary.exists()


def test_point_cloud_pipeline_rejects_invalid_chunk_size(tmp_path):
    with pytest.raises(ValueError, match="chunk_size"):
        analyse_point_cloud("unused.geojson", "unused.las", tmp_path, chunk_size=0)
