using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace CanKit.Pro.J1939Interop;

// Compare the 18-bit PGN/DA field and SA independently of the stack under test.
// Linux and CanKit.Pro may select different priorities for the same TP frame.
internal readonly record struct Frame(uint Id, byte[] Data)
{
    public bool Matches(uint id, ReadOnlySpan<byte> data) => Id == id && Data.AsSpan().SequenceEqual(data);

    public void Expect(uint id, ReadOnlySpan<byte> data)
    {
        if (!Matches(id, data))
            throw new InvalidDataException($"Expected {id:X8}#{Convert.ToHexString(data)}, got {this} (priority masked).");
    }

    public override string ToString() => $"{Id:X8}#{Convert.ToHexString(Data)}";
}

internal sealed class Trace : IAsyncDisposable
{
    private readonly CanUtils _dump;
    private readonly Channel<Frame> _frames = Channel.CreateUnbounded<Frame>();
    private readonly Task _pump;

    public Trace(string device, string path)
    {
        _dump = new CanUtils("candump", "-L", device);
        _pump = CaptureAsync(path);
    }

    // Drain continuously, including while a node operation is blocked or fails.
    private async Task CaptureAsync(string path)
    {
        try
        {
            using var log = new StreamWriter(path) { AutoFlush = true };
            var output = _dump.Output;
            while (await output.ReadLineAsync() is { } line)
            {
                log.WriteLine(line);
                var frame = line[(line.LastIndexOf(' ') + 1)..];
                if (frame.IndexOf('#') != 8) continue;
                var id = Convert.ToUInt32(frame[..8], 16) & 0x03FFFFFF;
                _frames.Writer.TryWrite(new Frame(id, Convert.FromHexString(frame[9..])));
            }
        }
        finally
        {
            _frames.Writer.Complete();
        }
    }

    public ValueTask<Frame> NextAsync(CancellationToken token) => _frames.Reader.ReadAsync(token);

    public async Task UntilAsync(uint id, byte[] data, CancellationToken token)
    {
        while (!(await NextAsync(token)).Matches(id, data)) { }
    }

    public async ValueTask DisposeAsync()
    {
        _dump.Dispose();
        await _pump;
    }
}
