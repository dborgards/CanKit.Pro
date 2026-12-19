# CanKit.Pro.J1939.Generator

Generate C# payload classes from your own J1939 DBC files. The analyzer targets
`netstandard2.0` and requires a C# compiler with Roslyn 4.14 or newer. The package
brings in the matching `CanKit.Pro.J1939` runtime. Installing just the runtime leaves
generation off.

## Quick start

Install with `dotnet add package CanKit.Pro.J1939.Generator`. In your SDK-style project,
select the files to generate explicitly. Other additional files are ignored.

```xml
<ItemGroup>
  <AdditionalFiles Include="Vehicle.dbc" CanKitGenerate="true" CanKitNamespace="Vehicle" />
</ItemGroup>
```

Save this synthetic example as `Vehicle.dbc` in the project directory.

```text
BO_ 2565866624 Eec1: 8 Node
 SG_ EngineSpeed : 24|16@1+ (0.125,0) [0|8191.875] "rpm" Node
BA_ "SPN" SG_ 2565866624 EngineSpeed 190;
```

Build and use the generated class. Changes to the selected file take effect on the
next build. The application needs no DBC file, reflection or parser invocation at runtime.

```csharp
using CanKit.Pro.J1939;
using Vehicle;

var tx = new Eec1();
tx.WriteEngineSpeed(1500);
J1939Message message = tx.ToMessage(); // PGN 0xF004, bytes 3 and 4 are E0 2E
var engine = Eec1.Decode(message);
if (engine.EngineSpeed.TryGetValue(out var rpm))
    System.Console.WriteLine($"{rpm} {Eec1.EngineSpeedDefinition.Unit}");

tx.WriteEngineSpeedIndicator(J1939SpnValueKind.NotAvailable);
tx.WriteEngineSpeedRaw(0xFE23); // exact error code
```

New payloads start at zero. Priority, source and destination default to the DBC identifier
(global destination for PDU2) and can be changed before calling `ToMessage()`. A sending node
uses its own claimed source address. `Decode` rejects a different PGN or a payload shorter
than the declared length with `ArgumentException`. It copies the complete received payload
and routing fields, including any extra bytes. `ToMessage()` returns an independent snapshot.

## Input and names

The generator calls the [runtime DBC importer](https://github.com/dborgards/CanKit.Pro/tree/main/src/CanKit.Pro.J1939#dbc-import).
It accepts extended, flag-marked decimal identifiers and fixed little-endian integer signals
of 1–64 bits. J1939 indicator ranges take precedence over DBC value ranges even for vendor
signals. Use the reading's `Raw` property and the raw writer for other code tables.

`CanKitNamespace` defaults to `CanKit.Pro.J1939.Generated`. Names retain their DBC spelling.
C# keywords get a leading underscore. Type collisions use a PGN suffix such as
`Eec1_PgnF005`, member collisions use a start-bit suffix such as `Decode_Bit0` (both hex).
Lower PGNs and earlier bits take precedence, independent of file order.
Each PGN must have just one layout across all selected files, including PDU1 messages
that differ only in destination. Invalid or unsupported declarations fail the build with
`CKDBC001` at the source location. Multiplexing, Motorola order and floating-point
overrides are unsupported.

## Package verification

From the repository root, pack the solution into a fresh directory and run
`python3 eng/verify-dbc-generator.py <directory>`. The check restores a separate consumer,
builds for `netstandard2.0` and `net10.0`, runs the wire examples, changes the factor and
repeats the build and execution without cleaning.
