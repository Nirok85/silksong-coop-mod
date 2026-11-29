# Co-op wire protocol v13

Mod 4.0.2 uses v13. Published mod v4.0.0 and v4.0.1 builds use [v12](protocol-v12.md). UDP handshake and Steam datagram framing require the same revision on all peers. The session-key domain is `SilksongCoop-Session-v13`. The application header and all packet layouts except `WorldEvent` retain their v12 encoding. No save-format migration is required.

## World events

`WorldEventPacket` appends the UTF-8 `OriginScene` string after `OriginPeerId`. It must be nonempty and at most 256 characters and 400 bytes. Replay preserves the original scene, including when the host has moved elsewhere. Apply the event only in that scene. A unique position match can resolve a changed object path within the origin scene. Record the revision only after application succeeds.

## Fragments and inventory

Reliable ordered `ItemUnlockSync` messages on the Currency channel use `KeyItem` IDs `heartFragment:<hex64>` and `silkFragment:<hex64>` for identified acquisitions. A source yields one credit per fragment. Installed game bindings observe positive writes from the counter APIs and serialized integer operations. Shop purchases supply the shop item identity. World pickups use their persistent identity when available and the owning scene object as a fallback. PlayMaker can supply the object and action that wrote the counter.

`heartFragmentBase:<units>` and `silkFragmentBase:<units>` carry total earned progress, including acquisitions with IDs. The merged total is the greatest of the local total, the reported total and the number of distinct known IDs. An incoming ID can therefore identify an existing unit without increasing the total. Progress only counted in an older save may overlap with other progress. The merge can credit distinct old finds separately only when the reported totals or IDs establish that they are distinct.

The game serializes acquisition keys and earned maxima with the save slot's scene data. Older saves start with their existing counters and no acquisition keys. Mask upgrades require four pieces. Silk upgrades require two parts.

Initial inventory tracks accepted sends per target peer. A transport refusal leaves that peer's items eligible for retry. Quest catch-up replays the authored changes of the loaded save and reconciles changes since the last observation after reconnect.

## Lifecycle and checkpoints

Death transitions queue per recipient on the reliable ordered Death channel. The sender retries a refused transition before sending a newer one to that recipient. A refused handshake snapshot is rebuilt from the current life state for its next attempt.

An unsent bench checkpoint is replaced by the latest checkpoint for that recipient. Catch-up queues a `CatchUpComplete` marker on each reliable ordered channel, Currency and Death, after queuing the initial inventory, wallet bootstrap, lifecycle snapshot and any pending checkpoint. Readiness requires both markers for the current save. The receiver handles the lifecycle and checkpoint packets ahead of the Death marker. A checkpoint for another scene is kept pending until its marker is available in the active scene. Quest and world replay proceed independently.
