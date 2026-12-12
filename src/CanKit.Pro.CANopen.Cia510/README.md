# CanKit.Pro.CANopen.Cia510

CiA 510 v1.1.1 maps classic CANopen services to eight-byte J1939 parameter groups:

| Service | PGN | Priority | Addressing |
| --- | --- | --- | --- |
| CAM11 SDO client request | 0500h | 7 | Specific destination |
| CAM21 SDO server response | 0600h | 7 | Specific destination |
| CEM emergency | FC68h | 1 | Global |

The mandatory expedited upload/download and abort services are implemented.
Optional segmented and block SDO transfers are not supported; unsupported requests
receive `CommandSpecifierInvalid`, and uploads larger than four bytes receive
`UnsupportedAccess`. J1939 transport protocol is not substituted for SDO segmentation.

```csharp
var dictionary = new ObjectDictionary();
dictionary.AddU16(0x2000, 0, 123);
using var server = new Cia510Server(deviceNode, dictionary);
using var client = new Cia510Client(toolNode);
byte[] value = await client.UploadAsync(serverAddress: 42, index: 0x2000);
await client.DownloadAsync(42, 0x2000, 0, new byte[] { 1, 0 });
await server.SendEmergencyAsync(new EmcyMessage(0, 0x5010, 0x21));
```

Nodes must claim their J1939 addresses first. Servers follow the node's current
address, ignore global/misdirected requests and never acknowledge an incoming
abort. The CANopen SDO and EMCY codecs are reused. The dictionary adapter preserves
write validators and command callbacks; an application can instead implement
`ICia510DataDictionary` to serialize its own parameter model and return precise
SDO aborts.

One client serializes confirmed exchanges and matches both addresses and the
object multiplexer. The default response timeout is one second and is configurable.
The known-width upload overload handles responses without an indicated size while
rejecting an explicitly wrong size. The raw overload returns all four data bytes
when the peer does not specify their count. Cancellation and disposal release pending callers. Use one client for concurrently
accessing the same ECU from one source address: the wire protocol has no transaction
identifier beyond the SDO channel and multiplexer. `EmergencyReceived` reports CEMs;
its `ProducerNodeId` is the J1939 source address, including addresses above 127.

Automatic server send failures raise `BackgroundExceptionOccurred`; explicitly
awaited sends return their failures to the caller. Disposing either service detaches
its subscriptions and cancels its own work without disposing the shared J1939 node.
