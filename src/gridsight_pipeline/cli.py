"""Command-line entry point."""
import argparse
import logging
import sys
from gridsight_pipeline.pipeline import analyse_corridor


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Analyse synthetic observations near a utility corridor.")
    parser.add_argument("--corridor", required=True, help="Input corridor GeoJSON")
    parser.add_argument("--vegetation", required=True, help="Input vegetation GeoJSON")
    parser.add_argument("--output", default="output", help="Output directory")
    parser.add_argument("--buffer-meters", type=float, default=25.0)
    return parser


def main() -> int:
    logging.basicConfig(level=logging.INFO, format="%(levelname)s: %(message)s")
    args = build_parser().parse_args()
    try:
        geojson, csv, count = analyse_corridor(
            args.corridor, args.vegetation, args.output, args.buffer_meters
        )
    except Exception as exc:
        logging.error("Processing failed: %s", exc)
        return 1
    logging.info("Found %d observations inside the illustrative buffer.", count)
    logging.info("GeoJSON output: %s", geojson)
    logging.info("Summary output: %s", csv)
    return 0


if __name__ == "__main__":
    sys.exit(main())
