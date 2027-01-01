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
- The heartbeat of clause 8.4 in both roles. As producer the device sends its NMT state every
  producer heartbeat time, on a grid that a late heartbeat does not move, and announces a change
  of its state at once. As consumer it indicates every heartbeat it receives and watches the
  producers it has a consumer heartbeat time for: a producer that falls silent, is heard again
  or indicates another state is a heartbeat event.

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

```csharp
var options = new CanOpenFdNodeOptions
{
    ProducerHeartbeatTime = TimeSpan.FromMilliseconds(100),                                   // 1017h at power-on
    HeartbeatConsumers = new Dictionary<byte, TimeSpan> { [0x0B] = TimeSpan.FromMilliseconds(250) },   // 1016h at power-on
};
using var node = CanOpenFd.OpenNode(service, nodeId: 0x0A, options);
node.HeartbeatReceived += (_, heartbeat) => Console.WriteLine($"{heartbeat.NodeId:X2}h is {heartbeat.State}");
node.HeartbeatEventIndicated += (_, e) => Console.WriteLine($"{e.NodeId:X2}h: {e.Status}, {e.Reason}");
await node.StartAsync();

node.AddHeartbeatConsumer(0x0C, TimeSpan.FromMilliseconds(500));   // at run time, until the next reset
node.StartHeartbeatProducer(TimeSpan.FromMilliseconds(50));
```

The times in the options are the power-on values: the device has them when it is switched on and
again after every reset of the communication or of the node (§5.4.3.2.3.3). What the application
sets at run time holds until then. A watch starts with the first heartbeat of its producer, so a
device that never appears is not reported by it. A time out is indicated once and stands until
the producer is heard again. The device's own NMT state does not react to a heartbeat event yet
(§9.6.33).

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

USDO, EMCY, SYNC, TIME, PDO, the object dictionary of clause 9, the error behaviour of clause
9.6.33, LSS FD (CiA 1305) and device descriptions (CiA 1311-1). Until the object dictionary is
there, the heartbeat times are options and calls and not the objects 1016h and 1017h.

## Conformance

Every slice comes with a register of the replay contract, written from the specification:
`cia1301.nmt.server`, `cia1301.nmt.manager`, `cia1301.heartbeat.producer` and
`cia1301.heartbeat.consumer` so far. See `docs/testing/specification-coverage.md`.
