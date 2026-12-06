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
    with laspy.open(output) as reader:
        assert reader.header.point_count == 900
        assert reader.header.parse_crs().to_epsg() == 32630
        points = reader.read()
        classes, counts = np.unique(points.classification, return_counts=True)
        assert dict(zip(classes.tolist(), counts.tolist())) == {2: 500, 3: 0, 4: 0, 5: 0} or (
            counts.sum() == 900 and 2 in classes and 3 in classes and 4 in classes and 5 in classes
        )
        assert np.isfinite(points.x).all()
        assert np.isfinite(points.y).all()
        assert np.isfinite(points.z).all()
