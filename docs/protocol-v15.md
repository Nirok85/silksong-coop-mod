# Co-op wire protocol v15

Mod 4.0.4 uses wire protocol v15 and the session-key domain `SilksongCoop-Session-v15`. Use the same mod release on every client. UDP and Steam compare the wire revision and Unity `Application.version`. Steam lobby entry also compares the advertised mod version. Steam Build ID is recorded for diagnostics.

`PeerReady` appends one byte after the save-instance GUID. Bit 0 opts into currency and currency pickups, bit 1 opts into inventory and permanent upgrades, and bit 2 opts into supported quest flags. The default mask is zero. Peers must agree on the mask before the sender begins catch-up. The World channel sends a copy of `PeerReady` before quest batches when quest sharing is enabled, so cross-channel delivery cannot reorder consent and quest state. Unknown bits and trailing bytes are rejected.

The three ordered Currency, Death and World completion markers from [v14](protocol-v14.md) remain. A disabled category has no initial snapshot, retry journal or apply step on that connection. Remote health, silk and needle stats remain available as observations for the HUD and gameplay. Only the inventory option authorizes applying permanent upgrades to the local save. Worlds and checkpoint behavior remain part of co-op gameplay.

Configuration uses `[SaveSharing]`. This new section defaults every category to `false`. A legacy `[Gameplay] SyncQuestFlags` value never authorizes sharing in v15. The first Host or Join requires the player to confirm they checked a backup. The mod stores that confirmation locally and leaves the save files and prior settings in place.

## Update and rollback

Close the game on all clients. Use one matching set of plugin DLLs from the same release. The v15 client rejects older protocol revisions. To roll back, reinstall the same earlier release on every client and restore the matching pre-session backup if needed. The v15 settings do not change sharing behavior in an older release.
