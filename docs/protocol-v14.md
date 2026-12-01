# Co-op wire protocol v14

Historical specification for the 4.0.3 beta releases. See [protocol v15](protocol-v15.md) for the current beta.

Mod 4.0.3 uses v14 and the session-key domain `SilksongCoop-Session-v14`. UDP and Steam require all peers to use the same revision. This revision adds World to the catch-up barrier from [v13](protocol-v13.md). The marker payload and save format are unchanged.

## UDP room codes

Hosting and joining require a port from 1 through 65535. The room-code codec
can round-trip port 0, but the join parser rejects any recognized room code with
that port, including codes without the `SK-` prefix or hyphens.
Use `hostname:port` for a direct connection by hostname. A bare hostname can
match the legacy eight-character room-code format and be rejected.

## Initial catch-up

The sender queues an ordered `CatchUpComplete` marker on each of Currency, Death and World. The marker carries the recipient's `PeerReady` save-instance token. The receiver requires all three markers for that token and completion of its own initial sends before showing peer readiness.

- Currency follows the initial inventory and wallet bootstrap.
- Death follows the lifecycle snapshot and any queued bench checkpoint.
- World follows accepted quest replay batches and the host's world-event and persistent-state replay for that peer. A refused send keeps that peer's marker pending.

A receiver can retain a checkpoint or world event for an unloaded scene. It applies the pending state once the required scene and object become available.

During save loading, the router retains up to 4096 packets or 4 MiB of
payload. It processes up to 32 queued packets per frame within its time
budget and keeps FIFO order for gameplay packets. See [reconnect and
resync](reconnect-and-resync.md) for per-peer retry and timeout behavior.
