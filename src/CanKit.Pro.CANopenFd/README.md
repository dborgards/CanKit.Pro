# CanKit.Pro.CANopenFd

CANopen FD on CanKit.Pro, after CiA 1301 v1.1.0.

**Under construction and not published.** The package is built slice by slice in `main` and is
packed only when the scope agreed in [#788](https://github.com/dborgards/CanKit.Pro/issues/788)
stands. Until then its API can change with every pull request.

## What is there

- `CanOpenFd.OpenNode` opens an `ICanOpenFdNode`: a CANopen FD device on a CAN FD bus. It runs
  the NMT state machine of clause 5.4.3, sends its boot-up message, obeys the NMT service as an
  NMT server, and can request it as an NMT manager (`SendNmtCommandAsync`), with a local service
  for its own state (`ApplyNmtCommandAsync`). `StartAsync` switches it on and ends when it is in
  pre-operational.

Everything it sends is a CAN FD frame in base format; classical frames are neither sent nor
taken (clause 7.2).

```csharp
using var node = CanOpenFd.OpenNode(service, nodeId: 0x0A);   // or on an ICanBus of its own
node.NmtStateChanged += (_, state) => Console.WriteLine(state);
await node.StartAsync();                        // boot-up message, then pre-operational

await node.SendNmtCommandAsync(NmtCommand.Start);             // the NMT service on the bus: all devices
await node.SendNmtCommandAsync(NmtCommand.Stop, nodeId: 0x0B);
await node.ApplyNmtCommandAsync(NmtCommand.Start);            // the local service: this device, nothing sent
```

`SendNmtCommandAsync` only sends. The device carries out what it receives, and on a bus whose
adapter hands back what the host sends that includes its own request for all devices: once,
through the bus, like every other device. On a bus that hands nothing back the application
controls the device's own state by `ApplyNmtCommandAsync` (§8.2.2.1 leaves that to a local
service). Requests are sent one at a time, in the order they were made.

Several devices can share one bus service, as with the classical node: what one sends reaches
the others where the adapter hands back what the host sends.

Any device can request the NMT service. Whether it is the NMT manager of its network is not
decided by the device yet: NMT startup (1F80h) comes with the object dictionary.

## What is not there yet

Heartbeat, USDO, EMCY, SYNC, TIME, PDO, the object dictionary of clause 9, LSS FD (CiA 1305) and
device descriptions (CiA 1311-1).

## Conformance

Every slice comes with a register of the replay contract, written from the specification:
`cia1301.nmt` for this one. See `docs/testing/specification-coverage.md`.
