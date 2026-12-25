# Registered network-wide assessments

GridSight can submit a coordinated batch of existing analysis jobs from the Network Explorer. Select a Network, Route or Circuit and choose **Assess selected**. The API resolves every child circuit and its linked survey evidence.

## Dataset inheritance and resolution

For each circuit, the planner checks links on the circuit first, then its parent route and network. Span- and support-level links are not used as analysis inputs until the processing engine can clip source data to individual asset geometry. A circuit-specific link takes precedence over an inherited link.

- A registered **Corridor** dataset is required.
- A **PointCloud** dataset is preferred when available; otherwise a **Vegetation** dataset is used.
- Relationship labels containing **Current** or **Baseline** are respected.
- When repeat-survey comparison is requested, the planner resolves an explicit baseline or the next most recent linked point cloud. Circuits with only one available survey still receive a current-survey assessment; they simply have no growth comparison evidence. The API validates dates, CRS, horizontal units and vertical compatibility before queueing any resolved baseline comparison.

## Avoiding duplicate work

A survey linked at Network or Route level can apply to multiple circuits. Circuits that resolve to the same corridor, input and baseline dataset combination are grouped into one analysis job. This avoids running identical whole-corridor processing repeatedly. The response reports both the number of circuits covered and the number of jobs queued.

Each circuit without a usable dataset combination is reported with a reason; other circuits can still be queued. The batch response includes job IDs so the existing job and run history endpoints can track execution.

## Desktop workflow

1. Connect Network Explorer to the GridSight API.
2. Select a Network, Route or Circuit in the asset register.
3. Link Corridor and PointCloud or Vegetation datasets to the appropriate network level, route, circuit or span.
4. Optionally select repeat-survey comparison and explicitly confirm compatible vertical units/reference.
5. Choose the buffer distance and select **Assess selected**.
6. Review queued jobs and any circuits skipped due to missing or incompatible evidence.

## Scope and limitations

This is batch orchestration over the existing corridor pipeline, not a separate circuit-clipped processing engine. When datasets are inherited by multiple circuits, a grouped job processes the full extent of the linked corridor dataset; it does not clip LiDAR or vegetation to each circuit's registered geometry. The network asset register's geometry and survey links therefore need to represent the intended analysis extent.

The underlying vegetation score remains an illustrative portfolio-screening index. It is not an engineering risk model, statutory clearance assessment or prediction of future vegetation position. Do not use it to make real-world electrical safety or field-work decisions.
