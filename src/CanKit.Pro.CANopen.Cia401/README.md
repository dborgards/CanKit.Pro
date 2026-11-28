# CanKit.Pro.CANopen.Cia401

Generic digital and analog I/O for CANopen (CiA 401-1 v3.1.0). The package provides an object catalogue, a local device and typed peer access.

Attach a device with eight digital output channels to a local CANopen node. Supply an open `ICanBus` as `bus`.

```csharp
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia401;

var outputs = new Cia401Device(new Cia401Configuration { DigitalOutputs = 8 });
var options = Cia401Device.AddTo(new CanOpenNodeOptions(), outputs);
using var node = CanOpen.OpenNode(bus, nodeId: 2, options);
byte terminals = outputs.ReadDigitalOutputs(1);
```

`ReadDigitalOutputs(1)` returns the first group of eight terminal levels. During a device fault those levels follow the configured error behaviour, even when an RPDO updates the output value in the dictionary. Use a separate device instance for each open node.

For a remote module, bind its EDS/DCF with `BindPeerDeviceDescription`, discover its logical devices with `CanOpenLogicalDevices.ReadAsync`, and pass the matching logical device to `Cia401Profile.CreatePeer`. The peer uses the local node's SDO client. `Cia401Objects` describes the profile's object indices, data types and access.
