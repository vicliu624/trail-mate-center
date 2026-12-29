# HostLink identity operations in Center

Use a trusted USB connection. The device returns private material over USB during export and receives it during restore. The archive password protects the file. It does not encrypt the serial transport. Center excludes management frames from its normal raw frame log. Avoid other serial capture software while working with identities.

## Backup and restore

1. Connect in Center and open **Device tools**. Choose the author identity, MeshCore or Meshtastic.
2. Verify the connected identity. Compare the displayed fingerprint or radio public key with your records.
3. To back up the selected identity, enter and repeat a password with at least 12 characters, explicitly allow export and save the file. Keep the password separately.
4. To review a file, enter its password and choose **Preview backup**. Compare the current identity and generation with the backup. The preview keeps encrypted bytes and public metadata only.
5. Restoring replaces the selected identity. Only proceed if you intend to do that. Enter the password again, acknowledge the replacement and choose **Restore selected identity**. A fresh proof and target check precede submission.
6. After a reboot, reconnect, select the same identity type and verify it again. Center compares the active identity with its saved public expectation. A restore acknowledgement alone cannot establish that the identity became active. If the response was lost, verify before considering a new operation.

The author archive uses TMIDENC1 (.tmid). Arduino expanded keys and Reticulum seed keys use distinct payload formats. Seed restore requires device support for operation 6. Radio archives use TMRFENC1 (.tmrf) with separate MeshCore and Meshtastic kinds. Radio state is tied to the current author and radio generation. Public restore expectations are kept under the local application data directory in TrailMateCenter/restore-checks.

## Cross-implementation checks

The sibling firmware checkout must have its pinned site dependencies installed. Run these commands from the Center root in PowerShell. Use a disposable test directory. The scripts generate temporary signing identities and dummy private data only.

```powershell
New-Item -ItemType Directory -Force .scratch
node scripts/check_identity_interop.mjs
$env:TRAILMATE_TEST_IDENTITY_DIR = (Resolve-Path .scratch).Path
dotnet test tests/TrailMateCenter.Tests -c Release --filter FullyQualifiedName~AuthorBackupTests
node scripts/check_identity_interop.mjs ../trail-mate/site verify
Remove-Item Env:TRAILMATE_TEST_IDENTITY_DIR
```

The site writes four fixtures for Center to authenticate and preview. The tests write four different archives from the simulated device for the website to authenticate and decrypt. These checks cover archive interoperability. They do not exercise device storage, physical USB or reboot behaviour.
