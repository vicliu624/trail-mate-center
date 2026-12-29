# Multi-device USB workspace

Use **Devices** to open additional Trail Mate serial ports. Refresh the list, choose a port and connect. Existing connections remain active as you switch the selected device. Disconnect the selected device to close that endpoint and drain its history writer. The normal dashboard remains the primary device workspace.

Each additional connection owns a transport, a HostLink client, request correlation and event stores, radio observations, a map, and the supported native management tools. The primary connection, firmware tools and APRS-Weave exclude reserved ports. A transport error requires removing the old entry and adding the device again. This prevents a replacement device on the same port from inheriting the old session.

## Advanced tools

Choose a connected secondary device, then **Advanced tools**. The authorization
applies only to that exact session. Selecting a different secondary device,
disconnecting or opening another shared tool invalidates the old grant. The
primary and secondary devices share one loopback listener. Each still owns an
independent USB transport. Use the native identity controls in this tab for
the selected device. Reconnect after restoring an identity.

## Local history

The primary workspace retains its existing Center database for compatibility. Additional devices use separate SQLite files under the Center application data directory in devices. Center verifies the author, reads the operation store UUID from chat capabilities, and proves the author again before attaching a database. The database key is SHA-256 over the verified public key followed by the store UUID. Moving a device to a different port preserves its local observations. A different store, even with the same author, produces a separate database. Rotating the author or clearing the chat operation store starts a new local history. The UUID is a correlation value, not a credential.

A device without both signals remains in memory for that connection. Local histories include messages, node information and positions observed by Center. The recent display retains 500 messages and initially loads the most recent 1,000 map positions. Local SQLite files may include personal messages and locations. Keep them private. They are separate from the on-demand read-only firmware history.

## Device records

Expand the device directory in the chat view. Sync the active radio directory, search labels or full IDs, filter contacts and select an available location for the map. Choose a conversation to read 32 messages at a time, newest first. Reading does not mark a conversation read. If the radio context changes, refresh the directory. Firmware without operations 115–117 cannot provide this data. The client does not issue those queries to a legacy device or infer that a missing operation means an empty history.

**Read Team history** separately loads the active Team log on firmware advertising operation 118. This requires active membership, a matching security round and the Team snapshot on SD. The view shows newest entries first, including text, locations and past commands. Select a location or command to display its coordinates on this device's map. No command is executed or retransmitted. Closing the Team view clears these records from the displayed list.
