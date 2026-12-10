# TMAP production and SD layout

Center produces TMAP maps through one normal export workflow. Use the matching
SDK 0.3.0 producer tools and compatible device software. Release packages include
the matching SDK tools under `share/tmap/tools`. Compressed rasters require a
0.3.0-compatible reader; existing raw raster maps remain supported.

## SD output

Choose an SD output root, rather than an individual style directory. Production
writes the installation structure itself:

```text
SD-root/
  maps/tmap/osm/
    world-osm-z0-7.tmap
    china-osm-z8-12.tmap
    great-britain-osm-z8-12.tmap
    kunming-osm-z13-16.tmap
    london-osm-z13-17.tmap
  maps/tmap/terrain/
    kunming-terrain-z16.tmap
    london-terrain-z16.tmap
  maps/tmap/satellite/
    kunming-satellite-z16.tmap
    london-satellite-z16.tmap
  trailmate/packs/fonts/<font-identity>/...
```

Each city/style file holds that style's raster data and the city's outdoor
sections, including its own graph and numeric DEM. This avoids requiring a
separate navigation/elevation file when changing basemap style. Production
reuses one prepared outdoor dataset, then streams it into each selected file;
on-card duplication is an explicit cost of these self-contained style files.
Shared POI/search and font-reference sections are also retained. Font files
remain content-addressed shared dependencies. Copy the `maps` and `trailmate`
directories to the card root, preserving their structure. Creating more maps in
the same output root is supported. Existing map names are protected against
overwrite. Temporary publication files are removed after failure/cancellation.
Large files require a filesystem that supports their size; check device support
before selecting a card filesystem.

Reports, source plans, previews and intermediate databases live under the host's
local application-data `TrailMateCenter/production` directory. They are retained
as production evidence, and are not part of SD installation.

Raster filenames always include the style's actual minimum/maximum display
zoom, or a single level such as `z16`. Export derives this from the style's
descriptor, replacing any stale zoom suffix in a supplied name. It does not
copy another style's wider range. `normalize-style-names SD-root` upgrades
earlier Center style filenames from these same descriptors without changing
map bytes, and refuses conflicting destinations.

## Commands

```text
TmapTool map unified-plan.json
TmapTool dem-pyramid elevation-plan.json
TmapTool verify SD-root/maps/tmap/osm/london-osm-z13-17.tmap
```

`map` accepts `TmapUnifiedExportPlan`: `Name`, `OutputDirectory`,
`PythonExecutable`, `ToolsDirectory` (SDK tools), `Raster` (the existing raster
plan), and optional `Region` or `Navigation`. Choose at most one outdoor source
workflow. The producer builds the display data, invokes the Center outdoor
workflow and SDK packer, combines native sections and publishes each selected
style directly in its final SD subdirectory. Combined multi-style containers
may exist as internal production intermediates; they are not the SD layout.
Unified maps use 4096-byte physical pages. Raster-only maps do not need Python.
Use absolute filesystem paths inside unified and DEM plans; relative paths in
these plans currently resolve from the command's working directory.

`dem-pyramid` accepts `TmapDemPyramidPlan` and adds elevation to an existing native
display map in the same SD root. The plan specifies bounds, grid step in degrees,
maximum display zoom, optional source zoom, cache directory, preparation script,
SDK tool directory and explicit resource budgets. Replacement rechecks the
original build identity. This command is intended for display maps that do not
already contain outdoor sections.

`verify` checks display metadata/index pages, each referenced raster pixel
payload, and every outdoor data page. A sampled visual preview alone does not
establish complete file integrity.

## Resolution and coverage

Elevation sampling interval is independent of raster zoom. One degree of
latitude is approximately 111 km; longitudinal distances shrink with latitude.
Display zoom selects a stored decimated level, while elevation/profile analysis
defaults to the finest stored grid. Coarser levels retain source sample heights
and coordinates. They do not create new terrain detail. Source resolution is
reported conservatively alongside grid spacing; denser output samples do not
improve the source's actual accuracy.

The current production scope is world z0–7, China and Great Britain z8–12 with
numeric elevation and no routing; Kunming and London additionally contain local
walkable graphs, numeric DEM and height-tagged contour vectors. City raster
styles can have different zoom ranges. A TMAP file includes only the capabilities
selected and supplied during production; inspect them independently.

Terrarium coverage ends near ±85.0511° latitude. Missing/out-of-domain samples
remain NoData. Source dates, hashes and attribution belong in the production
record. Terrain shading is an image; profile calculations read numeric DEM.
Contour vectors store their elevations and are drawn at runtime. These workflows
do not claim automatic device-side contour extraction from arbitrary new DEMs.

## Embedded compatibility

The independent SDK implements the required native-display extension. Older
SDKs reject it. Device firmware needs that SDK and appropriate map discovery,
rendering and navigation integration before these maps are usable on hardware.
Container size is not MCU RAM usage: page buffers, reader workspaces, routing
state, plot storage, file adapters and task stacks require separate budgets.
Host tests and compiler stack reports do not measure physical board RAM/PSRAM
peaks, SD latency or battery consumption.
