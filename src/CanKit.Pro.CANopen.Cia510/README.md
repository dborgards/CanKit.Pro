# CanKit.Pro.CANopen.Cia510

CiA 510 v1.1.1 maps classic CANopen services to eight-byte J1939 parameter groups:

| Service | PGN | Priority | Addressing |
| --- | --- | --- | --- |
| CAM11 SDO client request | 0500h | 7 | Specific destination |
| CAM21 SDO server response | 0600h | 7 | Specific destination |
| CEM emergency | FC68h | 1 | Global |

Expedited, segmented and block SDO upload/download and abort services are implemented
on both the device and tool side. Each SDO frame remains an eight-byte CAM message;
J1939 transport protocol is not substituted for SDO segmentation.

```csharp
var dictionary = new ObjectDictionary();
dictionary.AddU16(0x2000, 0, 123);
using var server = new Cia510Server(deviceNode, dictionary);
using var client = new Cia510Client(toolNode);
byte[] value = await client.UploadAsync(serverAddress: 42, index: 0x2000);
await client.DownloadAsync(42, 0x2000, 0, new byte[] { 1, 0 });
await server.SendEmergencyAsync(new EmcyMessage(0, 0x5010, 0x21));
```

## Transfer selection and bounds

`SdoTransferMode.Auto` downloads one to four bytes expedited, larger values below
`BlockThresholdBytes` segmented, and values at or above that threshold in blocks.
Empty values use a segmented transfer. Auto uploads accept the server's expedited
or segmented response. Select `SdoTransferMode.Block` explicitly for block uploads
or to force block downloads, including small and empty values.

```csharp
var limits = new Cia510Options
{
    Timeout = TimeSpan.FromSeconds(2),
    MaxTransferBytes = 1024 * 1024,
    BlockSize = 127,
    BlockThresholdBytes = 128,
    BlockCrcSupported = true,
    BlockUploadSwitchThreshold = 0,
    MaxBlockRetries = 3,
    MaxConcurrentTransfers = 16,
};
using var server = new Cia510Server(deviceNode, dictionary, limits);
using var client = new Cia510Client(toolNode, timeout: null, options: limits);
await client.DownloadAsync(42, 0x2001, 0, firmware, SdoTransferMode.Block);
byte[] uploaded = await client.UploadAsync(42, 0x2001, 0, SdoTransferMode.Block);
```

Block transfers negotiate CRC-16/XMODEM, acknowledge contiguous segment prefixes,
retry missing suffixes with their original sequence numbers, and accept a new block
size after a fully acknowledged sub-block. A nonzero upload switch threshold allows
the server to choose classic SDO for small values. Lengths may be omitted by a peer;
the assembled value is still bounded and validated, including final padding and CRC.
An invalid frame, length, toggle, sequence or CRC produces the corresponding SDO abort.
There is no silent fallback after a peer rejects block transfer; increase the Auto
download threshold when communicating with a peer that supports only segmented SDO.

Nodes must claim their J1939 addresses first. Servers follow the node's current
address, ignore global/misdirected requests and never acknowledge an incoming
abort. Each source address has an independent bounded transfer with an idle timeout.
Address changes discard transfers tied to the old local address. Downloads commit
once, after the complete value passes length and CRC validation; partial data is
never written. The CANopen SDO and EMCY codecs are reused. The dictionary adapter preserves
write validators and command callbacks; an application can instead implement
`ICia510DataDictionary` to serialize its own parameter model and return precise
SDO aborts. The optional `ICia510DownloadValidator` rejects invalid destinations or
declared lengths at initiation, before buffering payload. Without it, application
validation runs when the completed value is committed.

One client serializes complete transfers and matches both addresses and the
initial/abort object multiplexer. Use one client per local J1939 node. The default
response timeout is one second and is configurable.
The known-width upload overload handles responses without an indicated size while
rejecting an explicitly wrong size. The raw overload returns all four data bytes
when an expedited peer does not specify their count. Cancellation and disposal release
pending callers. The wire protocol has no transaction identifier beyond the SDO channel
and multiplexer. `EmergencyReceived` reports CEMs;
its `ProducerNodeId` is the J1939 source address, including addresses above 127.

Automatic server send failures raise `BackgroundExceptionOccurred`; explicitly
awaited sends return their failures to the caller. Disposing either service detaches
its subscriptions and cancels its own work without disposing the shared J1939 node.
