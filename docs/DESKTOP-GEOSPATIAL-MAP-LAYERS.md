# Desktop geospatial map layers

The dataset browser now includes a separate GeoJSON feature map tab alongside its native-coordinate coverage extent view.

## Feature layers

- Select a registered Corridor or Vegetation dataset and add it as a map layer.
- The desktop downloads the source through the authenticated dataset content endpoint, parses it into the native WPF map and removes the temporary download afterwards.
- Multiple datasets can be overlaid. Corridor and vegetation layers use distinct styling.
- Double-click a loaded layer in the layer list to toggle its visibility.
- Use Fit to frame the loaded layers or Clear to remove all current layers.
- Click points, lines or polygons to inspect the source feature properties.
- The map limits each layer to the first 20,000 displayable features to keep interaction bounded. The source dataset remains unchanged and complete in managed API storage.

## Coordinate reference system handling

The feature map deliberately accepts GeoJSON catalogue records identified as OGC:CRS84 (RFC 7946 longitude/latitude). This matches the existing WGS84-to-Web-Mercator renderer. It does not treat projected LAS coordinates or legacy/unknown GeoJSON CRS declarations as longitude/latitude. Those datasets remain visible in the coverage extent view, where overlays are limited to matching CRS and horizontal units.

## LiDAR and point-cloud previews

Point-cloud datasets appear in the native-coordinate coverage view using their LAS/LAZ header extents, including Z range in dataset details. This milestone does not decode raw LAS/LAZ files into a new sampled map layer. Classified point-cloud rendering remains available in the existing native 3D viewer for analysis-generated desktop PLY previews. LAZ decompression and direct uploaded-survey point sampling are not claimed by this map-layer feature.

## API access

The desktop uses the authenticated GET /api/v1/datasets/{datasetId}/content endpoint. No new public endpoint or unauthenticated file access is introduced. The dataset API key is sent in the existing request header.
