# CanKit.Pro.CANopen.Cia410

Inclinometer profiles based on CiA 410-B v1.1.0, 410-C v1.1.0 and 410-J v1.2.0.
The older DS410 v1.3.0 object numbers remain available. C3/C4 follow the current
class definition: 16-bit objects are optional (`IncludeOtherWidth`).

Choose `Cia410Transport.CanOpen` for 410-C or `Cia410Transport.J1939` for 410-J.
Safety with J1939 is rejected, as required by 410-J §7.2.

```csharp
var device = new Cia410Device(new Cia410Configuration
{
    Transport = Cia410Transport.CanOpen,
    Class = Cia410Class.C4,
    Resolution = 1,
    Safety = true,
});
var options = Cia410Device.AddTo(new CanOpenNodeOptions(), device);
// Open the CANopen node with options, then:
device.SetMeasurement(Cia410Axis.Longitudinal, 12345); // millidegrees
```

All application parameters are described in `Cia410Objects.All`, including
presets, offsets, differential offsets, operating parameters, safety sequences,
application signature and device temperature. `Cia410Profile` registers with the
existing profile catalogue; `Cia410Peer` provides SDO access and live PDO decoding.
`FromDescription(configuration)` adopts EDS/DCF entries instead of overwriting them.

Default PDOs use synchronous transmission type 1. Special mapping 1 puts temperature
before the 16-bit slopes. Special mapping 2 follows 410-C Table 22 (32-bit slopes
in TPDO 1); the preceding prose also mentions temperature, but two 32-bit slopes
already occupy the entire classic CAN payload. Table 22 is authoritative here.

Measurements are integer millidegrees, truncated towards zero on conversion to
6000h units. Inversion is applied to the physical measurement before offsets;
scaling enables differential and application offsets. Overflow preserves the last
representable value and raises 5010h/5020h. Sensor defects raise FF01h/FF02h;
all set the profile-specific error-register bit. Manufacturer-specific operating
bits are rejected because no manufacturer function is supplied. `SetSyncError` lets an
external SYNC watchdog report 8240h and apply 1029h:02. The profile does not select
a watchdog timeout on behalf of the application. Identity entries 1018h:01–04
are present; assign the actual device identity before enabling LSS.

## Safety

After opening the node, call `device.ConfigureSafety(node)` to install the default
25 ms SRDO. For node IDs above 64 or additional logical devices, supply explicit
COB-IDs. Application configuration starts invalid. Write 6200h, calculate its
class-dependent CRC with `Cia410Safety.ComputeSignature`, write 63FFh:01, and then
acknowledge 63FEh with A5h. Independently commit the SRDO communication configuration
using `node.Safety().CommitSafetyConfiguration()`. A tool can use
`Cia410Peer.CommitSafetyApplicationAsync` and the existing peer safety services.

SRDO-only byte objects cannot be mapped into PDOs. Transmission requires valid
application and communication signatures and valid sensor data. A failed gate
suppresses transmission so consumers detect a safeguard timeout. The normal and
inverted objects are checked for complementarity before sending. Reset Node clears
the application acknowledgement, including a stored A5h: calibrated safety offsets
are runtime state, so scaled axes must receive fresh preset writes before acknowledgement can be restored.
Resolution changes and attachment from an EDS/DCF impose the same calibration
requirement. A stored preset or acknowledgement does not restore runtime calibration.

As for the core CANopen Safety implementation, this is a protocol implementation,
not an IEC 61508 certified safety component. Diverse sensor acquisition and the
hardware safe state belong to the integrating application.

## J1939

`Cia410J1939Device` uses the same application logic and provides the four fixed PGs
FC64h–FC67h, eight-byte payloads, priority 3 and FFh reserved bytes. `Attach(node)`
starts its CiA 510 CAM11/CAM21 parameter services and CEM diagnostics. `StartAsync`
attaches automatically and sends fresh slope values periodically. Address claiming
is handled by the supplied `IJ1939Node`.

`Cia410J1939Peer` provides live slope events, typed parameter reads/writes, preset
and operating-parameter helpers, identity access and `EmergencyReceived`. The
`CanKit.Pro.CANopen.Cia510` package supplies the reusable expedited, segmented and
block SDO client/server and EMCY mapping. Both endpoints support the mandatory and
optional SDO transfer modes of CiA 510 v1.1.1; see its README for transfer selection
and configurable bounds. The typed inclinometer parameters use expedited transfers.

```csharp
using var device = new Cia410J1939Device(new Cia410Configuration
{
    Transport = Cia410Transport.J1939,
    Class = Cia410Class.C4,
});
device.Attach(j1939Node); // node has already claimed its source address
using var peer = new Cia410J1939Peer(toolNode, sourceAddress: 42);
await peer.SetOperatingParameterAsync(Cia410Axis.Longitudinal,
    Cia410OperatingParameter.Scaling, wide: true);
await peer.PresetAsync(Cia410Axis.Longitudinal, 0, wide: true);
```
