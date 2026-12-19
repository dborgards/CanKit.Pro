# CanKit.Pro.CANopen.Cia406

Use `Cia406Device` to simulate an encoder and `Cia406Profile` to discover one on
CANopen CC. `Cia406J1939Device` and `Cia406J1939Peer` use the same encoder
parameters on J1939. Both transports use the 406-B application model.

## CANopen example

```csharp
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia406;

var encoder = new Cia406Device(new Cia406Configuration
{
    EncoderType = Cia406EncoderType.MultiTurnAbsolute,
    Class = Cia406Class.C2,
    Resolution = 4096,
    Revolutions = 16,
});
var options = Cia406Device.AddTo(new CanOpenNodeOptions(), encoder);
// Open a CANopen node with these options before posting the first sample.
encoder.SetMeasurement(12345);
```

The example has 65,536 distinguishable positions. To report tenths of a degree,
write 3,600 to 6001h and 57,600 to 6002h before enabling scaling. A tool can do
this after binding the peer's EDS or DCF and selecting its logical device.

```csharp
var peer = new Cia406Profile().CreatePeer(toolNode, nodeId, logicalDevice);
await peer.WriteAsync(0x6001, 3600);
await peer.WriteAsync(0x6002, 57600);
await peer.SetOperatingParametersAsync(Cia406OperatingParameters.Scaling);
await peer.PresetAsync(0);
long position = await peer.ReadPositionAsync();
```

Register the descriptor in `CanOpenProfileCatalog` alongside other profiles.
`ObserveAsync` uses the core live PDO mapping and keeps unknown signals.
`Cia406Device.FromDescription(configuration)` adopts the file's objects and
PDOs. The file must have compatible types, access, physical resolution,
channel counts and entries for the selected functions. Optional diagnostic
entries can be absent. An EDS used for integration tests is
`tests/CanKit.Pro.Tests/TestCases/CANopen/Fixtures/cia406-encoder.eds`.

## Measurement model

| Function | Behaviour |
| --- | --- |
| C1 | Normal position, direction and physical resolution |
| C2 | Adds scaling, preset, offset, alarms, warnings and identification |
| C3 | Adds motion parameters, raw position for single sensors, full identity and optional 64-bit position |
| Rotary | Counts start at zero and wrap at the physical or configured range. The sign bit is reserved. |
| Linear | Signed counts. Resolution is nanometres per count. Scaling divides physical travel by 6005h:01 and truncates towards zero. The configured span is centred on zero. |
| Type 0Ah | One to 254 linear channels with individual 6010h presets, 6020h positions and 650Ch offsets. Channel numbers start at one. |
| High resolution | Type 0Bh or a C3 linear sensor with `HighResolutionLinear`. Supply the normal and wide samples together, for example `SetMeasurement(32, highResolution: 0x100000020L)`. The wide preset and offset are independent. |

The operating word selects direction and scaling independently of the preset.
A preset derives a signed offset at the current position. The node's 1010h
store saves the offset for Reset Node. Reset Communication keeps calibration.
Only a complete, representable linear reading replaces the previous position.
A position fault sets alarm bit 0 where supported, raises a profile EMCY and
applies 1029h:02. Use `SetSensorDefect` for external faults or commissioning
diagnostic results. Operating time is unavailable (FFFFFFFFh).

C3 and multi-sensor simulations take one position sample per configured
integration window. For 6030h, 6040h and 6050h the simulation uses the selected
position difference divided by the first, second or third power of the
integration time, then applies multiplier and divider. The initial reference
is zero. Rotary differences take the shorter path across wrap. Values saturate
at the signed 16-bit limits and set warning bits 6 to 8. The caller supplies
samples at the chosen cadence. There is no independent motion sampling clock.

Set `Cams = true` for eight cams per channel. Configure limits before enabling
the bits of 6301h. An active cam retains its state within the hysteresis margin.
Polarity is applied before the enable mask. A low limit above the high limit
selects a window across wrap. High-resolution devices use the 6340h to 6367h
limits. Area status uses the read-only limits of the device description or
the physical range by default. Per 406-B Tables 120 and 127, reaching either
physical endpoint sets bit 0, even at rotary position zero. Bits 1 and 2
report a strict crossing of the work area limits. The endpoint flag alone
does not raise a position alarm.

For a C3 rotary encoder, 6510h holds the number of revolutions. 6502h
reports the same count when it fits in 32 bits. When the count exceeds
32 bits, 6502h reports zero and readers use 6510h.

The high-resolution measuring range at 600Ah counts distinguishable steps.
It admits any nonzero UNSIGNED64 value. The shared parameter API uses a
`long` carrier. Convert its bits explicitly on both CANopen and J1939.

```csharp
ulong span = 1UL << 63;
await peer.WriteAsync(0x600A, unchecked((long)span));
ulong actual = unchecked((ulong)await peer.ReadAsync(0x600A));
```

Position limits still apply. In particular, if a rotation or scaling would
produce a rotary position above `long.MaxValue`, the device holds the last
complete position pair and reports a position fault.

## Communication and compatibility

| TPDO | Transmission type | Mapping for logical device zero |
| --- | --- | --- |
| 1 | FEh, event driven | 6004h:00 or 6020h:01, 32 bits |
| 2 | 01h, every SYNC | Same as TPDO 1 |
| 3 | 01h, every SYNC | 6008h:00, 64 bits, high resolution only |

A logical device adds 800h to object indices and 64 to PDO numbers for
each increment of its zero-based number. The node leaves PDOs above four
disabled until assigned COB-IDs. Generated C3 devices enable LSS unless
explicit options override it. Supply unique 1018h identity values for LSS.
The integrating application selects heartbeat timing and persistent storage.

The implementation follows CiA 406-B and 406-C v1.1.0, with these decisions
where the supplied editions differ.

- 406-B §5.4 determines signed linear and non-negative rotary positions.
  Linear EDS entries with unsigned position carriers retain their bit pattern.
- 406-C and 406-F list 6008h:01 in the third PDO mapping. The scalar in
  406-B, the access tables and DS406 v4.1.8 use 6008h:00. The default uses
  subindex zero. `DefaultPdos` describes the shared CC and FD layouts.
  The node implements CC. This package provides no CiA 1301 or USDO transport.
- 406-B §6.4.20 and 406-C Annex A reserve 6200h. The generated dictionary uses
  1800h:05 for the event timer. The peer catalogue recognises the older 6200h
  cyclic timer, without providing a local bidirectional alias.
- `Cia406Safety` supplies position and speed mappings for passive observation.
  Pass the selected `ForeignSrdoConfiguration` and an observation from the
  core monitor to `Decode`. It returns null for a mismatched configuration,
  unsupported layout or invalid pair. A historical sample makes no claim about
  current safety. Safety writes, SRDO production and certification are outside
  this package. A peer can observe a device advertising default or custom
  SRDO mapping. Local `FromDescription` attachment accepts those identities
  so a matching EDS can be adopted, and it preserves the original device
  description. The simulated encoder still does not produce SRDOs.

## J1939

```csharp
using var device = new Cia406J1939Device(new Cia406Configuration
{
    EncoderType = Cia406EncoderType.AbsoluteLinear,
    Class = Cia406Class.C3,
    Resolution = 1000,
});
device.SetMeasurement(-20);
using var observer = new Cia406J1939Peer(toolNode, 42, Cia406EncoderType.AbsoluteLinear);
observer.ValueReceived += (_, value) => Console.WriteLine(value);
await device.StartAsync(sensorNode, TimeSpan.FromMilliseconds(100), cancellationToken);
```

The sensor node must have claimed address 42 in this example. `StartAsync`
attaches the CiA 510 CAM11/CAM21 server, sends the first snapshot immediately
and runs until cancelled or disposed. For parameter access alone, use
`Attach`. The peer uses expedited access for scalars up to four bytes and
supports segmented high-resolution transfers. CEM reports faults and recovery.

406-J v1.3.0 maps EPOS, EHRPOS, ESPD, EACC and EPSAC to FC5Fh through FC63h.
All groups have priority 3 and eight bytes. The local adapter uses sensor 1
of 6030h for speed because 6030h:00 in the 406-B array is the channel count.
It supports one logical device and a single sensor. The required EPOS has no
multi-sensor selector. CANopen Safety is unavailable on J1939.
