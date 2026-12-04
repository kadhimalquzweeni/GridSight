"""Core geospatial corridor analysis operations."""
from pathlib import Path
import geopandas as gpd
import pandas as pd


def analyse_corridor(corridor_path: str | Path, vegetation_path: str | Path,
                     output_dir: str | Path, buffer_meters: float = 25.0
                     ) -> tuple[Path, Path, int]:
    """Find vegetation observations inside an illustrative corridor buffer.

    This is a learning demonstration, not an engineering clearance calculation.
    Both vector inputs must have a defined coordinate reference system.
    """
    if buffer_meters <= 0:
        raise ValueError("buffer_meters must be greater than zero")

    corridor = gpd.read_file(corridor_path)
    vegetation = gpd.read_file(vegetation_path)
    if corridor.empty:
        raise ValueError("Corridor dataset contains no features")
    if vegetation.empty:
        raise ValueError("Vegetation dataset contains no features")
    if corridor.crs is None:
        raise ValueError("Corridor dataset must define a coordinate reference system")
    if vegetation.crs is None:
        raise ValueError("Vegetation dataset must define a coordinate reference system")

    corridor = corridor[corridor.geometry.notna() & ~corridor.geometry.is_empty].copy()
    vegetation = vegetation[vegetation.geometry.notna() & ~vegetation.geometry.is_empty].copy()
    if corridor.empty or vegetation.empty:
        raise ValueError("Input datasets must contain valid geometries")

    source_crs = corridor.crs
    metric_crs = corridor.estimate_utm_crs()
    if metric_crs is None:
        raise ValueError("Could not determine a suitable projected CRS for corridor data")

    corridor_metric = corridor.to_crs(metric_crs)
    vegetation_metric = vegetation.to_crs(metric_crs)
    buffers = gpd.GeoDataFrame(
        {"corridor_id": range(len(corridor_metric))},
        geometry=corridor_metric.geometry.buffer(buffer_meters),
        crs=metric_crs,
    )
    matches = gpd.sjoin(
        vegetation_metric, buffers[["corridor_id", "geometry"]],
        how="inner", predicate="intersects",
    ).drop(columns=["index_right"], errors="ignore").to_crs(source_crs)

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    geojson_path = output / "nearby_vegetation.geojson"
    csv_path = output / "summary.csv"
    matches.to_file(geojson_path, driver="GeoJSON")
    pd.DataFrame([{
        "corridor_features": len(corridor),
        "vegetation_observations": len(vegetation),
        "observations_within_buffer": len(matches),
        "buffer_distance_metres": buffer_meters,
        "source_crs": str(source_crs),
    }]).to_csv(csv_path, index=False)
    return geojson_path, csv_path, len(matches)
