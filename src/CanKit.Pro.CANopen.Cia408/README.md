# CanKit.Pro.CANopen.Cia408

Proportional valves and hydrostatic transmissions for CANopen (CiA 408 v2.2.0). The package provides an object catalogue, a local device and typed peer access.

Read a valve's status through an open local `ICanOpenNode` named `tool`. Supply the device's EDS text as `edsText`. This example expects a single logical device with profile number 408 at node 3.

```csharp
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia408;

tool.BindPeerDeviceDescription(3, CanOpenDeviceDescription.ParseEds(edsText));
var devices = await CanOpenLogicalDevices.ReadAsync(tool, 3);
var valve = new Cia408Profile().CreatePeer(tool, 3, devices.Devices[0]);
Cia408Status status = await valve.ReadStatusAsync();
```

The bound EDS/DCF determines which SDO accesses are available. Command sequences such as `EnableAsync` poll the status on the local node clock and accept a cancellation token.

For a local simulated valve, construct a `Cia408Device` with a `Cia408Configuration` and attach it using `Cia408Device.AddTo`. The application can supply an `ICia408Process` model for process values. The package implements device control, state transitions, faults and the supported control modes. The catalogue and the chosen readings of conflicting clauses are described in [issue #568](https://github.com/dborgards/CanKit.Pro/issues/568).
