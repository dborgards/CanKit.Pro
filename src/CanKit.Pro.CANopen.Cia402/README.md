# CanKit.Pro.CANopen.Cia402

Drives and motion control for CANopen (DS402). The package follows CiA 402-1,
402-2 and 402-3 v5.0.0. It provides a drive simulator, an object catalogue and
typed access to a remote axis.

## Read a drive

Given an open `ICanOpenNode tool`, node 3 and the manufacturer's EDS text,
read the first logical device. Binding a description is required for profile
SDO access, even if the device advertised profile 402 in `1000h`.

```csharp
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia402;

tool.BindPeerDeviceDescription(3, CanOpenDeviceDescription.ParseEds(edsText));
var devices = await CanOpenLogicalDevices.ReadAsync(tool, 3);
var drive = new Cia402Profile().CreatePeer(tool, 3, devices.Devices[0]);
Cia402Status status = await drive.ReadStatusAsync();
var supported = await drive.ReadSupportedModesAsync();
bool hasPv = (supported & Cia402Configuration.ModeBit(Cia402Mode.ProfileVelocity)) != 0;
```

Register `new Cia402Profile()` in a `CanOpenProfileCatalog` for mixed networks.
`ObserveAsync` uses the peer's live PDO records with the core's description
fallback. `Interpret` handles remapped fields and signed values. The catalogue
covers variables, records and arrays, including optional objects. Use
`Cia402Objects.Get(0x60C2).Entry(2)` for the interpolation time index, for example.
The EDS/DCF determines which entries a particular drive exposes.

`EnableAsync` checks remote control and confirms each state before proceeding.
It can energize a real drive. It never resets an error or resumes quick stop.
`QuickStopAsync` confirms entry into Quick Stop Active or Switch On Disabled.
The caller must check standstill separately. `DisableAsync` requests disable
voltage. `ResetFaultAsync` sends a low-high-low pulse on bit 7 and checks for
Switch On Disabled. Serialize these operations. The optional poll count and
pause on `Cia402Profile` bound each step, and all SDO calls accept cancellation.

## Simulate an axis

```csharp
var axis = new Cia402Device(new Cia402Configuration
{
    DriveType = Cia402DriveType.ServoDrive,
    Modes = new[] { Cia402Mode.ProfileVelocity, Cia402Mode.ProfilePosition },
});
var options = Cia402Device.AddTo(new CanOpenNodeOptions(), axis);
// Pass options to CanOpen.OpenNode before providing actual values.
```

After opening the node, call `axis.SetFeedback(new Cia402Feedback(100, -25, 0))`
or supply an `ICia402Process` when constructing the device. Its `Step` runs
on the node clock. The application supplies the motion, ramps and sensor values.
The simulator implements the power drive state machine (402-2 §9), mode selection,
target and actual objects, profile-position set-point acknowledgement, homing
feedback, fault latching, EMCY and communication reactions. Ramp quick stops wait
for zero velocity. Options 5–8 keep the drive in Quick Stop Active until an
explicit command. Clearing a reported cause and issuing a fault reset are separate
operations. Object `6007h` also applies to NMT Stop and reset events. The drive
samples the option when the event occurs. Changing it cannot clear an active
communication fault. Options 1–3 prevent queued controlwords from undoing
the reaction, even if the node has already restarted. A later interruption
with option 0 preserves only commands that survived all earlier interruptions.

The controlword is the axis's `RpdoTrigger`. The node commits it after the other
fields of the frame. A new set-point edge uses the target from that RPDO or,
for a controlword-only RPDO, the last target committed before the edge.
In velocity, profile velocity and profile torque, a mode change sets status
bit 10. Only a subsequent change of the active target ends this indication.
Rewriting the same value preserves it.

The simulated modes are profile position, velocity (vl), profile velocity,
profile torque, homing and cyclic synchronous position, velocity and torque.
The first configured mode is active at power-on. Mode request zero leaves the
display unchanged. Interpolated position, commutation angle and additional
feedback modes are available as peer codes only. The simulator has one active
profile-position set-point and uses exact feedback comparisons. Trajectory
buffers, drive tuning, mechanical limits and physical homing procedures belong
to the application. This is a protocol simulator with no safety certification.

`Cia402Device.FromDescription(configuration)` adopts the node description.
The configured modes must agree with `6502h`, required entries must match the
catalogue and the initial controlword must be zero. The description owns its
PDOs. For profile position and cyclic synchronous position, include both
`6064h` and `6112h` (CiA 402-2 v5.0.0, Tables 179 and 201). Homing alone
requires neither. Table 258 requires `6077h` for cyclic synchronous torque.
It is optional for a drive supporting only profile torque.

A configured drive without a description uses these defaults.

| Mapping | PDO assignments in the first logical device |
| --- | --- |
| Generic, §6.2 | 1 control/status, 2 mode, 3 position, 4 velocity, 5 torque, 6 vl, 7 digital I/O, RPDO 8 broadcast mode and TPDO 8 64-bit position |
| Frequency converter, §6.3 | PDO 1 combines control/status with vl speed. Select velocity mode. |
| Servo or stepper, §6.4 | 1 control/status, 2 profile position, 3 profile velocity and TPDO 5 64-bit position when the corresponding modes are supported |

Set `TypeSpecificMapping = true` to select §6.3 or §6.4. TPDO 3 in §6.4 uses
the permitted manufacturer choice 255. Type-specific event PDOs react to status
changes. Generic event PDOs react to any mapped change. The node sends type 255
on entry to Operational. Assign COB-IDs above PDO 4 explicitly. A further axis
uses `LogicalDevice = 1` through 7 with offsets of 800h and 64 PDOs per axis.

## Sharing a node with CiA 408

The two profiles share the mask and edge matcher, but each supplies its own
transitions. From Ready to Switch On, 0007h puts a CiA 402 drive in Switched On.
A CiA 408 valve can go from Init to Active with the same word. A CiA 402 fault
reset uses a rising bit 7 irrespective of the lower bits. CiA 408 requires the
matching low-bit pattern and a rising bit 3. Statusword bit 4 means voltage
enabled for the drive and local control for the valve.

Give each device a separate logical device number. The node has one `1029h`.
Its communication error default differs between these profiles. Set
`UseNodeErrorBehavior = true` on the CiA 402 configuration to use the other
profile's layout. This also leaves its internal error class to that profile.

## Edition details

The detailed descriptions in 402-2 take precedence over its informative
Annex A. The catalogue includes 6096h, 6097h and 60A2h because §§10.2.5–7
define them explicitly despite the earlier reservation list. The version field in `67FEh` follows Table 379 (4.1.0) even though
the document is v5.0.0. The vl delta time fields use Integer16 per Table 5.
The catalogue represents TIME_OF_DAY as six raw bytes (Unsigned48). Mapping
directions follow 402-3 Annex A and the explicit 64-bit position mappings.
The detailed TPDO 8 definition in Table 71 takes precedence over the count in
§6.2.1.
