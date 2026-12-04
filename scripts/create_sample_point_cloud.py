"""Generate a small synthetic LAS file for GridSight demonstrations."""

from pathlib import Path

import laspy
import numpy as np
from pyproj import CRS, Transformer

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "sample-data" / "vegetation_sample.las"

# Synthetic locations near the sample corridor, stored in UTM zone 30N.
to_utm = Transformer.from_crs("EPSG:4326", "EPSG:32630", always_xy=True)
locations = [
    (-1.0750, 53.96005, 24.0, 3),
    (-1.0740, 53.96008, 31.5, 4),
    (-1.0730, 53.96010, 42.0, 5),
    (-1.0750, 54.05000, 28.0, 5),
    (-1.0750, 53.96006, 18.0, 2),
]
longitude = np.array([item[0] for item in locations])
latitude = np.array([item[1] for item in locations])
easting, northing = to_utm.transform(longitude, latitude)

header = laspy.LasHeader(point_format=3, version="1.2")
header.add_crs(CRS.from_epsg(32630))
header.scales = np.array([0.001, 0.001, 0.001])
header.offsets = np.array([float(easting.min()), float(northing.min()), 0.0])

cloud = laspy.LasData(header)
cloud.x = easting
cloud.y = northing
cloud.z = np.array([item[2] for item in locations])
cloud.classification = np.array([item[3] for item in locations], dtype=np.uint8)
cloud.return_number = np.ones(len(locations), dtype=np.uint8)
cloud.number_of_returns = np.ones(len(locations), dtype=np.uint8)

OUTPUT.parent.mkdir(parents=True, exist_ok=True)
cloud.write(OUTPUT)
print(f"Created synthetic point cloud: {OUTPUT}")
