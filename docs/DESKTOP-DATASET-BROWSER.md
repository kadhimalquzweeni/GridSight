# Desktop dataset browser

The WPF desktop application includes a dataset browser backed by the authenticated GridSight REST API.

## Start the API and desktop application

The API owns the shared analysis worker while it is running. Start the API first, then launch the desktop application. The desktop detects that the API owns the worker lease and remains available for browsing and API-backed job submission; it does not start a second local worker.

From the repository root, in PowerShell:

~~~powershell
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($bytes)
$env:GRIDSIGHT_API_KEY = [Convert]::ToBase64String($bytes)
$rng.Dispose()

dotnet run --project GridSight.Api
~~~

Keep this terminal open. In another terminal, launch the desktop:

~~~powershell
dotnet run --project GridSight.Desktop
~~~

Open **Dataset browser** in the sidebar. The API address defaults to http://127.0.0.1:5080. Paste the same API key into the API Key field and select **Connect**. If GRIDSIGHT_API_KEY is present in the desktop process environment, the field is prefilled. The key is held in the view for the lifetime of the desktop process and is not written to the repository or configuration files.

## Browser features

- Browse up to 500 registered datasets and filter by type or name.
- Inspect original file details, version, upload date, survey date, SHA-256, feature/point count and spatial metadata.
- View coverage extents in their native coordinate system. The view intentionally does not relabel projected LAS coordinates as longitude/latitude or silently reproject datasets. Extents from other datasets are overlaid only when their CRS and horizontal units match.
- Review versions and the API's bounding-extent overlap screening results.
- Assign a Corridor dataset and either a Vegetation or PointCloud dataset, set a buffer distance and submit an analysis through the API.
- Refresh the returned job status using its job ID.

The browser submits dataset IDs to POST /api/v1/jobs; the API resolves the registered source files in managed storage and runs the existing Python pipeline. The original uploaded files are not copied into the desktop process. Repeat-survey baseline selection and advanced pipeline options remain available through the API/CLI rather than this first browser screen.

## Worker ownership

GridSight uses a database-backed single-worker lease shared by the desktop and API. Do not start the API while a desktop instance already owns the lease. Start the API first if you want the desktop browser to submit API jobs. If the API is stopped, restart the desktop to acquire the worker lease for local desktop analysis.
