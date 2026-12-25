"""Command-line entry point."""

import argparse
import logging
import math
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
    parser.add_argument("--baseline-point-cloud", help="Baseline LAS/LAZ survey for repeat-survey change detection")
    parser.add_argument("--baseline-survey-date", help="Baseline survey date (ISO YYYY-MM-DD)")
    parser.add_argument("--survey-date", help="Current survey date (ISO YYYY-MM-DD)")
    parser.add_argument("--change-cell-size-metres", type=float, default=2.0, help="Repeat-survey grid size (default: 2 m)")
    parser.add_argument("--change-height-threshold-source-units", type=float, default=0.5, help="Height change threshold in source LAS Z units (default: 0.5)")
    parser.add_argument(
        "--terrain-model", action="store_true",
        help="Build a ground-return DTM, corridor elevation profile and native 3D terrain overlay",
    )
    parser.add_argument("--terrain-resolution-metres", type=float, default=2.0, help="DTM grid resolution (default: 2 m)")
    parser.add_argument("--terrain-max-distance-metres", type=float, default=15.0, help="Maximum ground-return interpolation distance (default: 15 m)")
    parser.add_argument("--profile-interval-metres", type=float, default=10.0, help="Corridor elevation-profile sample interval (default: 10 m)")
    parser.add_argument(
        "--network-model", action="store_true",
        help="Generate synthetic overhead supports/conductors and illustrative 3D vegetation proximity outputs",
    )
    parser.add_argument("--pole-spacing-metres", type=float, default=150.0, help="Synthetic support spacing (default: 150 m)")
    parser.add_argument("--conductor-height-metres", type=float, default=18.0, help="Synthetic conductor support height (default: 18 m)")
    parser.add_argument("--conductor-sag-metres", type=float, default=3.0, help="Synthetic conductor sag (default: 3 m)")
    parser.add_argument("--conductor-lateral-offset-metres", type=float, default=3.0, help="Synthetic phase lateral offset (default: 3 m)")
    parser.add_argument("--scenario-reference-temperature-c", type=float, default=15.0, help="Reference conductor scenario temperature (default: 15 C)")
    parser.add_argument("--scenario-hot-temperature-c", type=float, default=40.0, help="High-temperature scenario temperature (default: 40 C)")
    parser.add_argument("--scenario-wind-speed-mps", type=float, default=20.0, help="Illustrative high-wind scenario speed (default: 20 m/s)")
    parser.add_argument("--scenario-wind-direction-degrees", type=float, default=90.0, help="Wind displacement direction clockwise from north (default: 90 degrees)")
    parser.add_argument("--scenario-thermal-sag-coefficient-metres-per-c", type=float, default=0.025, help="Illustrative additional sag coefficient (default: 0.025 m/C)")
    parser.add_argument("--scenario-wind-displacement-coefficient-metres-per-mps2", type=float, default=0.0025, help="Illustrative lateral displacement coefficient (default: 0.0025 m/(m/s)^2)")
    parser.add_argument("--scenario-combined-tension-factor", type=float, default=0.9, help="Illustrative combined-scenario tension multiplier (default: 0.9)")
    parser.add_argument("--scenario-review-distance-metres", type=float, default=5.0, help="Scenario work-plan review band (default: 5 m)")
    parser.add_argument("--scenario-monitor-distance-metres", type=float, default=10.0, help="Scenario work-plan monitor band (default: 10 m)")
    parser.add_argument("--priority-review-distance-metres", type=float, default=5.0, help="Illustrative work-planning review band (default: 5 m)")
    parser.add_argument("--planned-review-distance-metres", type=float, default=10.0, help="Illustrative work-planning monitor band (default: 10 m)")
    parser.add_argument("--growth-search-radius-metres", type=float, default=25.0, help="Maximum distance for associating repeat-survey growth cells with spans (default: 25 m)")
    parser.add_argument("--ground-search-distance", type=float, default=10.0, help="Maximum ground-reference distance in metres (default: 10)")
    parser.add_argument("--quality-grid-cell-size-metres", type=float, default=10.0, help="Grid size for ground-return coverage checks (default: 10 m)")
    parser.add_argument("--alignment-threshold-source-units", type=float, default=0.5, help="Repeat-survey ground-surface review threshold in source Z units (default: 0.5)")
    parser.add_argument("--confirm-vertical-reference", action="store_true", help="Confirm that the source vertical units and datum are known and compatible with the analysis assumptions")
    parser.add_argument(
        "--chunk-size", type=int, default=100_000,
        help="Number of LAS/LAZ points to read per chunk (default: 100000)"
    )
    parser.add_argument(
        "--pdal-summary",
        action="store_true",
        help="Run PDAL statistics on the input LAS/LAZ and write pdal_summary.json",
    )
    parser.add_argument(
        "--desktop-preview", action="store_true",
        help="Write a sampled classification-coloured PLY for the native GridSight desktop viewer",
    )
    parser.add_argument(
        "--open3d-preview",
        action="store_true",
        help="Export a classification-coloured, sampled Open3D PLY preview",
    )
    parser.add_argument(
        "--visualize-point-cloud",
        action="store_true",
        help="Open the Open3D preview in an interactive desktop window",
    )
    parser.add_argument(
        "--preview-max-points", type=int, default=250_000,
        help="Maximum source points sampled for the Open3D preview (default: 250000)",
    )
    parser.add_argument(
        "--preview-voxel-size", type=float, default=0.0,
        help="Optional Open3D voxel size in source coordinate units (default: disabled)",
    )
    parser.add_argument(
        "--orchestrated",
        action="store_true",
        help="Run analysis and reporting as a Prefect flow (install the orchestration extra)",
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

    uses_point_cloud_tools = (
        args.pdal_summary or args.open3d_preview or args.visualize_point_cloud
    )
    if not math.isfinite(args.quality_grid_cell_size_metres) or args.quality_grid_cell_size_metres <= 0:
        build_parser().error("--quality-grid-cell-size-metres must be a finite number greater than zero")
    if not math.isfinite(args.alignment_threshold_source_units) or args.alignment_threshold_source_units <= 0:
        build_parser().error("--alignment-threshold-source-units must be a finite number greater than zero")
    if args.baseline_point_cloud and not args.point_cloud:
        build_parser().error("--baseline-point-cloud requires --point-cloud as the current survey")
    if args.baseline_point_cloud and not args.confirm_vertical_reference:
        build_parser().error("--baseline-point-cloud requires --confirm-vertical-reference after verifying both surveys use compatible vertical units and datum")
    if args.baseline_point_cloud and (not args.baseline_survey_date or not args.survey_date):
        build_parser().error("--baseline-point-cloud requires both survey dates")
    if (args.baseline_survey_date or args.survey_date) and not args.baseline_point_cloud:
        build_parser().error("Survey dates can only be used with --baseline-point-cloud")
    if args.orchestrated and args.baseline_point_cloud:
        build_parser().error("Repeat-survey change detection is not yet available with --orchestrated")
    if (uses_point_cloud_tools or args.desktop_preview or args.network_model or args.terrain_model) and not args.point_cloud:
        build_parser().error("PDAL, Open3D, desktop preview, network-model and terrain-model options require --point-cloud")

    if args.orchestrated and (args.network_model or args.terrain_model):
        build_parser().error("--network-model and --terrain-model are not yet available with --orchestrated")

    if args.orchestrated:
        try:
            from gridsight_pipeline.orchestration import run_corridor_analysis

            result = run_corridor_analysis(
                corridor_path=args.corridor,
                output_dir=args.output,
                vegetation_path=args.vegetation,
                point_cloud_path=args.point_cloud,
                buffer_meters=args.buffer_meters,
                vegetation_classes=args.vegetation_classes,
                chunk_size=args.chunk_size,
                ground_class=args.ground_class,
                ground_search_distance=args.ground_search_distance,
                pdal_summary=args.pdal_summary,
                open3d_preview=args.open3d_preview or args.visualize_point_cloud,
                visualize_point_cloud=args.visualize_point_cloud,
                preview_max_points=args.preview_max_points,
                preview_voxel_size=args.preview_voxel_size,
                confirm_vertical_reference=args.confirm_vertical_reference,
                quality_grid_cell_size_metres=args.quality_grid_cell_size_metres,
                alignment_threshold_source_units=args.alignment_threshold_source_units,
            )
        except ImportError as exc:
            logging.error(
                "An optional dependency is not installed. Check the installation "
                "instructions in README.md (%s)",
                exc,
            )
            return 1
        except Exception:
            logging.exception("Orchestrated processing failed")
            return 1

        logging.info(
            "Found %d observations inside the illustrative buffer.",
            result["match_count"],
        )
        logging.info("GeoJSON output: %s", result["geojson_path"])
        logging.info("Summary output: %s", result["summary_path"])
        if result.get("corridor_summary_path"):
            logging.info("Corridor summary: %s", result["corridor_summary_path"])
        if result.get("summary_json_path"):
            logging.info("Survey quality summary: %s", result["summary_json_path"])
            logging.info("Survey data quality: %.1f/100 (%s)", result["data_quality_score"], result["data_confidence_band"])
        if result.get("pdal_summary_path"):
            logging.info("PDAL summary: %s", result["pdal_summary_path"])
        if result.get("open3d_preview_path"):
            logging.info("Open3D preview: %s", result["open3d_preview_path"])
        logging.info("Map output: %s", result["map_path"])
        logging.info("HTML report: %s", result["report_path"])
        return 0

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

    if args.point_cloud and args.network_model:
        try:
            from gridsight_pipeline.network_model import analyse_network_clearance
            network_result = analyse_network_clearance(
                args.corridor,
                geojson_path,
                args.point_cloud,
                args.output,
                pole_spacing_metres=args.pole_spacing_metres,
                conductor_height_metres=args.conductor_height_metres,
                conductor_sag_metres=args.conductor_sag_metres,
                conductor_lateral_offset_metres=args.conductor_lateral_offset_metres,
                ground_class=args.ground_class,
                chunk_size=args.chunk_size,
                vegetation_buffer_metres=args.buffer_meters,
            )
            logging.info("Network assets: %s", network_result["assets_path"])
            logging.info("Network model for desktop viewer: %s", network_result["model_path"])
            logging.info("3D clearance observations: %s", network_result["clearance_path"])
            logging.info("Network clearance summary: %s", network_result["summary_path"])

            from gridsight_pipeline.work_planning import assess_span_work_plan
            work_plan_result = assess_span_work_plan(
                network_result["model_path"], network_result["assets_path"], args.output,
                priority_review_distance_metres=args.priority_review_distance_metres,
                planned_review_distance_metres=args.planned_review_distance_metres,
            )
            logging.info("Span-level clearance observations: %s", work_plan_result["observations_csv_path"])
            logging.info("Prioritised vegetation work plan: %s", work_plan_result["work_plan_csv_path"])
            logging.info("Span risk summary: %s", work_plan_result["summary_csv_path"])
            logging.info("Work plan GeoJSON: %s", work_plan_result["work_plan_geojson_path"])

            from gridsight_pipeline.conductor_scenarios import generate_conductor_scenarios
            scenario_result = generate_conductor_scenarios(
                network_result["model_path"], args.output,
                reference_temperature_c=args.scenario_reference_temperature_c,
                hot_temperature_c=args.scenario_hot_temperature_c,
                wind_speed_mps=args.scenario_wind_speed_mps,
                wind_direction_degrees=args.scenario_wind_direction_degrees,
                thermal_sag_coefficient_metres_per_c=args.scenario_thermal_sag_coefficient_metres_per_c,
                wind_displacement_coefficient_metres_per_mps2=args.scenario_wind_displacement_coefficient_metres_per_mps2,
                combined_tension_factor=args.scenario_combined_tension_factor,
                review_distance_metres=args.scenario_review_distance_metres,
                monitor_distance_metres=args.scenario_monitor_distance_metres,
            )
            logging.info("Conductor scenario manifest: %s", scenario_result["manifest_path"])
            logging.info("Scenario comparison: %s", scenario_result["comparison_csv_path"])
            logging.info("Scenario work plan: %s", scenario_result["work_plan_csv_path"])
            logging.info("Scenario clearance observations: %s", scenario_result["observations_csv_path"])
        except Exception:
            logging.exception("Synthetic network modelling failed")
            return 1


    if args.point_cloud and args.baseline_point_cloud:
        try:
            from gridsight_pipeline.change_detection import analyse_vegetation_change
            change_result = analyse_vegetation_change(
                args.corridor, args.baseline_point_cloud, args.point_cloud, args.output,
                args.baseline_survey_date, args.survey_date,
                buffer_metres=args.buffer_meters, cell_size_metres=args.change_cell_size_metres,
                height_threshold_source_units=args.change_height_threshold_source_units,
                vegetation_classes=args.vegetation_classes, ground_class=args.ground_class,
                chunk_size=args.chunk_size, ground_search_distance_metres=args.ground_search_distance,
            )
            logging.info("Vegetation change GeoJSON: %s", change_result["geojson_path"])
            logging.info("Vegetation growth CSV: %s", change_result["csv_path"])
            logging.info("Vegetation change summary: %s", change_result["summary_path"])
            logging.info("3D change overlay: %s", change_result["model_path"])
        except Exception:
            logging.exception("Repeat-survey change detection failed")
            return 1

    if args.point_cloud and args.terrain_model:
        try:
            from gridsight_pipeline.terrain_model import build_terrain_model
            terrain_result = build_terrain_model(
                args.corridor, args.point_cloud, args.output,
                resolution_metres=args.terrain_resolution_metres,
                max_interpolation_distance_metres=args.terrain_max_distance_metres,
                profile_interval_metres=args.profile_interval_metres,
                buffer_metres=args.buffer_meters,
                ground_class=args.ground_class,
                chunk_size=args.chunk_size,
            )
            logging.info("Terrain GeoTIFF: %s", terrain_result["raster_path"])
            logging.info("Elevation profile: %s", terrain_result["profile_path"])
            logging.info("Terrain model for desktop viewer: %s", terrain_result["viewer_path"])
            logging.info("Terrain summary: %s", terrain_result["summary_path"])
            logging.info("Terrain summary CSV: %s", terrain_result["summary_csv_path"])
        except Exception:
            logging.exception("Terrain modelling failed")
            return 1

    if args.point_cloud and args.desktop_preview:
        try:
            from gridsight_pipeline.point_cloud_tools import create_desktop_preview
            preview_path, preview_metrics = create_desktop_preview(
                args.point_cloud, Path(args.output) / "point_cloud_preview.ply",
                max_points=100_000, chunk_size=args.chunk_size,
            )
            logging.info("Desktop 3D preview: %s", preview_path)
            logging.info("Desktop 3D preview metrics: %s", preview_metrics)
        except Exception:
            logging.exception("Could not create the native desktop point-cloud preview")
            return 1

    if args.point_cloud and uses_point_cloud_tools:
        try:
            from gridsight_pipeline.point_cloud_tools import (
                create_open3d_preview,
                generate_pdal_summary,
                visualize_open3d_preview,
            )

            if args.pdal_summary:
                pdal_path, _ = generate_pdal_summary(
                    args.point_cloud, Path(args.output) / "pdal_summary.json"
                )
                logging.info("PDAL summary: %s", pdal_path)

            preview_path = None
            if args.open3d_preview or args.visualize_point_cloud:
                preview_path, preview_metrics = create_open3d_preview(
                    args.point_cloud,
                    Path(args.output) / "point_cloud_preview.ply",
                    max_points=args.preview_max_points,
                    voxel_size=args.preview_voxel_size,
                    chunk_size=args.chunk_size,
                )
                logging.info("Open3D preview: %s", preview_path)
                logging.info("Open3D preview metrics: %s", preview_metrics)

            if args.visualize_point_cloud and preview_path is not None:
                visualize_open3d_preview(preview_path)
        except Exception:
            logging.exception("Optional PDAL/Open3D processing failed")
            return 1

    if args.point_cloud:
        try:
            from gridsight_pipeline.quality_assessment import assess_survey_quality
            quality_result = assess_survey_quality(
                args.corridor, args.point_cloud, args.output,
                buffer_metres=args.buffer_meters,
                grid_cell_size_metres=args.quality_grid_cell_size_metres,
                chunk_size=args.chunk_size,
                ground_class=args.ground_class,
                vegetation_classes=tuple(args.vegetation_classes),
                confirm_vertical_reference=args.confirm_vertical_reference,
                baseline_point_cloud_path=args.baseline_point_cloud,
                confirm_vertical_reference_compatibility=args.confirm_vertical_reference,
                alignment_threshold_source_units=args.alignment_threshold_source_units,
            )
            logging.info(
                "Survey data quality: %.1f/100 (%s)",
                quality_result["data_quality_score"], quality_result["data_confidence_band"],
            )
            logging.info("Survey quality summary: %s", quality_result["summary_json_path"])
            logging.info("Survey quality by corridor: %s", quality_result["corridor_csv_path"])
            logging.info("Survey quality warnings: %d", quality_result["warning_count"])

            if args.network_model:
                from gridsight_pipeline.network_intelligence import assess_network_vegetation_intelligence
                intelligence_result = assess_network_vegetation_intelligence(
                    Path(args.output) / "vegetation_work_plan.csv",
                    Path(args.output) / "vegetation_work_plan.geojson",
                    args.output,
                    change_geojson=(Path(args.output) / "vegetation_changes.geojson") if args.baseline_point_cloud else None,
                    quality_summary_json=quality_result["summary_json_path"],
                    growth_search_radius_metres=args.growth_search_radius_metres,
                )
                logging.info("Network vegetation intelligence: %s", intelligence_result["csv_path"])
                logging.info("Network intelligence map layer: %s", intelligence_result["geojson_path"])
                logging.info("Scored spans: %d / %d", intelligence_result["scored_span_count"], intelligence_result["span_count"])
        except Exception:
            logging.exception("Survey data-quality assessment failed")
            return 1

    try:
        summary_paths = [csv_path]
        corridor_name = "corridor_lidar_summary.csv" if args.point_cloud else "corridor_summary.csv"
        corridor_summary = Path(args.output) / corridor_name
        if corridor_summary.is_file():
            summary_paths.append(corridor_summary)
        if args.point_cloud:
            for quality_name in ("survey_quality_overview.csv", "survey_quality_components.csv", "survey_quality_by_corridor.csv"):
                quality_path = Path(args.output) / quality_name
                if quality_path.is_file():
                    summary_paths.append(quality_path)
        if args.network_model:
            network_summary = Path(args.output) / "network_clearance_summary.csv"
            if network_summary.is_file():
                summary_paths.append(network_summary)
            span_observations = Path(args.output) / "span_clearance_observations.csv"
            if span_observations.is_file():
                summary_paths.append(span_observations)
            span_summary = Path(args.output) / "span_risk_summary.csv"
            if span_summary.is_file():
                summary_paths.append(span_summary)
            work_plan_csv = Path(args.output) / "vegetation_work_plan.csv"
            if work_plan_csv.is_file():
                summary_paths.append(work_plan_csv)
            intelligence_csv = Path(args.output) / "network_vegetation_intelligence.csv"
            if intelligence_csv.is_file():
                summary_paths.append(intelligence_csv)
            for scenario_name in ("scenario_comparison.csv", "scenario_work_plan.csv"):
                scenario_csv = Path(args.output) / scenario_name
                if scenario_csv.is_file():
                    summary_paths.append(scenario_csv)
        if args.baseline_point_cloud:
            change_summary = Path(args.output) / "vegetation_growth.csv"
            if change_summary.is_file():
                summary_paths.append(change_summary)
        if args.terrain_model:
            elevation_profile = Path(args.output) / "elevation_profile.csv"
            if elevation_profile.is_file():
                summary_paths.append(elevation_profile)
            terrain_summary = Path(args.output) / "terrain_summary.csv"
            if terrain_summary.is_file():
                summary_paths.append(terrain_summary)
        map_path, report_path = generate_visual_report(args.corridor, geojson_path, args.output, summary_paths)
    except Exception:
        logging.exception("Could not generate the visual report")
        return 1
    logging.info("Map output: %s", map_path)
    logging.info("HTML report: %s", report_path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
