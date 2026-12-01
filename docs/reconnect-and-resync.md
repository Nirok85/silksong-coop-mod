# Reconnect and resync

This guide describes the current beta and development builds and [protocol v15](protocol-v15.md). Opt-in save sharing is agreed during `PeerReady`. Disabled categories omit their data from catch-up.

## What works today

- **Transport reconnect.** Auto-reconnect attempts are driven by the plugin; on a
  successful connection `OnPeerConnected` runs a fresh session setup.
- **Session reset on connect.** `EnemySyncController.ResetSession()` clears
  applied-revision bookkeeping, pending (not-yet-loaded) world events and the
  replay queue, so a new session is not rejected by revisions from the old host.
- **World catch-up.** `PumpWorldReplay()` replays the registered world events and
  persistent values in throttled batches to the newly connected peer, preserving
  the original `StateRevision`/`OriginPeerId`.
- **Deferred application.** Events whose objects are not in the loaded scene are
  cached and retried; the applied revision is recorded when the retry succeeds and
  re-checked immediately before applying, so a newer revision applied in the
  meantime is not rolled back by the older cached entry.
- **Reliable-drop recovery.** World and persistent state are replayed in
  bounded batches. Quest sync replays its journal of authored changes. When a
  catch-up batch is refused, that peer resumes at the refused batch.
- **Wallet reconnect.** The sender keeps a journal of unconfirmed currency
  transactions for each peer. On reconnect to the same room with the same
  loaded save, the sender can retry them in order. The receiver deduplicates
  replayed transactions and sends receipts again. A full receipt queue or an
  expired receipt fails the connection so it can recover on reconnect.
- **Save changes.** Leaving or replacing the loaded save ends the co-op session
  and clears its wallet journal, pending reconciliation and inventory snapshot
  transaction IDs. A fresh wallet seed establishes the balance for a new save.
- **Boss-death catch-up.** The host keeps boss death records across scene changes
  (`DeadEnemyRegistry`), and a client that receives a dead-boss snapshot while the
  boss room is unloaded caches it until the scene loads. Ordinary-enemy deaths are
  still dropped on a scene change because those enemies respawn.

## Initial synchronization status

`CatchUpCompletePacket` travels on each of the ordered Currency, Death and
World channels. Each marker follows that channel's initial data and carries the
recipient's save-instance token. "Initial state queued" describes local sends.
The peer reaches Ready after both sides have completed their initial sends and
the local client has received all three matching markers. World objects and
checkpoints can still wait in a receiver's local queue until their scene loads.

The sender retains the original wallet snapshot during retries. The seed has a
20-second deadline. The marker deadline starts at 40 seconds and extends to at
least 20 seconds after the most recent successful world or quest replay batch.
Refused markers retry without restarting inventory or wallet synchronization.
On expiry, the affected Steam peer or the UDP connection fails. Readiness reset
cancels incomplete assemblies and pending sends. Repeated complete wallet
snapshots on the same connection are ignored.

## Replay limits

Connect compares the game version reported by Unity (`Application.version`). The save-instance token scopes catch-up
markers. World recovery replays the registered state, with up to 1024 world
events and 2048 persistent values. Separate bounded queues hold events and
values awaiting an unloaded scene or object. When a registry reaches its cap,
older entries can be evicted.
