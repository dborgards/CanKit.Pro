using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;
using CanKit.Core.Exceptions;
using CanKit.Pro.Addressing;
using CanKit.Pro.J1939;
using CanKit.Pro.RawCan;

namespace CanKit.Pro.J1939Interop;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("NOT RUN: Linux with SocketCAN, vcan and CAN_J1939 is required.");
            return 2;
        }

        string device = args.Length == 0 ? "vcan0" : args[0];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            if (args.Length > 1 || device.Length == 0 || !device.All(char.IsAsciiLetterOrDigit))
                throw new ArgumentException("Usage: CanKit.Pro.J1939Interop [vcan0]");
            await CheckInterfaceAsync(device, stop.Token);
            var directory = Directory.CreateDirectory($"artifacts/j1939-interop/{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
            Console.WriteLine($"Linux {File.ReadAllText("/proc/sys/kernel/osrelease").Trim()}, {device}, traces in {directory.FullName}");
            using var bus = CanBus.Open($"socketcan://{device}", cfg => cfg.SetProtocolMode(CanProtocolMode.Can20));
            using var service = new CanBusService(bus);

            await new InteropTests(service, device, directory.FullName, stop.Token).RunAsync();
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationCanceledException
            or IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception
            or DllNotFoundException or CanKitException or JsonException or FormatException)
        {
            Console.Error.WriteLine($"FAIL: {ex}");
            return 1;
        }
    }

    private static async Task CheckInterfaceAsync(string device, CancellationToken token)
    {
        using var ip = new CanUtils("ip", "-details", "-json", "link", "show", "dev", device);
        var json = await ip.Output.ReadToEndAsync(token);
        await ip.EnsureSuccessAsync(token);
        using var links = JsonDocument.Parse(json);
        var link = links.RootElement[0];
        if (!link.TryGetProperty("linkinfo", out var info) ||
            !info.TryGetProperty("info_kind", out var kind) || kind.GetString() != "vcan" ||
            !link.GetProperty("flags").EnumerateArray().Any(flag => flag.GetString() == "UP"))
            throw new InvalidOperationException($"Expected an up, dedicated vcan interface, got {device}.");
    }
}

internal sealed class InteropTests(ICanBusService service, string device, string directory, CancellationToken token)
{
    private const byte Preferred = 0x80;
    private const byte Alternate = 0x81;
    private const ulong Lower = 0x81122334455667F0;
    private const ulong Higher = 0x8212233445566701;

    public async Task RunAsync()
    {
        await ContestAsync("cankit-wins", Lower, Higher, Preferred);
        await ContestAsync("linux-wins", Higher, Lower, Alternate);
        await ContestAsync("cannot-claim", Higher, Lower, null);
    }

    // FR-J1939-003 and FR-J1939-004. Both NAMEs have the arbitrary-address
    // capable bit set. Disable fallback explicitly for the last contest.
    private async Task ContestAsync(string label, ulong localName, ulong peerName, byte? expected)
    {
        Console.WriteLine($"Running {label}");
        await using var trace = new Trace(device, Path.Join(directory, label + ".log"));
        using var daemon = new CanUtils("j1939acd", "-a", "0x80", "-r", "0x80-0x81", $"{peerName:X16}", device);
        // Let Linux finish its initial survey before creating the conflict. Otherwise
        // j1939acd can pick a free address without ever contesting the preferred one.
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(6));
        var claimed = trace.UntilAsync(0xEEFF80, NameBytes(peerName), startup.Token);
        var exited = daemon.WaitForExitAsync(startup.Token);
        if (await Task.WhenAny(claimed, exited) == exited || claimed.IsCanceled)
            throw new InvalidOperationException("NOT RUN: no initial Linux claim. Check CAN_J1939, j1939acd and candump.");
        await claimed;
        startup.Cancel();

        await using var node = J1939Node.Open(service, new J1939NodeOptions(J1939Name.Decompose(localName))
        {
            EnableArbitraryAddressClaiming = expected.HasValue
        });
        try
        {
            await node.ClaimAddressAsync(Preferred, token);
            if (expected is null) throw new InvalidDataException("The fixed-address claim unexpectedly succeeded.");
        }
        catch (J1939CannotClaimException ex) when (expected is null && ex.PreferredAddress == Preferred)
        {
            // Both the local state and the Cannot Claim on the wire must agree.
        }

        byte peer = expected == Preferred ? Alternate : Preferred;
        (await trace.NextAsync(token)).Expect(0xEEFF80, NameBytes(localName));
        (await trace.NextAsync(token)).Expect(0xEEFF00u | peer, NameBytes(peerName));
        if (expected != Preferred)
            (await trace.NextAsync(token)).Expect(0xEEFF00u | (expected ?? 0xFE), NameBytes(localName));
        var state = expected.HasValue ? J1939ClaimState.Claimed : J1939ClaimState.CannotClaim;
        if (node.Address != expected || node.ClaimState != state)
            throw new InvalidDataException($"Unexpected claim state {node.ClaimState}, address {node.Address:X2}.");
        Console.WriteLine($"PASS {label}: Linux 0x{peer:X2}, CanKit.Pro {node.ClaimState} {node.Address:X2}");

        if (expected != Preferred) return;
        await DiscoverAsync(node, trace);
        await new Transport(node, trace, device, token).CheckAsync(directory);
    }

    private static byte[] NameBytes(ulong name)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, name);
        return bytes;
    }

    // FR-J1939-005. Address Claimed is consumed internally by the node, so verify
    // reception on its shared CanKit service in addition to the independent trace.
    private async Task DiscoverAsync(IJ1939Node node, Trace trace)
    {
        byte[] request = [0x00, 0xEE, 0x00];
        using (var replies = service.Subscribe(e => e.Frame.IsExtendedFrame && (e.Frame.ID & 0x03FFFFFF) == 0xEEFF81))
        {
            await node.RequestPgnAsync(0xEE00, cancellationToken: token);
            (await trace.NextAsync(token)).Expect(0xEAFF80, request);
            (await trace.NextAsync(token)).Expect(0xEEFF81, NameBytes(Higher));
            if (!await replies.WaitToReadAsync(token) || !replies.TryRead(out var reply) ||
                !reply.Frame.Data.Span.SequenceEqual(NameBytes(Higher)))
                throw new InvalidDataException("CanKit.Pro did not receive Linux's NAME at 0x81.");
        }
        Console.WriteLine("PASS CanKit.Pro discovered Linux");

        var path = Path.Join(directory, "request.bin");
        File.WriteAllBytes(path, request);
        using var sender = new CanUtils("j1939cat", "-B", "-i", path, $"{device}:0x81", ":0xff,0xea00");
        await sender.EnsureSuccessAsync(token);
        (await trace.NextAsync(token)).Expect(0xEAFF81, request);
        // j1939acd also answers its own host's global request.
        var answer = await trace.NextAsync(token);
        if (answer.Id == 0xEEFF81) answer = await trace.NextAsync(token);
        answer.Expect(0xEEFF80, NameBytes(Lower));
        Console.WriteLine("PASS Linux requested CanKit.Pro's address and NAME");
    }
}
