"""Distance and proximity analysis for corridor observations."""
from __future__ import annotations
import geopandas as gpd
import numpy as np
import pandas as pd

def add_corridor_proximity_metrics(observations: gpd.GeoDataFrame, corridors: gpd.GeoDataFrame, corridor_feature_id_column: str) -> gpd.GeoDataFrame:
    """Attach centre-line distance and descriptive distance bands."""
    if observations.crs is None or corridors.crs is None or observations.crs != corridors.crs:
        raise ValueError("Observations and corridors must use the same defined CRS")
    result = observations.copy()
    if result.empty:
        result["distance_to_corridor_metres"] = pd.Series(dtype="float64")
        result["distance_band"] = pd.Series(dtype="object")
        return result
    if corridor_feature_id_column not in result.columns:
        raise ValueError(f"Missing corridor feature identifier column: {corridor_feature_id_column}")
    ids = pd.to_numeric(result[corridor_feature_id_column], errors="raise").astype(int)
    if ((ids < 0) | (ids >= len(corridors))).any():
        raise ValueError("Observation contains a corridor feature identifier outside the corridor dataset")
    distances = np.fromiter((corridors.geometry.iloc[i].distance(g) for i, g in zip(ids, result.geometry, strict=True)), dtype=float, count=len(result))
    result["distance_to_corridor_metres"] = distances
    result["distance_band"] = np.select([distances < 5, distances < 10, distances < 25], ["0-5 m", "5-10 m", "10-25 m"], default="25+ m")
    return result
