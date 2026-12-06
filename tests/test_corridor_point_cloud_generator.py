import laspy
import numpy as np

from scripts.create_corridor_point_cloud import generate_point_cloud


def test_corridor_point_cloud_generator_writes_classified_las(tmp_path):
    output = tmp_path / "corridor_sample.las"

    path, metrics = generate_point_cloud(
        output,
        ground_points=500,
        vegetation_points=300,
        outside_points=100,
        seed=7,
    )

    assert path == output
    assert metrics["total_points"] == 900
    assert metrics["ground_points"] == 500
    assert metrics["vegetation_points_inside_corridor_area"] == 300
    assert metrics["vegetation_points_outside_default_buffer"] == 100

    with laspy.open(output) as reader:
        assert reader.header.point_count == 900
        assert reader.header.parse_crs().to_epsg() == 32630
        points = reader.read()
        classes, counts = np.unique(points.classification, return_counts=True)
        class_counts = dict(zip(classes.tolist(), counts.tolist()))
        assert class_counts[2] == 500
        assert sum(class_counts.get(code, 0) for code in (3, 4, 5)) == 400
        assert set(class_counts).issubset({2, 3, 4, 5})
        assert np.isfinite(points.x).all()
        assert np.isfinite(points.y).all()
        assert np.isfinite(points.z).all()
