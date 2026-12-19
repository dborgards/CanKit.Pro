# CanKit.Pro.CANopen.Cia404

Measuring devices and closed-loop controllers for CANopen (DS404). The package
provides a peer, an object catalogue based on CiA 404-1 v2.1.0 and 404-2 v2.0.0,
and a simulator for selected functions. Profile 404 uses absolute indices from
`6000h` through `9FFFh`. Use a standalone device at logical index zero.

## Read a sensor

With an open `ICanOpenNode tool`, bind the device description for SDO access.
This example reads channel 1 on node 3 with an INTEGER32 process value.

```csharp
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia404;

tool.BindPeerDeviceDescription(3, CanOpenDeviceDescription.ParseEds(edsText));
var devices = await CanOpenLogicalDevices.ReadAsync(tool, 3);
var peer = new Cia404Profile().CreatePeer(tool, 3, devices.Devices[0]);
var status = await peer.ReadStatusAsync(1);
double raw = await peer.ReadProcessValueAsync(1, OdDataType.Integer32);
```

These reads are independent. For a value and status from the same frame,
map both into one TPDO and call `ObserveAsync`. It uses the live PDO mapping
with the core's description fallback. `Interpret` retains raw bits for unknown
and partial fields. Register `new Cia404Profile()` in a `CanOpenProfileCatalog`
for discovery on mixed networks.

Select the numeric bank from the EDS or DCF. Object `1000h` identifies the
blocks and specific function. `Cia404Objects.Numeric(0x130, type)` resolves the
process value index. Array subindex zero holds the entry count.

| Wire type | Input PV | Net value | Set point W |
| --- | --- | --- | --- |
| REAL32 | 6130h | 6140h | 6402h |
| INTEGER16 | 7130h | 7140h | 7402h |
| INTEGER24 | 8130h | 8140h | 8402h |
| INTEGER32 | 9130h | 9140h | 9402h |

`ReadAsync` and `WriteAsync` use the wire value. For integer PVs, read the
unit at `6131h` and divide by ten to the power of the decimal places at `6132h`
for display. `ReadControllerOutputAsync` converts the signed tenths carried in
`6410h` to percent. Use `ReadRawAsync` for strings, TEDS and domains.
`ReadRangesAsync` decodes the groups and signed intervals of `61E4h`.
`ReadEuromapIdentityAsync` validates the EUROMAP 75 identity at `6E00h`.

## Simulate two measuring channels

With an open `ICanBus bus`, create a node and submit the first sample.

```csharp
var sensor = new Cia404Device(new Cia404Configuration
{
    Blocks = Cia404Blocks.AnalogInput | Cia404Blocks.Alarm,
    Channels = 2,
    AlarmsPerChannel = 2,
    EnableOnBoot = true,
});
var options = Cia404Device.AddTo(new CanOpenNodeOptions
{
    WritableCommunicationParameters = true,
}, sensor);
using var node = CanOpen.OpenNode(bus, 3, options);
sensor.SetMeasurement(1, 125);
```

The simulator queues samples on the node actor. Each block has 1 to 199
channels and uses the same numeric bank (default INTEGER32). Analog inputs
and outputs start disabled unless `EnableOnBoot` is set. To adopt a description,
use `Cia404Device.FromDescription(configuration)` and pass the EDS or DCF
to the node. Its entries, initial values and PDO configuration apply. The
simulator checks the device type, required arrays, access, types and parameter
relationships at attachment. Writes to other numeric banks leave the selected
bank unchanged. For EUROMAP, the generated channel count at `61E0h` is constant.
An EDS may also declare it writable (CiA 404-2 Table 10). The simulator accepts
only the configured count because its channel arrays have fixed lengths.

- **Analog input.** Enable a channel at `6112h`. The simulator applies gain
  and offset (`6126h`, `6127h`) or two-point scaling (`TwoPointScaling`,
  `x120h` to `x124h`). It rounds integer results away from zero at midpoints
  and saturates at the wire limits. Auto-zero changes the offset. Tare
  subtracts the current PV from subsequent net values. The tare command
  sends the four bytes for `tara` per CiA 404-1 Figure 16 and DS404 v1.2.
  Control bits at `6160h` require the corresponding mask bits at `6161h`.
  A sensor fault retains the last published value and sets the invalid bit.
  Zero and tare commands leave calibration unchanged until the fault clears.
- **Events.** A positive delta at `x133h` requests a TPDO when accumulated
  change reaches the delta. The reference is the last event request, even
  when transmission is disabled or inhibited. Set the lower limit below
  the upper limit to enable edge detection with hysteresis (`x134h` to
  `x136h`). Net values use `x143h` to `x146h`.
- **Outputs and digital I/O.** Each digital channel represents eight lines
  with configurable polarity. Analog outputs support two-point scaling,
  zero adjustment and direct field writes. NMT Stop and communication
  failure apply the configured hold or substitute values. Object `1029h`
  provides a communication class and six block classes. EMCYs carry the
  channel in byte 3 and detail in byte 4, counting from zero.
- **Controller.** Set W or W2, select the set point with `6420h`, and switch
  on with `6422h`. Call `StepController(channel, current, elapsed)` once per
  cycle. Continuous PID uses proportional band 1 and integral and derivative
  times in seconds. Zero times disable the corresponding terms. Manual mode
  uses `6412h`. Both modes respect the signed limits at `6413h` and `6414h`.
- **Alarms.** Configure up to 16 comparators per channel using
  `Cia404Objects.Alarm(0x6508, number)` for the type and the corresponding
  level, hysteresis, action and group entries. The default source is the
  same channel's input PV when present. A zero link selects the independent
  alarm input. Supported links use the same channel and bank. Actions
  include EMCY and rising or falling interrupts. EUROMAP adds AND groups,
  extended input status and snapshots with signed microsecond offsets.

## Generated PDOs

The generated device advertises manufacturer-specific mapping. All PDOs
start disabled. Configure valid COB-IDs in Pre-operational before starting
the node. These channel 1 assignments follow the functions in DS404 v1.2
with the selected wire widths and the 16-bit controller status. Missing
blocks contribute no fields. RPDO 5 needs an explicit CAN-ID.

| Number | TPDO | RPDO |
| --- | --- | --- |
| 1 | Input PV, status, alarms 1–8 | Received PV and status |
| 2 | Controller output, current value and status | W, manual output and control |
| 3 | Alarms 1–8, alarms 9–16 and OR groups | Alternate received PV and status |
| 4 | Digital inputs | Digital outputs and analog output PV |
| 5 | Unassigned | Input and controller commands |

The peer catalogue includes optional objects beyond the simulation. The
simulator leaves physical acquisition, filtering, TEDS processing, automatic
calibration, controller tuning, switching and stepping controllers, digital
bit aliases and legacy MPDO/check-byte handling to the application. The
catalogue follows the detailed tables for Unicode at `6119h`, six-byte time
values at `611Ah` and `611Bh`, and read-only access to `6162h` in 404-2
Table 8. The package has no conformance or safety certification.
