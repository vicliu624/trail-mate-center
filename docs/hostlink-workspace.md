# Sharing Center's USB connection with the bundled tools

Connect the primary device in Center and open **Device tools**. Check the permission for the next local tool, then open Device, Tracks or Geocaching. Choose **Connect device** in the page. Center keeps its USB port open while the page uses a restricted management channel. Do not start overlapping file or configuration transactions. The device may have only one staging slot.

Opening a new shared tool revokes the previous channel. To end access explicitly, use **End sharing** in Center. Unplugging the device, changing the underlying session, closing Center, or leaving the authorized page also ends access. To switch tools or reload a shared page, launch it from Center again. Disconnecting the simulated port inside the page does not close Center's physical connection. When Center is disconnected, the bundled pages can still use browser Web Serial on a directly selected port.

For an additional device, select **Devices** and open **Advanced tools** on its own tab. The same restrictions apply. Changing the selected secondary device ends the previous secondary grant. A grant opened on the primary device also revokes any secondary grant and vice versa.

## Scope

The listener binds to 127.0.0.1. A launch grants a single WebSocket connection from the local origin. A one-use ticket expires after 60 seconds if unused. The launch URL uses a fragment that the page clears before the main application starts. Do not copy, forward or record the launch URL. Center does not display shared launch URLs. The adapter is injected by scripts/pack_hostlink.py into Center's local copy only.

The workspace answers HELLO from the existing device information. Management exchanges share the physical request queue but preserve the page's own session and request identifiers. The page receives only the operations allowed for its role and currently advertised by firmware. It cannot select the native owner's session ID. Arbitrary serial commands, chat history, identity archive operations and bootloader transitions are unavailable through the shared channel. Configuration fields can include credentials. Only grant the settings tool access when you intend to manage that device. Identity and firmware actions remain available in Center.

The local page has a separate browser storage origin from the public website. External directory access, map tiles and network publication still depend on their own network services.

## Native configuration backup

After reading the device snapshot, expand **Encrypted settings backups**. Export saves the current form, including staged edits and credentials, to a password-protected .tmbak file. Keep the password separately. Import stages compatible fields and displays the source and device fingerprints when available. Review the field list and explicitly apply changes. Device firmware validates the candidate against the original configuration hash. The native importer preserves device-owned version and hidden Bluetooth values in known module records. Future unrecognized module formats remain opaque.

## Meshtastic modules

The native module panel appears for pb-v1 documents. Add an absent optional module to expose its children. Select a field, enter a value and choose **Stage field** before switching fields. Duration fields show the native storage unit. The remote hardware section supports four pin entries. PWM disables edits to output, output duration and active polarity. Review reports changed module paths without disclosing values. Staging a field updates the size and three data chunks together. Only the main configuration save action writes to the device.

Regenerate the descriptor catalog with `node scripts/pack_modules.mjs` against the sibling firmware site. For compatibility testing run `node scripts/check_modules_interop.mjs`, set TRAILMATE_MODULE_DIR to the full .scratch path during ModuleEditorTests and run `node scripts/check_modules_interop.mjs ../trail-mate/site verify`. This verifies three-chunk settings, nested values, negative numbers, repeated pins and retention of unedited fields.

Wi-Fi rows and Reticulum interfaces can be added, moved and removed before committing. Check SSID uniqueness, interface IDs, port combinations and access-control length. The editor preserves device-specific row extensions by matching stable identifiers during backup restore.

For archive compatibility testing, run node scripts/check_settings_interop.mjs, set TRAILMATE_TEST_SETTINGS_DIR to the absolute .scratch directory for the SettingsCollectionTests test run, then run node scripts/check_settings_interop.mjs ../trail-mate/site verify. Only temporary synthetic settings are used.
