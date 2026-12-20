# CanKit.Pro.CANopen.Generator

Generate a C# object catalogue, an SDO peer and fixed PDO codecs from your own CiA 306
device descriptions. The generated factory also lets a local node open the description
without reading a file at runtime. The generated code uses direct calls and typed values.

## Select the inputs

Install `CanKit.Pro.CANopen.Generator` in the project that compiles the descriptions.
The NuGet package depends on the matching `CanKit.Pro.CANopen` runtime. Installing the
runtime alone leaves generation off. Supported compiler hosts are the .NET CLI from
SDK 10.0.100 and Visual Studio 2026 MSBuild. The analyzer targets `netstandard2.0`
and references Roslyn 4.14. Both `netstandard2.0` and `net10.0` consumers are supported.

```xml
<ItemGroup>
  <AdditionalFiles Include="Vendor.eds" CanKitGenerate="true"
                   CanKitNamespace="Devices" CanKitClass="Sensor" />
  <AdditionalFiles Include="Commissioned.dcf" CanKitGenerate="true"
                   CanKitNamespace="Devices" />
</ItemGroup>
```

The examples use the repository's [Vendor.eds](https://github.com/dborgards/CanKit.Pro/blob/main/tests/CanKit.Pro.Tests/TestCases/CANopen/Fixtures/Vendor.eds)
and [Commissioned.dcf](https://github.com/dborgards/CanKit.Pro/blob/main/tests/CanKit.Pro.Tests/TestCases/CANopen/Fixtures/Commissioned.dcf).
Only marked `.eds` and `.dcf` files participate. The namespace defaults to
`CanKit.Pro.CANopen.Generated` and the class to the file stem. Each selected file needs a
unique qualified class name, including when compared case-insensitively. Parameter names lose punctuation and spaces, with the next
letter capitalized. Keywords and leading digits get an underscore. Collisions get a hex
index and subindex suffix such as `Entry_1A00_02` in ascending address order.

## Read a vendor object

Check the peer's identity independently before choosing the description. A file cannot
establish which device is connected. The application controls the binding on its
`ICanOpenNode` and can inspect it with `GetPeerDeviceDescription` before binding.

```csharp
using CanKit.Pro.CANopen;
using Devices;

// client is the tool node. The sensor is at node 17.
client.BindPeerDeviceDescription(17, Sensor.CreateDescription());
var peer = new Sensor.Peer(client, 17);
short temperature = await peer.ReadTemperatureAsync();
await peer.WriteOffsetAsync(-2);
var entry = Sensor.Objects.Temperature;  // Index 0x2000, Subindex 0, DataType Integer16
```

Constructing a peer leaves existing bindings intact. All calls use the node's SDO client,
including its cancellation and peer access rules. The value codec checks the response length. A vendor object requires
a bound description that contains the requested address. A missing binding or address
raises `PeerSdoAccessException` before a request reaches the bus.

| CiA type | C# type |
| --- | --- |
| BOOLEAN | `bool` |
| INTEGER8, INTEGER16, INTEGER32, INTEGER64 | `sbyte`, `short`, `int`, `long` |
| UNSIGNED8, UNSIGNED16, UNSIGNED32, UNSIGNED64 | `byte`, `ushort`, `uint`, `ulong` |

`ro` and `const` entries have only a read method, `wo` only a write method.
`rw`, `rwr` and `rww` have both. Other types, including strings, real numbers,
domains and nonstandard integer widths, have no typed accessor. The runtime still
receives their declarations in the local description.

## Open a local node

```csharp
var description = Commissioned.CreateDescription();
using var device = CanOpen.OpenNode(bus, description); // commissioned node 5
var findings = device.DeviceDescription!.Findings;
```

Each call constructs a fresh EdsDcfNet model. It carries the explicit objects and
subobjects, compact entries expanded by the reader, device identity, baud rates,
commissioning data, mapping permissions and parser diagnostics. The existing node loader
converts defaults and reports any corrections or omissions. A DCF `ParameterValue`
overrides the default even when it is zero. `CanOpen.OpenNode(bus, 17, description)`
evaluates `$NODEID` at 17. Binding that same DCF to a remote node still requires node 5.
An EDS always needs an explicit local node ID. An omitted `SRDOMapping` inherits
`PDOMapping`, while `SRDOMapping=0` prevents SRDO mapping.

The factory targets the runtime dictionary. File history, comments, tool metadata and
vendor extensions are outside its scope. Compact PDO declarations, dynamic channels and
module definitions do not create extra objects. Use the original files for editing and
round trips. The generator leaves profile behaviour to the existing CiA 40x APIs.

## Use a fixed PDO layout

Directions refer to the described device. It **sends** a TPDO and **receives** an RPDO.
The file describes the default mapping and COB-ID word, including its control bits.
Before decoding a frame or sending a command, verify the live COB-ID, frame format,
enabled state and ordered mapping, especially after remapping. For example, inspect
`await client.ReadForeignPdoConfigurationAsync(5, description)` and check which values
were read successfully. Fallback values from the file cannot confirm a live mapping.

```csharp
var status = Commissioned.Tpdo1.Decode(payload);
short offset = status.Offset;
byte[] command = new Commissioned.Rpdo1 { Offset = -2 }.Encode();

// To configure a local device with matching OD entries
device.ConfigureTpdo(1, Commissioned.Tpdo1.CreateMapping(),
    cobId: Commissioned.Tpdo1.DefaultCobId(device.NodeId));
device.ConfigureRpdo(1, Commissioned.Rpdo1.CreateMapping(),
    cobId: Commissioned.Rpdo1.DefaultCobId(device.NodeId));
```

`Encode(Span<byte>)` and `Decode(ReadOnlySpan<byte>)` require at least `Length` bytes
and throw `ArgumentException` on short buffers. Fields occupy successive bits,
least significant first, with zero padding in the last byte. Each layout needs an explicit
COB-ID, a fixed mapping count and distinct, accessible, PDO-mappable scalar entries.
The limit is 64 bits. Integers use their full width and BOOLEAN uses one or eight bits.
Zero mapped entries produce no codec. Dummy fields, repeated entries, MPDO and
node-dependent mapping entries are unsupported. COB-IDs may use `$NODEID`.

## Diagnostics and verification

| ID | Meaning |
| --- | --- |
| CKCO001 | Unreadable or invalid input, invalid metadata or conflicting type name. Generation fails for that file. |
| CKCO002 | Missing or unsupported entry or unexpanded feature. |
| CKCO003 | EdsDcfNet repaired the input. Check the original value and reported location. |
| CKCO004 | Invalid or unsupported PDO. The whole affected codec is skipped. |

After packing the solution to a fresh directory, run
`python3 eng/verify-canopen-generator.py <directory>` from the repository root.
Use `--sdk 10.0.100` for the minimum compiler, `--msbuild <path-to-MSBuild.exe>`
for an additional Visual Studio rebuild, and `--publish` with the repository SDK
to publish and run trimmed and NativeAOT executables.
