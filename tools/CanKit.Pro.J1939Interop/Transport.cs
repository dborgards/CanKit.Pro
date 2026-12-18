using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.J1939;

namespace CanKit.Pro.J1939Interop;

internal sealed class Transport(IJ1939Node node, Trace trace, string device, CancellationToken token)
{
    // Three TP.DTs, with a partial last packet. Include both zero and 0xFF in the data.
    private static readonly byte[] Payload = Convert.FromHexString("00112233445566778899AABBCCDDEEFF10203040");

    public async Task CheckAsync(string directory)
    {
        var path = Path.Combine(directory, "payload.bin");
        File.WriteAllBytes(path, Payload);
        await TransferAsync("BAM", 0xFF42, 0xFF, 0xFF, path);
        await TransferAsync("RTS/CTS", 0xEF00, 0x81, 0x80, path);
    }

    // FR-J1939-006 and FR-TP-030, FR-TP-031, FR-TP-033.
    private async Task TransferAsync(string mode, uint pgn, byte toLinux, byte toCanKit, string path)
    {
        Task Marker(byte value) => node.SendAsync(new J1939Message(pgn, new byte[] { value },
            destinationAddress: toLinux), token);
        uint markerId = toLinux == 0xFF ? 0xFF4280u : 0xEF8180u;

        using (var receiver = new CanUtils("j1939cat", "-r", "-B", $"{device}:0x81,0x{pgn:X}"))
        {
            var output = receiver.Output.BaseStream;
            await WaitForReceiverAsync(output, Marker);
            await trace.UntilAsync(markerId, [0xA2], token);

            await node.SendAsync(new J1939Message(pgn, Payload, destinationAddress: toLinux), token);
            await Marker(0xA3);
            var actual = new byte[Payload.Length + 1];
            await output.ReadExactlyAsync(actual, token);
            if (!actual.AsSpan(0, Payload.Length).SequenceEqual(Payload) || actual[^1] != 0xA3)
                throw new InvalidDataException($"Linux reassembly plus marker: {Convert.ToHexString(actual)}");
            await CheckWireAsync(0x80, toLinux);
            (await trace.NextAsync(token)).Expect(markerId, [0xA3]);
        }
        Console.WriteLine($"PASS {mode} CanKit.Pro -> Linux");

        await ReceiveAsync(pgn, toCanKit, path);
        await Marker(0xA3);
        await CheckWireAsync(0x81, toCanKit);
        (await trace.NextAsync(token)).Expect(markerId, [0xA3]);
        Console.WriteLine($"PASS {mode} Linux -> CanKit.Pro");
    }

    // Probe until j1939cat is bound. It streams datagrams without boundaries.
    // Drain any extra probes up to A2 and require A3 immediately after the payload.
    private async Task WaitForReceiverAsync(Stream output, Func<byte, Task> marker)
    {
        var value = new byte[1];
        var ready = output.ReadExactlyAsync(value, token).AsTask();
        do
        {
            await marker(0xA1);
        } while (await Task.WhenAny(ready, Task.Delay(50, token)) != ready);
        await ready;
        await marker(0xA2);
        while (value[0] == 0xA1) await output.ReadExactlyAsync(value, token);
        if (value[0] != 0xA2) throw new InvalidDataException("Unexpected j1939cat probe response.");
    }

    private async Task ReceiveAsync(uint pgn, byte target, string path)
    {
        var received = new TaskCompletionSource<J1939Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(object? sender, J1939Message message)
        {
            if (message.Pgn == pgn) received.TrySetResult(message);
        }

        node.MessageReceived += Receive;
        try
        {
            using var sender = new CanUtils("j1939cat", "-B", "-i", path, $"{device}:0x81", $":0x{target:X2},0x{pgn:X}");
            await sender.EnsureSuccessAsync(token);
            var message = await received.Task.WaitAsync(token);
            if (message.SourceAddress != 0x81 || message.DestinationAddress != target ||
                !message.Payload.Span.SequenceEqual(Payload))
                throw new InvalidDataException($"CanKit.Pro reassembly: {message.SourceAddress:X2} -> " +
                    $"{message.DestinationAddress:X2} {Convert.ToHexString(message.Payload.Span)}");
        }
        finally
        {
            node.MessageReceived -= Receive;
        }
    }

    private async Task CheckWireAsync(byte source, byte destination)
    {
        uint forward = (uint)(destination << 8 | source);
        uint reverse = (uint)(source << 8 | destination);
        bool bam = destination == 0xFF;
        var announcement = await trace.NextAsync(token);
        if (bam)
        {
            announcement.Expect(0xEC0000 | forward, [0x20, 20, 0, 3, 0xFF, 0x42, 0xFF, 0]);
        }
        else
        {
            // Different senders advertise different limits. Both must permit this block.
            if (announcement.Data.Length != 8 || announcement.Data[4] < 3)
                throw new InvalidDataException($"Invalid RTS for a three-packet block: {announcement}");
            announcement.Expect(0xEC0000 | forward, [0x10, 20, 0, 3, announcement.Data[4], 0, 0xEF, 0]);
            (await trace.NextAsync(token)).Expect(0xEC0000 | reverse, [0x11, 3, 1, 0xFF, 0xFF, 0, 0xEF, 0]);
        }
        (await trace.NextAsync(token)).Expect(0xEB0000 | forward, [1, .. Payload[..7]]);
        (await trace.NextAsync(token)).Expect(0xEB0000 | forward, [2, .. Payload[7..14]]);
        (await trace.NextAsync(token)).Expect(0xEB0000 | forward, [3, .. Payload[14..], 0xFF]);
        if (!bam)
            (await trace.NextAsync(token)).Expect(0xEC0000 | reverse, [0x13, 20, 0, 3, 0xFF, 0, 0xEF, 0]);
    }
}
