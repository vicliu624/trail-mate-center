# Changelog

All notable changes to this project will be documented in this file.

The format is based on Keep a Changelog, and this project follows Semantic Versioning for release tags.

## [Unreleased]

### Fixed

- Align ordinary map export with Tilemaker as the compatibility target: retain exact assembly for valid geometry, close and repair broken area boundaries as a fallback, and continue past unrecoverable individual features. Keep an optional strict validation mode and record repairs, added closing edges and omissions in geometry reports.
- Use the bundled multilingual fallback fonts for raster-map annotation packages, so extended Latin and other supported scripts in OSM names do not abort map publication.
- Assemble complete OSM multipolygon rings by geometric containment instead of trusting member roles. Incorrect inner/outer roles no longer block recoverable areas, and islands inside holes remain visible. PNG and TMAP exports record role corrections separately from repaired or omitted geometry; incomplete boundaries and missing references still fail in strict mode.
- Added offline real-data regressions for Étang du Bois d'Amour (relation 7815642 v4) and Forêt de Loudéac (relation 6730991 v8/v9), covering ordinary v8 repair, strict-mode rejection of the broken v8 boundary, and preservation of v9's five shells and fifteen holes.

## [0.1.0-alpha] - 2026-12-10

### Added

- File-wide Raw or lossless LZ4 map storage, exposed in the map builder and production plans. Unique raster payloads are compressed directly during staging, including incompressible tiles; there is no per-tile raw fallback. Existing raw maps remain readable.
- `TmapTool repack input.tmap output.tmap Raw|Lz4` converts verified maps without re-rendering sources, retaining search, annotations, shared payloads and font references. Corruption, cancellation and output-budget failures do not publish partial files.
- Desktop release packages include the matching, SHA-256-verified TMAP 0.3.0 SDK source/tools under `share/tmap`, plus the map CLI and storage guide. The navigation builder can discover this existing installation layout automatically. Linux ARM64 packages are available alongside Windows/Linux/macOS x64.

- Unified native TMAP 2.0 production: each selected raster style shares its regional file with search, POIs, graph, numeric elevation and vector contours. Shared SD output roots publish files directly under `maps/tmap/osm`, `terrain` and `satellite`, with content-addressed fonts in their installation directory.
- Overview DEM-pyramid production with automatic Terrarium tile acquisition, validated cache entries, source hashes, explicit sample/download/disk budgets and memory-mapped processing. Display zoom selects a decimated grid; analysis uses the finest available DEM.
- Full outdoor-page validation in the CLI verifier, including pages omitted by sampled previews; regression coverage for corruption outside the preview, atomic publication, stale replacement identities and terrain shading.

### Changed

- Generated raster filenames include each style's actual zoom range, such as `london-osm-z13-17.tmap` and `london-terrain-z16.tmap`. Earlier Center filenames can be upgraded from stored descriptors without rewriting data or overwriting another map.
- Raster export now produces the native v2 display extension in per-style SD subdirectories. Internal combined production data is separated by the exporter, retaining outdoor sections in every city/style file. Production reports, previews and working databases are kept outside the final SD output tree.
- Terrain shading reuses a bounded height halo and pooled host storage instead of repeatedly sampling the same elevations for every gradient.
- Compressed maps require TMAP SDK 0.3.0 and a compatible consumer; SDK 0.2.0 still reads the existing raw maps. Older firmware does not acquire compressed-map support by copying a new map onto its card.

## [0.0.6-alpha] - 2026-10-15

### Added

- Desktop outdoor-map builder for hiking/cycling navigation graphs, elevation and height-tagged contour vectors using the independent TMAP SDK. Includes source selection, preflight validation, cancellation, retry and output summaries.
- Finished outdoor-v2 map preview with pan/zoom, road and contour layers, bounded reads and explicit sampling limits. Numeric elevation profiles between supplied coordinates show distance, elevation, ascent/descent and coverage.
- Center regional production CLI with automatic multi-tile HGT download, cache validation, mosaicking, numeric elevation resampling, contour extraction and source/hash provenance. Configurable limits reject oversized DEMs and contour jobs before publication.
- Regional Shortbread overview production for selected administrative polygons. Desktop release archives now also include the TmapTool CLI and regional preparation scripts.
- Regional preparation, geometry, navigation, preview, profile and localized desktop workflow regression tests; documented real London/Kunming production and SDK resource measurements.

### Changed

- Navigation production stages work before publishing, preserves existing outputs and supports an explicit conservative policy for conditional access features. Optional ALT landmarks support lower routing search-storage budgets.
- Documented GUI/CLI capability boundaries: automatic multi-tile elevation acquisition is a CLI workflow; the desktop HGT picker imports one tile per job. Python, regional Python dependencies and independent SDK producer tools remain explicit external requirements.
- Documented that terrain raster shading is separate from numeric elevation and dynamically displayed contour vectors. Generated outdoor-v2 data requires compatible device software; this release does not add device navigation UI.

### Fixed

- Added an explicit, reported opt-in for complete degenerate area relations without an outer polygon, allowing affected regional PBF exports while continuing to reject missing members and incomplete rings.
- Validated truncated elevation downloads and shared tile seams; invalid source data and failed production jobs do not publish a finished map.

## [0.0.5-alpha] - 2026-10-10

### Added

- TMAP export for OSM, text-free terrain and satellite maps, with independent zoom ranges and categorized SD-card output folders.
- Offline POI search indexes, display annotations and administrative hierarchy inside OSM packages, with matching LVGL font subsets generated from names, aliases and administrative paths.
- Local text-free terrain rendering from Tilezen Terrarium elevation data, and main-map preview of registered TMAP pixels and annotations.

### Changed

- Regional and zoom-specific indexed packages replace large collections of individual tile files. Native pixel output lets supported Trail Mate firmware read map data directly without PNG decoding.
- POI text remains separate from map pixels, while indexed display and search data replaces separate POI JSON files. Generated fonts are exported to `trailmate/packs/fonts` beside `maps/tmap` for SD installation.

## [0.0.4-alpha] - 2026-09-15

### Added

- Added local map rendering from regional OpenStreetMap `.osm.pbf` data, producing 256×256 PNG tiles in the Trail Mate SD-card layout without relying on third-party rendered basemaps.
- Added full-zoom text-free map packs with separate road, place, and facility annotations. Road annotations include simplified tile-local geometry so names can be placed on visible road segments.
- Added outdoor and urban annotation presets, with independent enable switches and zoom ranges for place names, road names, and points of interest in map-pack and offline-cache dialogs.
- Added automatic LVGL font-subset generation for exported annotation names, including font manifests, coverage ranges, and the bundled Noto font license. Required font resources are exported alongside the map for copying to an SD card.
- Added a local map-style preview showing text-free geometry and annotations with transparent text backgrounds and no white halo.

### Changed

- New map-pack configurations use unified dynamic annotations. Existing configurations retain their legacy POI and hybrid raster-label settings until explicitly changed.
- Saved map regions and resumed exports preserve annotation presets and all three annotation groups' settings. Disabling facility POIs no longer disables road or place annotations in the unified mode.
- Unified annotation packs use version 3 of the annotation manifest; legacy POI packs remain supported by the export workflow. Devices need firmware that supports the version 3 format to display the new annotations.
- Map exports stage their output before replacing the destination map and retain the previous map directory for recovery. Content-addressed font packages preserve unrelated font and language resources.

### Fixed

- Fixed local PBF exports failing on valid multipolygon boundaries with shared inner-ring edges or retraced segments. Invalid relations with complete known bounds outside the requested area are reported without blocking the export; missing members and relevant invalid geometry still fail validation.
- Fixed stale POI index levels surviving a legacy POI re-export after their zoom levels were disabled.
- Fixed the map-pack export action preparing online basemap tiles when unified local annotations were enabled but the legacy POI switch was off.

## [0.0.3-alpha] - 2026-07-04

- Added map export by administrative area.

## [0.0.2-alpha] - 2026-04-23

### Added

- Added configurable minimum and maximum zoom levels to offline cache setup and persisted the range with saved cache regions.
- Added live offline-cache status text to the saved regions dialog so auto-retry activity is visible while a cache job is running.
- Added a SQLite regression test to verify saved cache regions preserve their configured zoom range.

### Changed

- Updated saved-region cache execution, cache-health inspection, and export flows to honor the configured zoom range instead of always processing the full 0-18 range.
- Improved offline-cache completion messaging to distinguish fully complete runs from partial runs that still have unrecoverable tile failures.

### Fixed

- Fixed low-contrast text in the offline cache configuration dialog by making checkbox and hint text render consistently against the dark theme background.
- Fixed offline cache jobs stopping too early on unstable networks by automatically retrying failed tile batches within the same run before asking the operator to continue manually.

## [0.0.1-alpha] - 2026-04-19

### Added

- Initial alpha release.

[Unreleased]: https://github.com/vicliu624/trail-mate-center/compare/v0.1.0-alpha...HEAD
[0.1.0-alpha]: https://github.com/vicliu624/trail-mate-center/compare/v0.0.6-alpha...v0.1.0-alpha
[0.0.6-alpha]: https://github.com/vicliu624/trail-mate-center/compare/v0.0.5-alpha...v0.0.6-alpha
[0.0.5-alpha]: https://github.com/vicliu624/trail-mate-center/compare/v0.0.4-alpha...v0.0.5-alpha
[0.0.4-alpha]: https://github.com/vicliu624/trail-mate-center/compare/v0.0.3-alpha...v0.0.4-alpha
[0.0.3-alpha]: https://github.com/vicliu624/trail-mate-center/compare/v0.0.2-alpha...v0.0.3-alpha
[0.0.2-alpha]: https://github.com/vicliu624/trail-mate-center/compare/v0.0.1-alpha...v0.0.2-alpha
[0.0.1-alpha]: https://github.com/vicliu624/trail-mate-center/releases/tag/v0.0.1-alpha
