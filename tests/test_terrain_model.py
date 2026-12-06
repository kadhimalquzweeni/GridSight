import json
import laspy
import numpy as np
import pytest
import rasterio
from pyproj import CRS, Transformer

from gridsight_pipeline.terrain_model import build_terrain_model


def create_ground_las(path):
    transformer = Transformer.from_crs("EPSG:4326", "EPSG:32630", always_xy=True)
    lon = [-1.08, -1.078, -1.076, -1.074, -1.072, -1.07, -1.078, -1.074, -1.07]
    lat = [53.96, 53.96, 53.96, 53.96, 53.96, 53.96, 53.96003, 53.96003, 53.96003]
    x, y = transformer.transform(lon, lat)
    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs(CRS.from_epsg(32630))
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([min(x), min(y), 0.0])
    cloud = laspy.LasData(header)
    cloud.x = x
    cloud.y = y
    cloud.z = [100, 101, 102, 103, 104, 105, 100, 102, 104]
    cloud.classification = np.full(len(x), 2, dtype=np.uint8)
    cloud.return_number = np.ones(len(x), dtype=np.uint8)
    cloud.number_of_returns = np.ones(len(x), dtype=np.uint8)
    cloud.write(path)


def create_corridor(path):
    path.write_text(
        '{"type":"FeatureCollection","name":"corridor",'
        '"crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},'
        '"features":[{"type":"Feature","properties":{"corridor_id":"LINE-A"},'
        '"geometry":{"type":"LineString","coordinates":[[-1.08,53.96],[-1.07,53.96]]}}]}',
        encoding="utf-8",
    )


def test_build_terrain_model_writes_geotiff_profile_and_viewer_grid(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    cloud = tmp_path / "ground.las"
    output = tmp_path / "output"
    create_corridor(corridor)
    create_ground_las(cloud)

    result = build_terrain_model(
        corridor, cloud, output, resolution_metres=5,
        max_interpolation_distance_metres=20, profile_interval_metres=20,
        buffer_metres=10, chunk_size=3,
    )

    assert result["raster_path"].is_file()
    assert result["profile_path"].is_file()
    assert result["viewer_path"].is_file()
    assert result["summary_path"].is_file()
    assert result["summary_csv_path"].is_file()
    viewer = json.loads(result["viewer_path"].read_text(encoding="utf-8"))
    assert viewer["model_type"] == "gridsight_terrain_surface"
    assert viewer["grid_rows"] == len(viewer["terrain_rows"])
    assert viewer["grid_columns"] == len(viewer["terrain_rows"][0])
    assert any(cell is not None and len(cell) == 3 for row in viewer["terrain_rows"] for cell in row)
    with rasterio.open(result["raster_path"]) as dataset:
        assert dataset.crs is not None
        assert dataset.width > 0
        assert dataset.height > 0
        assert dataset.nodata == -9999.0
    profile = __import__("pandas").read_csv(result["profile_path"])
    assert len(profile) >= 2
    assert profile["corridor_id"].eq("LINE-A").all()
    assert profile["chainage_metres"].iloc[0] == pytest.approx(0)
    assert profile["terrain_elevation_source_units"].notna().any()


def test_terrain_model_rejects_non_positive_resolution(tmp_path):
    with pytest.raises(ValueError, match="resolution_metres"):
        build_terrain_model("unused.geojson", "unused.las", tmp_path, resolution_metres=0)


def test_terrain_model_rejects_excessive_raster_size(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    cloud = tmp_path / "ground.las"
    create_corridor(corridor)
    create_ground_las(cloud)
    with pytest.raises(ValueError, match="cells"):
        build_terrain_model(
            corridor, cloud, tmp_path / "output",
            resolution_metres=0.001, max_interpolation_distance_metres=20,
            buffer_metres=10,
        )
