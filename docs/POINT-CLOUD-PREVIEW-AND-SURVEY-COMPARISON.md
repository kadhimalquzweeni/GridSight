# Point-cloud preview and repeat-survey comparison

## Raw registered LAS/LAZ preview

Start GridSight.Api and connect the WPF Dataset Browser. Select a registered PointCloud dataset and choose **Open selected 3D preview**.

The authenticated API endpoint is:

```http
GET /api/v1/datasets/{datasetId}/point-cloud-preview?maxPoints=100000
X-GridSight-Api-Key: <api-key>
```

The `maxPoints` value is bounded to 1,000–250,000 (default 100,000). The API invokes the existing Python `create_desktop_preview` utility, which reads the source in LAS/LAZ chunks, deterministically samples points, preserves source X/Y/Z and ASPRS classification, and writes the binary little-endian PLY format consumed by the native WPF viewer. Ground is grey, low vegetation green, medium vegetation amber and high vegetation red. No Open3D installation is required.

Generated previews are cached under the API output directory by dataset ID and sample limit. The original uploaded file is read-only and is not rewritten. LAZ decompression depends on the configured Python environment's `laspy[lazrs]` dependency. The viewer's existing two-million-vertex safety limit remains an upper bound; the API preview endpoint intentionally uses a lower limit.

## Repeat-survey comparison in the dataset browser

1. Register both surveys as PointCloud datasets using the same display name and supply their actual survey dates.
2. Register the corridor dataset and select **Set as corridor**.
3. Select the later survey in the catalogue.
4. Confirm that the earlier survey is the immediately preceding dated version shown by the workflow.
5. Review both dataset CRS and horizontal units in Dataset details. The API requires matching declared horizontal CRS and units.
6. LAS headers may not declare vertical units or vertical datum. If they are not available, tick the explicit confirmation only after verifying from authoritative survey metadata that both surveys use the same vertical units and vertical reference.
7. Choose **Compare with previous survey** and refresh the job until it succeeds. The change GeoJSON is added to the interactive feature map with change-type colours, and the 3D change model is downloaded and loaded over the current survey in the native viewer.

The API also accepts a repeat-survey job request with `baselinePointCloudDatasetId`, `pointCloudDatasetId`, `baselineSurveyDate`, `surveyDate` and `confirmVerticalReferenceCompatibility`. The acknowledgement is required if vertical reference metadata is missing. The current survey date must be later than the baseline date. Dataset IDs must identify registered PointCloud sources.

## Outputs and interpretation

The existing change-detection pipeline compares ground-normalised vegetation height distributions in fixed metric grid cells. It produces:

- `vegetation_changes.geojson` – spatial change-cell features.
- `vegetation_growth.csv` – per-cell before/after height, delta and annualised rate.
- `vegetation_change_summary.json` – survey and change totals.
- `vegetation_change_model.json` – compact 3D overlay in the current source point-cloud coordinate system.

The 2D and 3D overlays distinguish new (cyan), removed (grey), growth (red), reduction (green) and stable (amber) cells. It is an overlay of aggregated cells, not individual-tree tracking. Annualised rates and height differences retain source LAS Z units; they are not converted to metres by assumption.

## Important limitations

- Matching CRS labels do not prove that two surveys use the same coordinate epoch, horizontal datum realisation or survey registration quality.
- The API cannot infer a vertical datum or vertical units from LAS Z values. The confirmation is an explicit user assertion, not automatic verification.
- The current pipeline compares grid-cell medians and requires ground coverage in both surveys. It does not independently establish survey quality, vegetation identity or biological growth.
- New and removed cells indicate observed occupancy differences within comparable coverage, not confirmed planting or physical removal.
- The results are educational and must not be used for electrical clearance, asset safety, vegetation-management or engineering decisions.
