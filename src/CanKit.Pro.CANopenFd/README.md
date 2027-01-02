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
- USDO of clause 8.5 in both roles, for the expedited and the segmented transfers in unicast
  and the expedited transfers in broadcast.
  As USDO server the device answers uploads from and downloads to its object dictionary
  (`ObjectDictionary`, which the application fills), and aborts what it cannot carry out with the abort code that names the
  reason. As USDO client it reads and writes a data element of another device
  (`UsdoUploadAsync`, `UsdoDownloadAsync`), several transfers at once if need be, each under its
  own session-ID and with a response time-out.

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

```csharp
node.ObjectDictionary.AddU32(0x2000, 0x01, 0x12345678);       // what the USDO server reads and writes

UsdoData read = await node.UsdoUploadAsync(nodeId: 0x0B, index: 0x1018, subIndex: 0x01);
Console.WriteLine($"{read.DataType}: {Convert.ToHexString(read.Data.Span)}");

try
{
    await node.UsdoDownloadAsync(0x0B, 0x2000, 0x01, new byte[] { 0x2A }, OdDataType.Unsigned8,
        timeout: TimeSpan.FromMilliseconds(200));
}
catch (UsdoAbortException aborted)                            // by the server, or by this client
{
    Console.WriteLine($"{aborted.Code} ({(byte)aborted.Code:X2}h), by the server: {aborted.ByServer}");
}
catch (TimeoutException) { /* no response within the time-out */ }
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

The USDO server verifies a download as §8.5.2.3.3 asks: a data type the client indicates has to
be the one of the data element (abort 36h), and for a data type of fixed length the size has to
be its length (abort 15h, which is what CiA 1310-1 expects). USDO exists in pre-operational and
operational only (§5.4.5): in stopped the server answers nothing and the client requests
nothing, and a transfer that waits ends when the device leaves these states. The client's
time-out counts from when the request was on the bus; a response that comes later is ignored,
and nothing is sent for it (§8.5.3.1 allows that and two kinds of abort). A transfer the
application gives up is not aborted on the bus either: an expedited transfer is over for the
server with its response.

More than 56 bytes go by the segmented protocols (§8.5.3.3.6, §8.5.3.3.7), 60 bytes to a
segment. `UsdoUploadAsync` and `UsdoDownloadAsync` choose the protocol by themselves; each
request of a transfer has the response time-out for itself, and a segmented transfer the
client gives up or that times out it aborts towards the server (10h, 12h), which would hold it
otherwise. The server:

- refuses whoever accesses a sub-index that a segmented transfer accesses at the moment (20h),
  and that transfer goes on. Table 31 describes the code so; CiA 1310-1 asks for the opposite
  in CT_1.3.14, CT_1.3.20 and CT_1.3.23, which the device therefore does not pass by their
  letter;
- ends a transfer with 21h when its client begins another under the same session-ID, and then
  serves the new request;
- aborts a transfer whose next part does not come within `UsdoServerTimeout` (12h, 5 s by
  default). CiA 1301 asks for that time-out with the bulk transfer only;
- serves `MaxUsdoServerTransfers` segmented transfers at once (16 by default, then 70h) and
  takes up to `MaxUsdoTransferBytes` per transfer (1 MiB by default, then 16h), which also
  bounds an upload the device requests as client.

A request to all servers (`UsdoUploadAllAsync`, `UsdoDownloadAllAsync`) is the expedited
transfer addressed to 00h. Each server answers for itself, and a client cannot know how many
there are (§8.5.2.1.3), so the call always takes the whole response time-out and then hands
over one answer per server: the data, the confirmation, or the abort code. As server the device
answers such a request like the one in unicast; a value of more than 56 bytes it does not
upload in broadcast (abort 60h), since the broadcast has the expedited transfer only.

Any device can request the NMT service. Whether it is the NMT manager of its network is not
decided by the device yet: NMT startup (1F80h) comes with the communication objects.

## What is not there yet

Of USDO the bulk transfers and the remote access. EMCY, SYNC, TIME, PDO, the objects of clause 9, the error behaviour of
clause 9.6.33, LSS FD (CiA 1305) and device descriptions (CiA 1311-1). The object dictionary is
there and empty: the device puts no object of its own into it yet, so the heartbeat times are
still options and calls and not the objects 1016h and 1017h.

## Conformance

Every slice comes with a register of the replay contract, written from the specification:
`cia1301.nmt.server`, `cia1301.nmt.manager`, `cia1301.heartbeat.producer`,
`cia1301.heartbeat.consumer`, `cia1301.usdo.server` and `cia1301.usdo.client` so far. See `docs/testing/specification-coverage.md`.
