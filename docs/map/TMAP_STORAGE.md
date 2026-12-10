# Raster storage modes

The map builder offers **Raw pixels** and **Lossless compression (LZ4)**.
The production plan sets `Tmap.RasterStorage` to `Raw` or `Lz4`; omitted values
retain the compatible Raw default. All raster tiles in one map follow the same
mode, across RGB565 base layers and RGBA contour layers. Compression never
changes pixel values, coverage or zoom levels, and has no per-tile raw fallback.

Convert an existing verified map without rendering its OSM/terrain sources again:

```text
TmapTool repack input.tmap compressed.tmap Lz4
TmapTool verify compressed.tmap
TmapTool repack compressed.tmap restored.tmap Raw
```

The destination must be a new file. Conversion preserves non-raster sections,
search, annotations, shared pixel blocks and font references. Keep the existing
content-addressed fonts with the converted map; conversion does not regenerate
or relocate external resources. The source is never overwritten. Cancellation,
corruption and budget failures do not publish a partial output.

The builder deduplicates native pixels, then encodes each unique payload before
writing its staging stream. Compressed production does not require a complete
raw map intermediate. Compressed output budgets apply to actual encoded bytes.
Source processing, conversion and publication still need working space; raw
preflight numbers are not a promise of compressed size. The result's
`StoredPixelBytes` measures encoded data in compressed mode. Raster deduplication
still precedes compression. Incompressible tiles can expand slightly.

Compression requires the corresponding new SDK; existing firmware is not made
compatible by merely renaming or copying a compressed file. Use an updated
consumer that can skip unsupported maps when sharing a card with raw-only devices.
File-wide encoding and reader workspace details are specified in the SDK's
`docs/RASTER_STORAGE.md`.
