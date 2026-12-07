# Milestone 30: Survey data quality and confidence assessment

GridSight now evaluates the completeness and consistency of LiDAR survey inputs and carries quality warnings into span-level vegetation work planning.

## Outputs

| File | Purpose |
|---|---|
| survey_quality_summary.json | Overall score, survey metadata, coverage metrics, repeat-survey comparison and warnings |
| survey_quality_overview.csv | One-row overview with the overall score, band, warning count and headline completeness metrics |
| survey_quality_components.csv | Transparent score breakdown and evidence for each component |
| survey_quality_by_corridor.csv | Corridor-specific ground-reference coverage, score, band and warnings |
| vegetation_work_plan.csv | Work items enriched with data-quality score, band and warnings |
| span_risk_summary.csv | Span summary enriched with the same quality evidence |
| span_clearance_observations.csv | Per-observation quality context |
| vegetation_work_plan.geojson | Map features enriched with quality attributes |
| network_model.json | 3D inspection model enriched with overall and per-observation quality context |

## Score model

The default 0–100 weighted completeness index is deliberately transparent:

| Component | Maximum |
|---|---:|
| Parseable horizontal CRS metadata | 15 |
| Valid and transformable coordinates | 20 |
| Non-zero LAS classification completeness | 15 |
| Matched vegetation observations with a ground reference | 25 |
| Ground-return distribution across the corridor buffer grid | 15 |
| Explicit vertical reference confirmation | 10 |
| **Total** | **100** |

Bands are Higher data completeness (80–100), Moderate data completeness (60–79.9) and Lower data completeness (below 60). These labels describe input completeness only. They are not statistical confidence intervals and do not estimate the probability that a clearance or work-priority result is correct.

Ground distribution uses a configurable regular grid (10 m by default). The estimated number of cells is derived from corridor-buffer area; the occupied-cell ratio is a broad sampling-distribution indicator, not a survey specification. Ground-reference coverage is taken from the existing per-corridor LiDAR summary.

## Vertical reference confirmation

LAS headers do not reliably establish the meaning, units or datum of Z values. The score therefore awards no vertical-reference points unless the user explicitly confirms the source vertical reference is known and compatible with the analysis assumptions. The synthetic conductor model assumes LAS Z values are in metres; GridSight does not convert vertical units or infer a vertical datum.

The desktop analysis screen includes a confirmation checkbox. The CLI equivalent is:

```powershell
--confirm-vertical-reference
```

This is an assertion supplied by the user, not an automatic validation of the LAS metadata. Leave it unchecked when uncertain.

## Repeat-survey ground consistency

When a baseline LAS/LAZ file is supplied, GridSight can compare mean ground-return elevations in shared fixed horizontal grid cells. The report includes shared-cell count, overlap ratio, median signed and absolute difference, and the 95th percentile absolute difference.

This comparison is only performed when vertical compatibility is explicitly confirmed. Otherwise it is marked Not assessed and a warning is emitted. The default review threshold is 0.5 source Z units and can be changed with --alignment-threshold-source-units. This is a configurable review trigger, not an acceptance tolerance. The comparison cannot independently prove horizontal registration or vertical datum compatibility.

## CLI options

- --quality-grid-cell-size-metres 10: ground-return coverage grid size.
- --alignment-threshold-source-units 0.5: repeat-survey ground-difference review threshold.
- --confirm-vertical-reference: explicitly confirm vertical units and datum compatibility.

The survey quality assessment runs automatically for LiDAR pipeline executions, including the desktop workflow. The generated CSVs are included in the HTML report and the files are registered in desktop analysis history.

## Limitations

- The score is a heuristic data-completeness index with fixed weights, not a calibrated statistical model.
- Ground-grid coverage is estimated from occupied cells divided by buffer area expressed in grid-cell units.
- Point density and classification counts do not prove that a survey captures every relevant tree or conductor interaction.
- Ground surface differences in shared cells cannot independently establish survey alignment.
- LAS vertical units and datum are not inferred; user confirmation does not verify source documentation.
- Existing synthetic conductors, support structures, distance bands and work priorities remain illustrative.

**GridSight is an educational portfolio prototype. Never use these scores or outputs for real-world electrical safety, statutory clearance, vegetation-management or field-work decisions.**
