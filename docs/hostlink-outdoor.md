# Native USB tracks, routes and cache drafts

Connect a management-capable device and open **Outdoor data**. The track and draft workspaces share the existing Center USB session. Device commands require the corresponding advertised operations.

## Device recordings

Refresh the list and stop any active recording before downloading. Center requests a sealed copy, checks chunk offsets, file size, format and SHA-256, then releases the snapshot. A failed release can be retried. Files are limited to 8 MiB and the snapshot filename to 117 UTF-8 bytes. **Export original** saves the verified bytes without converting them.

**Show on map** displays the recording on the dashboard offline route layer. The geometry reader supports KML LineString and gx:Track, GPX tracks and routes, two device CSV headers and TRK1/TMTRK1 binaries. The preview uses longitude and latitude only. Individual segments remain separate and require at least two points. Center limits the preview to 100,000 points and 32 segments. The dashboard keeps the last 32 route segments, so importing more can evict older overlays.

## Route installation

### Editing and local signatures

Expand **Edit, sign and publish a route**. Enter longitude and latitude in decimal degrees separated by a comma. Use a blank line between segments. Alternatively copy the lines from a downloaded recording or selected KML. The editor creates a new V1 line-only route. It does not modify the original recording. Keep the original file for altitude, timestamps, styles, markers and attachments. More complex edits and successor revisions remain available in the bundled Tracks tool.

Check the line geometry on the map, review the title, description, distance and file digest, and explicitly authorize local signing. The native client retains the route and the signing identifiers under TrailMateCenter/signed-routes. This folder contains unencrypted location data. Keep it private. An interrupted signing attempt must reuse the original bytes and identifiers. Reload the last signing task to resume. A successful operation 96 is verified against the device public key, object identifier and revision hash. **Export signed ZIP** writes a package compatible with the website. Local signing does not send the route to a directory.

Publishing is a separate decision. Select a device-verified directory, inspect the signed revision and explicitly confirm publication. Only the reviewed signed version will be sent. Operation 83 admission alone does not confirm network publication. Use the original job binding to check status or request cancellation. An unknown submission cannot be replaced by a new submission. Stopping a task does not retract content already received by a directory.

### Signed ZIP installation

Under **Install a route**, open a Trail Mate signed ZIP. Center verifies the original author signature, object, revision, KML digest, inventory and attachment index before allowing installation. V1 KML packages and V2 packages with indexed resources are supported. Required resources must be included, and missing optional items are listed. Only stored ZIPs up to 65 MiB are accepted. No URL from an attachment reference is fetched. The desktop can preview supported line geometry. The device applies its own KML and storage validation.

Keep the original ZIP if an upload pauses. The checkpoint under TrailMateCenter/track-packages retains the local actor and upload identifiers. Select the same file to resume. After submission, check the installation using operation 101 before retrying. This requests a fresh proof from the device. Installing a signed version never signs it as the local author.

### Plain KML

Select a local KML containing line geometry. Check the filename and point count, then explicitly enable installation. The device validates the uploaded file and decides whether it can be installed. The receipt must match the transfer ID, byte count, digest and derived route path. An installation does not publish the route.

Center stores a checkpoint under the current author's fingerprint in the local application data directory under TrailMateCenter/route-installs. It contains the binding and status, not the KML. Keep the original KML. A paused upload can resume with the same file if the device accepts the matching transfer. **Discard temporary upload** requests cleanup only for that exact incomplete upload. After an uncertain installation, use **Check installation status**. Center will not automatically repeat an installation whose result is unknown.

## Geocaching drafts

Refresh the catalog to verify the device author and load draft summaries. Read a draft or create a new one. Coordinates accept up to seven fractional digits. Use **Use map center** to copy the center of the corresponding device map, or leave both coordinates empty for a draft. Edit state, difficulty, terrain, container, name, description and hint. Saving is separate from publishing. Discarding local edits never deletes the device record. A pending save can be retried unchanged in the same workspace. If its outcome is unknown, refresh and inspect the device before creating another draft.

## Publishing through a device directory

After saving, refresh and read the committed draft. It must belong to the verified device author or be unassigned, and include a name and coordinates. Find a verified directory on the device, select it and review the preparation. This step checks the directory identity, epoch, draft generation, author, revision and content digest. If the location or directory is incorrect, do not confirm. Editing the draft invalidates the review.

**Sign and publish** sends the selected contents, including location, description and hint, to the chosen directory through the device. This can make them public. Center records the operation ID before submission. Check the last publication to distinguish local admission, waiting and confirmed outcomes. After a disconnect, use the same author to query the retained operation. Do not infer failure from a missing reply. Stopping a task does not retract a published record. The checkpoint in TrailMateCenter/cache-publications retains identifiers and status only.

The desktop workflow uses the device's directory connection. The browser's separate computer-network publication mode remains available in the bundled tools.

## Map editor

Open the map from the route workspace. Click to add vertices, drag to adjust them and use split or join to edit segments. Undo and redo apply to the open sketch. The grid remains visible without offline tiles. Apply returns the edited geometry to the current device workspace and clears signature confirmation. Close without applying to abandon the sketch. Changing devices invalidates an open sketch. Applying does not install or publish the route.

## Acceptance

Run DeviceTrackTests, RouteInstallerTests, TrackPackageTests, TrackPublisherTests, CacheDraftTests and CachePublicationTests. The signed ZIP fixtures come from scripts/track_package_fixtures.mjs. Set TRAILMATE_TRACK_DIR to the full .scratch directory during TrackPublisherTests and run node scripts/check_signed_route.mjs to verify the resulting ZIP in the sibling website implementation.

For hardware acceptance, compare an exported file against a known recording, inspect map placement, cancel a snapshot and check cleanup, resume a paused route upload, reconnect and query its receipt, and verify a disposable draft on the device. Only perform write tests with a designated test device and test data.
