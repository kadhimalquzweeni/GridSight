# Milestone 29: Span-level vegetation assessment and work planning

GridSight now extends the synthetic overhead-network workflow from corridor-level proximity into span-level screening. The workflow evaluates each matched vegetation observation against candidate 3D conductor segments, assigns the closest conductor asset, span and phase, and calculates the closest point on the selected segment using a 3D point-to-segment projection.

A midpoint KD-tree narrows the candidate segment set before projection. The output records the candidate count and method so the result is traceable. This is more geometrically meaningful than comparing only with sampled conductor vertices, but candidate pruning means it is still a screening approximation rather than a globally certified minimum-distance solver.

## Outputs

| File | Purpose |
|---|---|
| `span_clearance_observations.csv` | Per-observation span, conductor phase, 3D segment distance, horizontal and vertical separation, and priority rationale |
| `span_risk_summary.csv` | One row per conductor span, including observation counts, minimum/mean distance and classification breakdown |
| `vegetation_work_plan.csv` | Ranked span work register with priority, evidence counts and reason |
| `vegetation_work_plan.geojson` | Span geometry and work-plan attributes for GIS map layers |
| `vegetation_work_plan.json` | Work-plan settings, priority totals and full span records |
| `network_model.json` | Existing 3D model enriched with span/phase proximity attributes and work-plan data |

Spans with no matched vegetation observations are retained as `No observations`; they are not silently removed from the register.

## Priority bands

The default bands are configurable:

- `Priority review`: nearest observation is closer than 5 m.
- `Planned review`: nearest observation is at least 5 m but closer than 10 m.
- `Monitor`: nearest observation is 10 m or more away.
- `No observations`: no matched vegetation observation was assigned to the span.

These are descriptive prototype bands, not statutory limits, operational work instructions, or electrical safety thresholds. They are not calibrated to conductor voltage, asset owner policy, vegetation species, tree movement, weather, thermal loading, survey accuracy or applicable regulations. The work-order number is a deterministic sorting aid, not a validated risk score.

## Run

The desktop LiDAR pipeline enables the network model and work-planning stage automatically. For direct CLI use:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/corridor_lidar_sample.las --output output --network-model --priority-review-distance-metres 5 --planned-review-distance-metres 10
```

The two thresholds must be finite, positive and strictly increasing. The current model assumes LAS Z coordinates and synthetic conductor heights are compatible metre values. Horizontal coordinates are transformed to the corridor analysis CRS; vertical units and datum are not inferred or converted.

## Limitations

- The network geometry, support locations, conductor phase offsets and sag remain synthetic.
- Distances are computed in 3D using the source Z values as metres, an assumption inherited from the network prototype.
- A KD-tree selects a bounded set of nearby segment midpoints before exact point-to-segment projection; the result is not a formal global closest-distance guarantee.
- The analysis is based on the existing classified vegetation observations, not a complete tree inventory or biological tree model.
- Growth rates from repeat surveys are not yet fused into this span work register. Survey-to-survey change remains a separate evidence layer.
- Priority bands are user-configurable screening categories and do not represent real utility clearance standards.

**GridSight is an educational portfolio prototype. Never use these outputs to make real-world electrical safety, statutory clearance, vegetation-management or field-work decisions.**
