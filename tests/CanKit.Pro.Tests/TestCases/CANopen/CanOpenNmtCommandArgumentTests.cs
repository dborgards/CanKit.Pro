using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Nmt;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>
/// FR-CO-007, #768: what <see cref="ICanOpenNode.SendNmtCommandAsync"/> takes. CiA 301 v4.2.0
/// §7.2.8.3.1 defines five command specifiers, and a node-ID of 0 for all devices or 1 to 127 for
/// one. Anything else is refused before a frame exists.
/// </summary>
public sealed class CanOpenNmtCommandArgumentTests
{
    private const byte Device = 0x11;

    private sealed class Rig : IDisposable
    {
        private readonly StarvedReaderBusService _service = new();
        private readonly List<string> _commands = new();

        internal CanOpenNode Node { get; }

        private Rig(CanOpenNodeOptions options)
        {
            Node = new CanOpenNode(_service, Device, options, ownsService: false, new ManualTimeSource());
            _service.ConfirmSendAsync = (frame, _) =>
            {
                if (frame.ID == CanOpenCobId.NmtCommand)
                    lock (_commands) _commands.Add(Convert.ToHexString(frame.Data.Span));
                return Task.FromResult(new CanKit.Pro.RawCan.TxConfirmation { Confirmed = true });
            };
        }

        internal static async Task<Rig> StartAsync(CanOpenNodeOptions? options = null)
        {
            var rig = new Rig(options ?? new CanOpenNodeOptions());
            await CanOpenTransmitBarrier.DrainHeartbeatAsync(rig.Node);
            return rig;
        }

        // Every node control frame the bus took, once nothing the node decided is still on its way.
        internal async Task<string[]> SentAsync()
        {
            await CanOpenTransmitBarrier.DrainAsync(Node);
            lock (_commands) return _commands.ToArray();
        }

        public void Dispose()
        {
            Node.Dispose();
            _service.Dispose();
        }
    }

    public static TheoryData<NmtCommand, byte, string> Valid()
    {
        var data = new TheoryData<NmtCommand, byte, string>();
        var commands = new[]
        {
            (NmtCommand.Start, "01"), (NmtCommand.Stop, "02"), (NmtCommand.EnterPreOperational, "80"),
            (NmtCommand.ResetNode, "81"), (NmtCommand.ResetCommunication, "82"),
        };
        // 0 addresses all devices; 1 and 127 are the ends of the range for one. 12h is another device.
        foreach (var (command, specifier) in commands)
        {
            foreach (byte node in new byte[] { 0, 1, 0x12, 127 })
                data.Add(command, node, $"{specifier}{node:X2}");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public async Task A_Command_Of_The_Specification_Is_Sent_With_Its_Specifier_And_Node_Id(NmtCommand command, byte node, string frame)
    {
        using var rig = await Rig.StartAsync();

        await rig.Node.SendNmtCommandAsync(command, node);

        (await rig.SentAsync()).Should().Equal(frame);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(200)]
    [InlineData(255)]
    public async Task A_Node_Id_Above_127_Is_Refused_And_Nothing_Is_Sent(byte node)
    {
        using var rig = await Rig.StartAsync();

        var refused = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rig.Node.SendNmtCommandAsync(NmtCommand.Start, node); });

        refused.ParamName.Should().Be("targetNodeId");
        refused.ActualValue.Should().Be(node);
        (await rig.SentAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x03)]
    [InlineData(0x7F)]
    [InlineData(0x83)]
    [InlineData(0xFF)]
    public async Task A_Command_Specifier_Outside_The_Specification_Is_Refused_And_Nothing_Is_Sent(byte specifier)
    {
        using var rig = await Rig.StartAsync();

        var refused = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rig.Node.SendNmtCommandAsync((NmtCommand)specifier, 0x12); });

        refused.ParamName.Should().Be("command");
        (await rig.SentAsync()).Should().BeEmpty();
    }

    /// <summary>With the NMT inhibit time the command goes through a queue; it is refused before it gets there.</summary>
    [Fact]
    public async Task The_Arguments_Are_Checked_With_The_Inhibit_Queue_As_Well()
    {
        using var rig = await Rig.StartAsync(new CanOpenNodeOptions { EnableNmtInhibit = true });

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rig.Node.SendNmtCommandAsync(NmtCommand.Start, 128); })
            .ParamName.Should().Be("targetNodeId");
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rig.Node.SendNmtCommandAsync((NmtCommand)0x03, 0x12); })
            .ParamName.Should().Be("command");
        await rig.Node.SendNmtCommandAsync(NmtCommand.Stop, 127);

        (await rig.SentAsync()).Should().Equal("027F");
    }
}
