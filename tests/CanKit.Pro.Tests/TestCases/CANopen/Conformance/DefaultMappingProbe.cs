using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Nmt;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

internal sealed record DefaultPdo(ushort Index, params uint[] Entries);

internal sealed record IoBlock(ushort Index, byte HighestSubindex, params DefaultPdo[] Pdos);

internal sealed record SdoMismatch(ushort Index, byte Subindex, uint? Expected, uint? Actual, uint? AbortCode);

// For fresh CanKit nodes with expedited SDO uploads. The caller supplies literal addresses,
// group counts and mapping words independently of the configuration and device catalogue.
internal sealed class DefaultMappingProbe(CanOpenProfileRig rig, ITestOutputHelper output)
{
    internal async Task<SdoMismatch?> CheckAsync(ushort typeIndex, uint expectedType, params IoBlock[] blocks)
    {
        await rig.WaitForStateAsync(NmtState.PreOperational);
        var type = await CompareAsync(typeIndex, 0, expectedType, 4);
        if (type != null) return type;
        foreach (var block in blocks)
        {
            var highest = await CompareAsync(block.Index, 0, block.HighestSubindex, 1);
            if (highest != null) return highest;
            var mismatch = await CheckPdosAsync(block.Pdos);
            if (mismatch != null) return mismatch;
        }

        return null;
    }

    internal async Task<SdoMismatch?> CheckPdosAsync(params DefaultPdo[] pdos)
    {
        foreach (var pdo in pdos)
        {
            var mismatch = await CheckPdoAsync(pdo);
            if (mismatch != null) return mismatch;
        }

        return null;
    }

    internal async Task<SdoMismatch?> CheckPdoAsync(DefaultPdo pdo)
    {
        var count = await CompareAsync(pdo.Index, 0, (uint)pdo.Entries.Length, 1);
        if (count != null) return count;
        for (int i = 0; i < pdo.Entries.Length; i++)
        {
            var word = pdo.Entries[i];
            var entry = await CompareAsync(pdo.Index, (byte)(i + 1), word, 4);
            if (entry != null) return entry;

            // CiA 310-1 Table 24, first step. Confirm the application entry exists through
            // the same wire interface. These fixtures have readable, byte-aligned targets.
            var target = await CompareAsync((ushort)(word >> 16), (byte)(word >> 8), null, (byte)word / 8);
            if (target != null) return target;
        }

        return null;
    }

    private async Task<SdoMismatch?> CompareAsync(ushort index, byte sub, uint? expected, int bytes)
    {
        var reply = await UploadAsync(index, sub, bytes);
        if (reply[0] == 0x80)
            return new SdoMismatch(index, sub, expected, null, CanOpenProfileRig.AbortCode(reply));
        if (expected is null) return null;

        uint actual = reply[4];
        for (int i = 1; i < bytes; i++)
            actual |= (uint)reply[4 + i] << (8 * i);
        return actual == expected ? null : new SdoMismatch(index, sub, expected, actual, null);
    }

    private async Task<byte[]> UploadAsync(ushort index, byte sub, int bytes)
    {
        var request = new byte[] { 0x40, (byte)index, (byte)(index >> 8), sub, 0, 0, 0, 0 };
        var reply = await rig.SdoAsync(request);
        output.WriteLine($"{CanOpenProfileRig.SdoRequest:X3} {BitConverter.ToString(request)} -> "
            + $"{CanOpenProfileRig.SdoResponse:X3} {BitConverter.ToString(reply)}");
        reply.Should().HaveCount(8, $"SDO upload of {index:X4}h/{sub:X2}h");
        if (reply[0] != 0x80)
            reply[0].Should().Be((byte)(0x43 | ((4 - bytes) << 2)), $"{index:X4}h/{sub:X2}h has {bytes} byte(s)");
        return reply;
    }
}
