# Network-wide vegetation intelligence

GridSight combines three evidence streams into a per-span portfolio-screening view:

1. **Conductor proximity** — the existing span work-plan distance is converted to an illustrative 0–50 component.
2. **Repeat-survey growth** — positive annualised grid-cell growth is associated with the nearest span geometry inside a configurable search radius. The growth component is a relative percentile (0–30) across the assessed network; source vertical units are preserved.
3. **Survey completeness** — the existing 0–100 survey completeness index contributes up to 20 points and its warnings are carried into the summary.

Available components are renormalised when evidence is missing. Every row lists missing evidence and evidence coverage. A span with no evidence receives **Insufficient evidence**, not a zero-risk score. The output is sorted by screening score and includes a GeoJSON layer suitable for the desktop map.

## Outputs

- `network_vegetation_intelligence.csv`: ranked span register with score breakdown, evidence coverage and growth metrics.
- `network_vegetation_intelligence.geojson`: span geometry enriched with the assessment fields.
- `network_vegetation_intelligence.json`: settings, portfolio counts, data-quality warnings and limitations.

## Run

The assessment is generated automatically when the network model is enabled. For repeat-survey growth evidence, also supply `--baseline-point-cloud`, `--baseline-survey-date`, `--survey-date` and confirm vertical compatibility with `--confirm-vertical-reference`.

The optional growth association radius defaults to 25 metres and can be changed with `--growth-search-radius-metres`.

## Interpretation and limitations

This is a transparent portfolio-screening index, not an engineering risk score, statutory clearance threshold or prediction of future tree position. The clearance curve is illustrative; growth is ranked relatively rather than converted to a physical clearance forecast. Survey completeness is currently applied globally to each span, not spatially apportioned. Missing evidence is excluded from the weighted score and explicitly displayed. A high or low score must not be used to make electrical-safety or field-work decisions.

**GridSight is an educational portfolio prototype. Never use these outputs for real-world electrical safety, statutory clearance or operational maintenance decisions.**
