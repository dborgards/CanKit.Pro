using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Pro.J1939Interop;

// can-utils writes diagnostics to stderr. Keep stdout binary for j1939cat -r.
internal sealed class CanUtils : IDisposable
{
    private readonly Process _process;

    public CanUtils(string command, params string[] arguments)
    {
        var start = new ProcessStartInfo(command) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        _process = Process.Start(start) ?? throw new IOException($"Could not start {command}.");
    }

    public StreamReader Output => _process.StandardOutput;

    public Task WaitForExitAsync(CancellationToken token) => _process.WaitForExitAsync(token);

    public async Task EnsureSuccessAsync(CancellationToken token)
    {
        await WaitForExitAsync(token);
        if (_process.ExitCode != 0)
            throw new IOException($"{_process.StartInfo.FileName} exited with status {_process.ExitCode}.");
    }

    public void Dispose()
    {
        if (!_process.HasExited) _process.Kill();
        _process.WaitForExit();
        _process.Dispose();
    }
}
