# Firmware updates and APRS-Weave

## Firmware update

Open **Device tools** and expand **Firmware update · ESP32**. Center checks the latest stable GitHub release of vicliu624/trail-mate. It lists known board targets with a merged webflash image and a published SHA-256 digest. The download stays in memory. Center checks the expected GitHub URL, size, digest, ESP headers and partition layout. This is a release integrity check. It does not establish the hardware variant or authenticate the publisher independently of GitHub.

1. Back up device and radio identities, settings and important files. Compare the displayed firmware label with the selected release. Some builds report a generic model and dev version. Select the exact board, display and radio variant manually.
2. Install esptool 5.x on PATH. After download verification, use the explicit ROM transition on a connected device that advertises operation 10. Center releases the application port after the acknowledgement. If unavailable, disconnect the application port and enter ROM mode using the board controls. If the acknowledgement is lost, inspect the device before retrying.
3. Refresh ROM ports, select the correct port and read the MAC. A known application USB MAC must match. Without a usable USB serial, check the displayed ROM MAC against the intended hardware. Chip detection alone cannot distinguish boards using the same processor.
4. Confirm the exact board and MAC string and acknowledge the data-loss warning. Center reads the MAC again, then uses esptool to write two ranges. It skips NVS at 0x9000 through 0xDFFF and skips the first two reserved sectors on ESP32-P4. The bootloader, partition table, OTA metadata and application are replaced. A changed partition layout or new firmware can still affect stored data.
5. Keep power and USB stable. Center waits for the tool exit and both verification messages. After reset, reconnect and check the installed application. If a write or verification fails, inspect the device state before retrying. Release the reservation when finished.

The firmware workflow does not start a PlatformIO build. Tests use simulated serial and esptool responses. Physical acceptance requires designated hardware and an explicit write decision.

## APRS-Weave

The APRS-Weave tab supports the current companion USB status and screenshot commands. Select a separate port and query the companion at 115200 with RTS and DTR disabled. The selected port is excluded from HostLink auto-connect. A screenshot uses WVSCREEN, expects a 320 by 240 little-endian RGB565 image and requires the matching CRC32 and completion marker. Images may show private device information. Center does not save screenshots automatically.

Import a copy of weave-packets.bin to inspect up to 1,000 local WVK1 records. The reader checks framing, CRC, sequence, record order, origin, lengths and padding. RF and Internet origins remain distinct. The viewer reads the stored TNC2 representation. It does not validate the optional AX.25 frame against that representation. Only supported uncompressed coordinates are offered for map placement.

Center RX and TX show Center's own APRS-IS connection when enabled. The server must verify the configured callsign before writes. A receive-only passcode stays read-only. Imported records are never queued for transmission.

On compatible companion firmware, start **Live** to monitor newly logged RF and Internet records. The eight-record queue reports overflow. Stop monitoring before requesting a screenshot or offering a draft. A lost connection expires the subscription after five seconds. Use the packet log for older records.

Select the companion port, enter a callsign and 1–67 printable ASCII characters excluding |, ~ and {, then confirm the draft offer. On the companion open **Messages → New** within two minutes. Choose **Discard** or **Edit draft**. Sending requires a separate action on the companion. A pending receipt confirms temporary storage only. If the reply is lost, inspect the companion before retrying. Center does not operate PTT or change companion network settings.
