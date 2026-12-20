#!/usr/bin/env python3
"""Exercise only the packed analyzer and its declared runtime dependency in a new project."""

import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile
from xml.sax.saxutils import escape

FIXTURES = Path(__file__).resolve().parents[1] / 'tests/CanKit.Pro.Tests/TestCases/J1939/Fixtures'
PACKAGE = 'CanKit.Pro.J1939.Generator'

PROGRAM = '''
using System;
using CanKit.Pro.J1939;
using Vehicle;

public static class Program
{
    public static void Main(string[] args)
    {
        double rpm = int.Parse(args[0]);
        var bytes = new byte[] { 0, 0, 0, 0xE0, 0x2E, 0, 0, 0 };
        var eec = Eec1.Decode(new J1939Message(0xF004, bytes));
        if (eec.EngineSpeed.Value != rpm || Eec1.EngineSpeedDefinition.Spn != 190) throw new Exception();
        var tx = new Eec1();
        tx.WriteEngineSpeed(rpm);
        var snapshot = tx.ToMessage();
        tx.WriteEngineSpeedIndicator(J1939SpnValueKind.NotAvailable);
        if (!snapshot.Payload.Span.SequenceEqual(bytes) || !tx.EngineSpeed.IsNotAvailable) throw new Exception();
        tx.WriteEngineSpeedRaw(0xFE23);
        if (!tx.EngineSpeed.IsError) throw new Exception();

        var vendor = Vendor.Decode(new J1939Message(0xEF00, new byte[] { 0xA5, 0x80 }, 4, 17, 18));
        vendor.WriteEngineSpeed(-2.5);
        vendor.Write_classIndicator(J1939SpnValueKind.Error);
        var msg = vendor.ToMessage();
        if (vendor.EngineSpeed.Value != -2.5 || !vendor._class.IsError || Vendor.EngineSpeedDefinition.Spn != null
            || msg.Priority != 4 || msg.SourceAddress != 17 || msg.DestinationAddress != 18
            || new Vendor().DestinationAddress != 0x33 || !msg.Payload.Span.SequenceEqual(new byte[] { 0xC6, 0xBF }))
            throw new Exception();
        if (new Eec1_PgnF005().Decode_Bit0.Raw != 0 || new _class()._class_Bit0.Raw != 0) throw new Exception();
        Reject(new J1939Message(0xEF00, bytes));
        Reject(new J1939Message(0xF004, new byte[7]));
    }

    private static void Reject(J1939Message message)
    {
        try { Eec1.Decode(message); }
        catch (ArgumentException) { return; }
        throw new Exception("Invalid message accepted.");
    }
}
'''


def verify(feed: Path, directory: Path):
    package, = feed.glob(f'{PACKAGE}.*.nupkg')
    version = package.name[len(PACKAGE) + 1:-len('.nupkg')]
    with zipfile.ZipFile(feed / f'CanKit.Pro.J1939.{version}.nupkg') as runtime:
        if any(path.startswith('analyzers/') for path in runtime.namelist()):
            raise RuntimeError('The runtime package should not activate an analyzer.')
    with zipfile.ZipFile(package) as analyzer:
        if any('Microsoft.CodeAnalysis' in path or path.startswith('lib/') for path in analyzer.namelist()):
            raise RuntimeError('The analyzer package must use the compiler host’s Roslyn assemblies.')
    (directory / 'NuGet.Config').write_text(f'''<configuration>
  <packageSources>
    <clear />
    <add key="local" value="{escape(str(feed))}" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="CanKit.Pro.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>''', encoding='utf-8')
    (directory / 'Consumer.csproj').write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks>
    <OutputType Condition="'$(TargetFramework)' == 'net10.0'">Exe</OutputType>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="{PACKAGE}" Version="[{version}]" />
    <AdditionalFiles Include="Vehicle.dbc;Other.dbc" CanKitGenerate="true" CanKitNamespace="Vehicle" />
    <AdditionalFiles Include="Invalid.dbc" />
  </ItemGroup>
</Project>''', encoding='utf-8')
    (directory / 'Program.cs').write_text(PROGRAM, encoding='utf-8')
    for fixture in FIXTURES.glob('*.dbc'):
        shutil.copyfile(fixture, directory / fixture.name)

    def dotnet(*args):
        subprocess.run(['dotnet', *args], cwd=directory, check=True)

    dotnet('restore', '--packages', str(directory / 'obj/packages'))
    for rpm in (1500, 3000):
        if rpm == 3000:
            dbc = directory / 'Vehicle.dbc'
            dbc.write_text(dbc.read_text(encoding='utf-8').replace('0.125', '0.25'), encoding='utf-8')
        dotnet('build', '--no-restore')
        # Run from the output directory, which contains no DBC files.
        output = directory / 'bin/Debug/net10.0'
        subprocess.run(['dotnet', 'Consumer.dll', str(rpm)], cwd=output, check=True,
                       env={**os.environ, 'DOTNET_ROLL_FORWARD': 'Major'})

    # This file was harmless while unselected. The compiler must locate the unsupported byte order.
    shutil.copyfile(directory / 'Invalid.dbc', directory / 'Other.dbc')
    failed = subprocess.run(['dotnet', 'build', '--no-restore', '-f', 'net10.0'], cwd=directory,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if failed.returncode == 0 or 'Other.dbc(2,21)' not in failed.stdout or 'CKDBC001' not in failed.stdout:
        raise RuntimeError(f'Expected a located DBC diagnostic. Compiler output\n{failed.stdout}')


if __name__ == '__main__':
    with tempfile.TemporaryDirectory() as work:
        verify(Path(sys.argv[1]).resolve(), Path(work))
