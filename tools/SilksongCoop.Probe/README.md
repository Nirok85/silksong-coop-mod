# SilksongCoop.Probe

Headless UDP client used to verify a real game host without a second player.

It performs the UDP transport handshake, counts received packet types and sends
a `VitalsSync` packet (7/9 HP, 9/9 silk) once per second while connected.
`CONNECTED` reports transport connection. Peer Ready requires the in-game
catch-up exchange described in [protocol v15](../../docs/protocol-v15.md).

## Usage

1. Start the game, load a save and open the co-op menu (F10). Before first hosting, confirm that you checked your save backup.
2. Select **Host** → **HOST UDP (Room Code)**, or **СОЗДАТЬ КОМНАТУ UDP** in Russian.
3. Copy the room code from the toast or the status tab.
4. Run:

```powershell
dotnet run --project tools/SilksongCoop.Probe -c Release -- "SK-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX" 20 1.0.30000
```

The second argument is the duration in seconds (5–300, default 20). Set the
third argument to the host's game version as reported in its compatibility log.

Expected output on a healthy host:

```text
CONNECTED peer=1 name=Host
SENT_VITALS hp=7/9 silk=9/9 tick=1
...
FINAL connected=True rtt=16 loss=0
```

The exit code is `0` when the probe is still connected at the end and the
transport accepted at least one vitals send, or `1` otherwise. `SENT_VITALS`
reports local transport acceptance. The target and room code are omitted from
the output. The game can send different packet types depending on its readiness.

A direct `IP:port` target works only when the host did not require a room code.
The probe does not simulate movement, combat, death or scene transitions; those
still need a real second game client.
