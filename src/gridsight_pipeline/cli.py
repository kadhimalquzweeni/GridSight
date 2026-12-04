"""Command-line entry point."""

import argparse
import logging
import sys
from collections.abc import Sequence

from gridsight_pipeline.pipeline import analyse_corridor


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Analyse synthetic vegetation observations near a utility corridor."
    )
    parser.add_argument(
        "--corridor",
        required=True,
        help="Input corridor GeoJSON containing LineString or MultiLineString features",
    )
    parser.add_argument(
        "--vegetation",
        required=True,
        help="Input vegetation GeoJSON containing Point or MultiPoint features",
    )
    parser.add_argument("--output", default="output", help="Directory for generated reports")
    parser.add_argument(
        "--buffer-meters",
        type=float,
        default=25.0,
        help="Illustrative corridor buffer distance in metres (default: 25)",
    )
    parser.add_argument(
        "--log-level",
        choices=("DEBUG", "INFO", "WARNING", "ERROR"),
        default="INFO",
        help="Logging verbosity (default: INFO)",
    )
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    logging.basicConfig(
        level=getattr(logging, args.log_level),
        format="%(levelname)s: %(message)s",
    )

    try:
        geojson_path, csv_path, match_count = analyse_corridor(
            args.corridor,
            args.vegetation,
            args.output,
            args.buffer_meters,
        )
    except Exception as exc:
        logging.error("Processing failed: %s", exc)
        return 1

    logging.info("Found %d observations inside the illustrative buffer.", match_count)
    logging.info("GeoJSON output: %s", geojson_path)
    logging.info("Summary output: %s", csv_path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
