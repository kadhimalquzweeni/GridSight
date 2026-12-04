"""Command-line entry point."""

import argparse
import logging
import sys
from pathlib import Path
from collections.abc import Sequence

from gridsight_pipeline.pipeline import analyse_corridor
from gridsight_pipeline.point_cloud import analyse_point_cloud
from gridsight_pipeline.reporting import generate_visual_report


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Analyse vegetation observations near a synthetic utility corridor."
    )
    parser.add_argument("--corridor", required=True, help="Input corridor GeoJSON")
    input_group = parser.add_mutually_exclusive_group(required=True)
    input_group.add_argument("--vegetation", help="Input vegetation GeoJSON")
    input_group.add_argument("--point-cloud", help="Input LAS/LAZ point cloud with a defined CRS")
    parser.add_argument("--output", default="output", help="Directory for generated reports")
    parser.add_argument(
        "--buffer-meters", type=float, default=25.0,
        help="Illustrative corridor buffer distance in metres (default: 25)"
    )
    parser.add_argument(
        "--vegetation-classes", type=int, nargs="+", default=[3, 4, 5],
        help="LAS vegetation classification codes (default: 3 4 5)"
    )
    parser.add_argument("--ground-class", type=int, default=2, help="LAS ground classification code (default: 2)")
    parser.add_argument("--ground-search-distance", type=float, default=10.0, help="Maximum ground-reference distance in metres (default: 10)")
    parser.add_argument(
        "--chunk-size", type=int, default=100_000,
        help="Number of LAS/LAZ points to read per chunk (default: 100000)"
    )
    parser.add_argument(
        "--log-level", choices=("DEBUG", "INFO", "WARNING", "ERROR"), default="INFO",
        help="Logging verbosity (default: INFO)"
    )
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    logging.basicConfig(
        level=getattr(logging, args.log_level), format="%(levelname)s: %(message)s"
    )
    try:
        if args.vegetation:
            geojson_path, csv_path, match_count = analyse_corridor(
                args.corridor, args.vegetation, args.output, args.buffer_meters
            )
        else:
            geojson_path, csv_path, match_count = analyse_point_cloud(
                args.corridor, args.point_cloud, args.output, args.buffer_meters,
                args.vegetation_classes, args.chunk_size,
                args.ground_class, args.ground_search_distance
            )
    except Exception:
        logging.exception("Processing failed")
        return 1

    logging.info("Found %d observations inside the illustrative buffer.", match_count)
    logging.info("GeoJSON output: %s", geojson_path)
    logging.info("Summary output: %s", csv_path)
    try:
        summary_paths = [csv_path]
        corridor_name = "corridor_lidar_summary.csv" if args.point_cloud else "corridor_summary.csv"
        corridor_summary = Path(args.output) / corridor_name
        if corridor_summary.is_file():
            summary_paths.append(corridor_summary)
        map_path, report_path = generate_visual_report(args.corridor, geojson_path, args.output, summary_paths)
    except Exception:
        logging.exception("Could not generate the visual report")
        return 1
    logging.info("Map output: %s", map_path)
    logging.info("HTML report: %s", report_path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
