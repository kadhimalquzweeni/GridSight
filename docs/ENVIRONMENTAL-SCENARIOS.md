# Environmental conductor scenarios

GridSight generates four repeatable sensitivity scenarios from the synthetic network model:

- Reference conditions: reference temperature, no wind displacement and nominal tension factor.
- High temperature: elevated temperature increases illustrative conductor sag.
- High wind: configurable wind speed and direction displace the sampled conductor polyline laterally.
- Combined hot and windy: combines temperature and wind assumptions with an illustrative tension multiplier.

Each scenario has a complete 3D model under scenario_models/<scenario-id>/network_model.json. The desktop 3D viewer exposes these models through its Environment Scenario selector while retaining the same point cloud and terrain context.

## Outputs

- conductor_scenarios.json: scenario definitions, assumptions, viewer-model paths and headline results.
- scenario_clearance_observations.csv: one row per vegetation observation and scenario.
- scenario_clearance_observations.geojson: WGS84 point features with scenario-specific nearest span and distance attributes.
- scenario_comparison.csv: per-corridor review/monitor counts and changes relative to reference conditions.
- scenario_work_plan.csv: per-scenario, per-span assessment and prioritisation.
- scenario_models/<scenario-id>/network_model.json: complete scenario-specific 3D viewer model for the desktop selector.
- network_model_reference.json, network_model_high_temperature.json, network_model_high_wind.json and network_model_combined_stress.json: top-level copies registered by the API for artifact download.

Distances use point-to-segment projection against candidate segments of the sampled conductor polyline, rather than distance to the nearest sampled vertex. This is a more useful geometric estimate, but not a certified global minimum-distance solver or physical conductor model.

## Configuration

| CLI option | Default | Meaning |
|---|---:|---|
| --scenario-reference-temperature-c | 15 | Reference temperature in Celsius |
| --scenario-hot-temperature-c | 40 | High-temperature scenario in Celsius |
| --scenario-wind-speed-mps | 20 | Wind speed used by wind scenarios |
| --scenario-wind-direction-degrees | 90 | Direction of displacement, clockwise from north |
| --scenario-thermal-sag-coefficient-metres-per-c | 0.025 | Illustrative additional sag coefficient |
| --scenario-wind-displacement-coefficient-metres-per-mps2 | 0.0025 | Illustrative lateral displacement coefficient |
| --scenario-combined-tension-factor | 0.9 | Multiplier applied to sag in the combined scenario |
| --scenario-review-distance-metres | 5 | Descriptive review band |
| --scenario-monitor-distance-metres | 10 | Descriptive monitor band |

Run with the usual LiDAR workflow; scenarios are generated automatically whenever --network-model is enabled.

## Interpretation and limitations

The temperature coefficient, wind displacement coefficient and tension multiplier are transparent sensitivity parameters, not material- or line-specific physical constants. The workflow does not solve the catenary equation, conductor thermal state, elastic elongation, ice loading, wind pressure, attachment hardware response, terrain-dependent support loading or statutory clearance rules. Wind displacement is a simplified horizontal translation, not a full mechanical wind-load solution.

The model assumes horizontal coordinates and LAS Z values are compatible with metres. GridSight does not infer or convert vertical units or datum. Confirm source survey documentation before interpreting any vertical result.

All outputs are educational screening examples only. Review and monitor bands are descriptive user-configurable thresholds, not regulatory limits, safety clearances or field-work instructions. Do not use GridSight for real-world electrical safety, statutory clearance or operational vegetation-management decisions.
