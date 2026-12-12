using System;
using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia510;
using CanKit.Pro.CANopen.Sdo;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia510;

public sealed class Cia510OptionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void InvalidBoundsAreRejectedByBothEndpoints(int invalid)
    {
        var options = invalid switch
        {
            0 => new Cia510Options { Timeout = TimeSpan.Zero },
            1 => new Cia510Options { Timeout = TimeSpan.FromDays(30) },
            2 => new Cia510Options { MaxTransferBytes = 0 },
            3 => new Cia510Options { MaxTransferBytes = int.MaxValue },
            4 => new Cia510Options { BlockThresholdBytes = 0 },
            5 => new Cia510Options { BlockSize = 0 },
            6 => new Cia510Options { BlockSize = 128 },
            7 => new Cia510Options { MaxBlockRetries = -1 },
            8 => new Cia510Options { MaxConcurrentTransfers = 0 },
            _ => new Cia510Options { MaxConcurrentTransfers = 255 },
        };
        using var node = new Cia510TestNode();
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia510Client(node, null, options));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Cia510Server(node, new ObjectDictionary(), options));
        Assert.Empty(node.Sent);
    }

    [Fact]
    public async Task InvalidModesAndOversizeValuesNeverReachTheBus()
    {
        using var node = new Cia510TestNode();
        using var client = new Cia510Client(node, null, new Cia510Options { MaxTransferBytes = 7 });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.UploadAsync(1, 0x2000, 0, (SdoTransferMode)99));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.DownloadAsync(1, 0x2000, 0, new byte[1], (SdoTransferMode)99));
        var failure = await Assert.ThrowsAsync<SdoAbortException>(() => client.DownloadAsync(1, 0x2000, 0, new byte[8]));
        Assert.Equal((uint)SdoAbortCode.OutOfMemory, failure.AbortCode);
        Assert.Empty(node.Sent);
    }

    [Theory]
    [InlineData(4, 0x23)]
    [InlineData(5, 0x21)]
    [InlineData(127, 0x21)]
    [InlineData(128, 0xC6)]
    public async Task AutoDownloadSelectsTransferAtTheConfiguredBoundary(int size, byte command)
    {
        using var tool = new Cia510TestNode { Address = 200 };
        using var ecu = new Cia510TestNode { Other = tool }; tool.Other = ecu;
        var od = new ObjectDictionary(); od.AddRaw(0x2000, 0, OdDataType.Domain, Array.Empty<byte>());
        using var server = new Cia510Server(ecu, od);
        using var client = new Cia510Client(tool);
        await client.DownloadAsync(42, 0x2000, 0, new byte[size]);
        Assert.Equal(command, tool.Sent[0].Payload.Span[0]);
        Assert.Equal(size, od.ReadRaw(0x2000, 0).Length);
    }
}
