#!/usr/bin/env python3
"""Build a standalone EDS/DCF application against the packed analyzer and its runtime."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from xml.sax.saxutils import quoteattr
import zipfile

FIXTURES = Path(__file__).resolve().parents[1] / 'tests/CanKit.Pro.Tests/TestCases/CANopen/Fixtures'
RUNTIME = 'CanKit.Pro.CANopen'
GENERATOR = RUNTIME + '.Generator'
PROGRAM = '''
using System;
using Devices;
using CanKit.Pro.CANopen;

public static class Program
{
    public static void Main()
    {
        GC.KeepAlive((Func<ICanOpenNode, System.Threading.Tasks.Task<short>>)Read);
        var eds = Sensor.CreateDescription();
        var dcf = Commissioned.CreateDescription();
        if (!eds.Contains(Sensor.Objects.Temperature.Index, 0) || dcf.NodeId != 5
            || dcf.Objects.Objects[0x2000].ParameterValue != "0"
            || Commissioned.Tpdo1.DefaultCobId(17) != 0x191) throw new Exception();
        var message = new Commissioned.Tpdo1 { Ready = true, Offset = -2, Flags = 0xA5 };
        if (!message.Encode().AsSpan().SequenceEqual(new byte[] { 0xFD, 0xFF, 0x4B, 0x01 }))
            throw new Exception();
        if (Commissioned.Rpdo1.Decode(new byte[] { 0xFE, 0xFF }).Offset != -2) throw new Exception();
    }

    public static System.Threading.Tasks.Task<short> Read(ICanOpenNode node)
    {
        node.BindPeerDeviceDescription(17, Sensor.CreateDescription());
        return new Sensor.Peer(node, 17).ReadTemperatureAsync();
    }
}
'''


def verify(args, work):
    feed = args.feed.resolve()
    package, = feed.glob(f'{GENERATOR}.*.nupkg')
    version = package.name[len(GENERATOR) + 1:-len('.nupkg')]
    with zipfile.ZipFile(package) as analyzer, zipfile.ZipFile(feed / f'{RUNTIME}.{version}.nupkg') as runtime:
        dlls = {name for name in analyzer.namelist() if name.endswith('.dll')}
        if dlls != {f'analyzers/dotnet/cs/{name}.dll' for name in (GENERATOR, 'EdsDcfNet')}:
            raise RuntimeError(f'Unexpected analyzer dependencies: {dlls}')
        if any(name.startswith('analyzers/') for name in runtime.namelist()):
            raise RuntimeError('The CANopen runtime must not install an analyzer.')
        spec = ET.fromstring(runtime.read(f'{RUNTIME}.nuspec'))
        parser_versions = {d.get('version') for d in spec.iter() if d.get('id') == 'EdsDcfNet'}
        spec = ET.fromstring(analyzer.read(f'{GENERATOR}.nuspec'))
        if not any(d.get('id') == RUNTIME and d.get('version') == version for d in spec.iter()):
            raise RuntimeError('Missing matching CANopen runtime dependency.')
        parser = analyzer.read('analyzers/dotnet/cs/EdsDcfNet.dll')

    if args.sdk:
        (work / 'global.json').write_text(json.dumps({'sdk': {'version': args.sdk, 'rollForward': 'disable'}}))
    (work / 'NuGet.Config').write_text(f'''<configuration>
  <packageSources>
    <clear />
    <add key="packed" value={quoteattr(str(feed))} />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="packed"><package pattern="CanKit.Pro.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>''', encoding='utf-8')
    packages = work / 'obj/packages'
    project = work / 'Consumer.csproj'
    source = work / 'Program.cs'
    for fixture in ('Vendor.eds', 'Commissioned.dcf'):
        shutil.copyfile(FIXTURES / fixture, work / fixture)
    (work / 'Ignored.eds').write_text('invalid', encoding='utf-8')

    def run(*cmd):
        subprocess.run(cmd, cwd=work, check=True)

    def restore(reference):
        project.write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks>
    <OutputType Condition="'$(TargetFramework)' == 'net10.0'">Exe</OutputType>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <CheckForOverflowUnderflow>true</CheckForOverflowUnderflow>
    <UseSharedCompilation>false</UseSharedCompilation>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="{reference}" Version="[{version}]" />
    <AdditionalFiles Include="Vendor.eds" CanKitGenerate="true" CanKitNamespace="Devices" CanKitClass="Sensor" />
    <AdditionalFiles Include="Commissioned.dcf" CanKitGenerate="true" CanKitNamespace="Devices" />
    <AdditionalFiles Include="Ignored.eds" />
  </ItemGroup>
</Project>''', encoding='utf-8')
        run('dotnet', 'restore', '--packages', str(packages))

    def reject(*messages):
        failed = subprocess.run(['dotnet', 'build', '--no-restore', '-f', 'net10.0'], cwd=work,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        if failed.returncode == 0 or any(m not in failed.stdout for m in messages):
            raise RuntimeError(f'Expected diagnostics {messages}\n{failed.stdout}')

    run('dotnet', '--version')
    source.write_text(PROGRAM, encoding='utf-8')
    restore(RUNTIME)
    reject('CS0246', 'Devices')
    restore(GENERATOR)
    parser_version, = parser_versions
    parser_dir = packages / 'edsdcfnet' / parser_version
    if parser != (parser_dir / 'lib/netstandard2.0/EdsDcfNet.dll').read_bytes():
        raise RuntimeError('Analyzer and runtime parser versions differ.')
    targets = json.loads((work / 'obj/project.assets.json').read_text(encoding='utf-8'))['targets']
    standard = targets.get('netstandard2.0') or targets['.NETStandard,Version=v2.0']
    if standard[f'EdsDcfNet/{parser_version}'].get('dependencies'):
        raise RuntimeError('Review new EdsDcfNet dependencies for the analyzer package.')
    run('dotnet', 'build', '--no-restore')
    if args.msbuild:
        run(args.msbuild, 'Consumer.csproj', '/t:Rebuild')
    subprocess.run(['dotnet', 'Consumer.dll'], cwd=work / 'bin/Debug/net10.0', check=True,
                   env={**os.environ, 'DOTNET_ROLL_FORWARD': 'Major'})
    source.write_text(PROGRAM + '''
class Invalid
{
    void Access(Sensor.Peer peer)
    {
        peer.WriteTemperatureAsync(0);
        peer.ReadCommandAsync();
    }
}
''', encoding='utf-8')
    reject('CS1061', 'WriteTemperatureAsync', 'ReadCommandAsync')
    source.write_text(PROGRAM, encoding='utf-8')
    if args.publish:
        rid = json.loads(subprocess.check_output(
            ['dotnet', 'msbuild', '-getProperty:NETCoreSdkRuntimeIdentifier', '-getProperty:MSBuildVersion'],
            cwd=work, text=True))['Properties']['NETCoreSdkRuntimeIdentifier']
        for mode in ('PublishTrimmed', 'PublishAot'):
            output = work / 'bin' / mode
            run('dotnet', 'publish', '-c', 'Release', '-f', 'net10.0', '-r', rid, '--self-contained',
                '--disable-build-servers', '-p:TargetFrameworks=net10.0',
                f'-p:{mode}=true', f'-p:RestorePackagesPath={packages}', '-o', str(output))
            subprocess.run([str(output / ('Consumer.exe' if os.name == 'nt' else 'Consumer'))], cwd=output, check=True)


if __name__ == '__main__':
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('feed', type=Path)
    cli.add_argument('--sdk', help='Pin an exact consumer SDK in global.json')
    cli.add_argument('--msbuild', help='Also rebuild with Visual Studio MSBuild.exe')
    cli.add_argument('--publish', action='store_true', help='Publish and run trimmed and NativeAOT binaries')
    with tempfile.TemporaryDirectory() as directory:
        verify(cli.parse_args(), Path(directory))
