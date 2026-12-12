using System.Threading.Tasks;
using CanKit.Pro.CANopen;
using CanKit.Pro.CANopen.Cia410;
using CanKit.Pro.CANopen.Safety;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia410;

public sealed class Cia410DeviceTests
{
    internal sealed class Rig : CanOpenProfileRig
    {
        public Rig(Cia410Configuration c) : this(new Cia410Device(c)) { }
        private Rig(Cia410Device d) : base("cia410", Cia410Device.AddTo(WritablePdoRecords, d), null) { Device = d; }
        public Cia410Device Device { get; }
    }

    [Fact]
    public async Task DefaultPdoIsSynchronousAndPresetAccountsForDifferentialOffset()
    {
        using var rig = new Rig(new Cia410Configuration());
        Assert.Equal(1, await rig.ReadU8Async(0x1800, 2));
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 1000);
        await rig.FenceAsync();
        await rig.WriteI16Async(0x6014, 0, 30);
        await rig.WriteU8Async(0x6011, 0, 2);
        await rig.WriteI16Async(0x6012, 0, 200);
        Assert.Equal(-830, await rig.ReadI16Async(0x6013, 0));
        Assert.Equal(200, await rig.ReadI16Async(0x6010, 0));
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 1010);
        await rig.FenceAsync();
        Assert.Equal(210, await rig.ReadI16Async(0x6010, 0));
        await rig.WriteU8Async(0x6011, 0, 0);
        Assert.Equal(1010, await rig.ReadI16Async(0x6010, 0));
    }

    [Fact]
    public async Task SafetyRequiresApplicationAndCommunicationSignatures()
    {
        using var rig = new Rig(new Cia410Configuration { Safety = true });
        rig.Device.ConfigureSafety(rig.Node);
        rig.Node.Safety().CommitSafetyConfiguration();
        Assert.False(rig.Device.IsSafetyValid);
        await rig.WriteU16Async(0x63FF, 1, Cia410Safety.ComputeSignature(Cia410Class.C1, 0, 0, 0, 0));
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        Assert.True(rig.Device.IsSafetyValid);
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, -1234);
        await rig.FenceAsync();
        Assert.Equal(0x2E, await rig.ReadU8Async(0x6210, 1));
        Assert.Equal(0xD1, await rig.ReadU8Async(0x6211, 1));
        await rig.WriteI16Async(0x6200, 1, 20);
        Assert.False(rig.Device.IsSafetyValid);
        Assert.Equal(0, await rig.ReadU8Async(0x63FE, 0));
    }

    [Fact]
    public async Task OverflowRaisesProfileErrorAndRecoveryClearsIt()
    {
        using var rig = new Rig(new Cia410Configuration());
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 40000);
        await rig.FenceAsync();
        Assert.Equal(0x21, (await rig.ReadU8Async(0x1001, 0)) & 0x21);
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 10);
        await rig.FenceAsync();
        Assert.Equal(0, (await rig.ReadU8Async(0x1001, 0)) & 0x21);
    }
    [Theory]
    [InlineData(Cia410Class.C1)]
    [InlineData(Cia410Class.C2)]
    [InlineData(Cia410Class.C3)]
    [InlineData(Cia410Class.C4)]
    public async Task EveryClassHasIndependentSafetyBytesAndCrc(Cia410Class kind)
    {
        var c = new Cia410Configuration { Class = kind, Safety = true };
        using var rig = new Rig(c);
        rig.Device.ConfigureSafety(rig.Node);
        rig.Node.Safety().CommitSafetyConfiguration();
        await rig.WriteU16Async(0x63FF, 1, Cia410Safety.ComputeSignature(kind, 0, 0, 0, 0));
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, -1);
        if (c.HasLateral) rig.Device.SetMeasurement(Cia410Axis.Lateral, 0x1234);
        await rig.FenceAsync();
        var index = c.Is32Bit ? (ushort)0x6310 : (ushort)0x6210;
        Assert.True(rig.Device.IsSafetyValid);
        Assert.True(rig.Od.TryGet(index, 1, out var entry));
        Assert.False(entry.PdoMappable);
        Assert.True(entry.SrdoMappable);
        Assert.Equal(255, await rig.ReadU8Async(index, 1));
        Assert.Equal(0, await rig.ReadU8Async((ushort)(index + 1), 1));
        await rig.StartAsync();
        await rig.Node.Safety().TriggerSrdoAsync(1);
        await rig.WaitForCountAsync(0x121, 1);
        Assert.Equal((byte)255, rig.Payloads(0x121)[0][0]);
        await rig.WaitForCountAsync(0x122, 1);
        Assert.Equal((byte)0, rig.Payloads(0x122)[0][0]);
        var refused = await rig.DownloadU8Async(0x6200, c.Is32Bit ? (byte)7 : (byte)5, 2);
        Assert.Equal((byte)0x80, refused[0]);
    }

    [Fact]
    public async Task TemperatureInversionAndSensorFailure()
    {
        using var rig = new Rig(new Cia410Configuration { Class = Cia410Class.C2, PdoMapping = Cia410PdoMapping.Special1, Resolution = 10 });
        rig.Device.SetMeasurement(Cia410Axis.Lateral, 12345);
        rig.Device.SetTemperature(-20);
        await rig.FenceAsync();
        await rig.WriteU8Async(0x6021, 0, 1);
        Assert.Equal(-1234, await rig.ReadI16Async(0x6020, 0));
        Assert.Equal(-20, await rig.ReadI16Async(0x6511, 0));
        rig.Device.SetSensorDefect(Cia410Axis.Lateral, true);
        await rig.FenceAsync();
        Assert.Equal(0x21, await rig.ReadU8Async(0x1001, 0));
        rig.Device.SetSensorDefect(Cia410Axis.Lateral, false);
        await rig.FenceAsync();
        Assert.Equal(0, await rig.ReadU8Async(0x1001, 0));
        Assert.Equal(0x80, (await rig.DownloadU16Async(0x6000, 0, 2))[0]);
        Assert.Equal(0x80, (await rig.DownloadU8Async(0x6021, 0, 4))[0]);
    }

    [Fact]
    public async Task PresetWhoseOffsetCannotBeRepresentedIsRefusedWithoutChangingThePreset()
    {
        using var rig = new Rig(new Cia410Configuration());
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, short.MaxValue);
        await rig.FenceAsync();
        var response = await rig.DownloadI16Async(0x6012, 0, short.MinValue);
        Assert.Equal(0x80, response[0]);
        Assert.Equal(0, await rig.ReadI16Async(0x6012, 0));
    }

    [Fact]
    public async Task InvalidApplicationAndCorruptedInverseSuppressSafetyFrames()
    {
        using var rig = new Rig(new Cia410Configuration { Safety = true });
        rig.Device.ConfigureSafety(rig.Node);
        rig.Node.Safety().CommitSafetyConfiguration();
        await rig.WriteU8Async(0x1029, 3, 1); // Keep Operational, so the application gate itself is exercised.
        await rig.StartAsync();
        await rig.Node.Safety().TriggerSrdoAsync(1);
        await rig.DrainAsync();
        Assert.Equal(0, rig.Count(0x121));
        await rig.EnterPreOperationalAsync();
        Assert.Equal(0x80, (await rig.DownloadU8Async(0x63FE, 0, 0xA5))[0]);
        Assert.Equal(0x80, (await rig.DownloadU8Async(0x6200, 7, 0))[0]);
        await rig.WriteU16Async(0x63FF, 1, Cia410Safety.ComputeSignature(Cia410Class.C1, 0, 0, 0, 0));
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        await rig.StartAsync();
        await rig.Node.Safety().TriggerSrdoAsync(1);
        await rig.WaitForCountAsync(0x122, 1);
        rig.Device.SetSensorDefect(Cia410Axis.Longitudinal, true);
        await rig.FenceAsync();
        await rig.Node.Safety().TriggerSrdoAsync(1);
        await rig.DrainAsync();
        Assert.Equal(1, rig.Count(0x121));
        rig.Device.SetSensorDefect(Cia410Axis.Longitudinal, false);
        await rig.FenceAsync();
        rig.Advance(System.TimeSpan.FromMilliseconds(25));
        await rig.WaitForCountAsync(0x122, 2);
        await rig.DrainAsync();
        int beforeCorruption = rig.Count(0x121);
        Assert.True(rig.Od.TryGet(0x6211, 1, out var inverted));
        await rig.Node.PostToActorAsync(() => inverted.SetRawValue(new byte[] { 0 }));
        await rig.Node.Safety().TriggerSrdoAsync(1);
        await rig.DrainAsync();
        Assert.Equal(beforeCorruption, rig.Count(0x121));
        Assert.Equal(SrdoInvalidReason.Mismatch, rig.Node.Safety().GetSrdoState(1).Reason);
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 1);
        await rig.FenceAsync();
        rig.Advance(System.TimeSpan.FromMilliseconds(25));
        await rig.WaitForCountAsync(0x122, beforeCorruption + 1);
    }

    [Fact]
    public async Task SafetyPresetScalesBothAxesAndResetInvalidatesAcknowledgement()
    {
        using var rig = new Rig(new Cia410Configuration { Class = Cia410Class.C4, Safety = true });
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 1000);
        rig.Device.SetMeasurement(Cia410Axis.Lateral, 2000);
        await rig.FenceAsync();
        await rig.WriteI32Async(0x6200, 3, 10);
        await rig.WriteI32Async(0x6200, 4, 20);
        await rig.WriteU8Async(0x6200, 7, 2);
        await rig.WriteU8Async(0x6200, 8, 2);
        await rig.WriteU16Async(0x63FF, 1, Cia410Safety.ComputeSignature(Cia410Class.C4, 10, 20, 2, 2));
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        Assert.Equal(10, await rig.ReadU8Async(0x6310, 1));
        Assert.Equal(20, await rig.ReadU8Async(0x6320, 1));
        await rig.SaveAsync();
        await rig.ResetAsync(CanKit.Pro.CANopen.Nmt.NmtCommand.ResetNode);
        Assert.False(rig.Device.IsSafetyValid);
    }

    [Fact]
    public async Task CommunicationErrorDefaultMatches410C()
    {
        using var rig = new Rig(new Cia410Configuration());
        Assert.Equal(1, await rig.ReadU8Async(0x1029, 1));
        Assert.Equal(0, await rig.ReadU8Async(0x1029, 2));
        Assert.Equal(0, await rig.ReadU8Async(0x1029, 3));
    }

    [Fact]
    public async Task MandatoryIdentityHasAllFourFields()
    {
        using var rig = new Rig(new Cia410Configuration());
        Assert.Equal(4, await rig.ReadU8Async(0x1018, 0));
        for (byte subindex = 1; subindex <= 4; subindex++) Assert.Equal(0u, await rig.ReadU32Async(0x1018, subindex));
    }

    [Fact]
    public async Task SyncFaultUsesItsOwnErrorBehaviorAndClearsIndependently()
    {
        using var rig = new Rig(new Cia410Configuration());
        await rig.StartAsync();
        rig.Device.SetSyncError(true);
        await rig.WaitForStateAsync(CanKit.Pro.CANopen.Nmt.NmtState.PreOperational);
        Assert.Equal(0x11, await rig.ReadU8Async(0x1001, 0));
        rig.Device.SetSyncError(false);
        await rig.FenceAsync();
        Assert.Equal(0, await rig.ReadU8Async(0x1001, 0));
    }

    [Fact]
    public async Task ResolutionChangesRequireSafeStateAndInvalidateSafetyAcknowledgement()
    {
        using var rig = new Rig(new Cia410Configuration { Safety = true });
        await rig.WriteU16Async(0x63FF, 1, Cia410Safety.ComputeSignature(Cia410Class.C1, 0, 0, 0, 0));
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        await rig.StartAsync();
        Assert.Equal(0x80, (await rig.DownloadU16Async(0x6000, 0, 10))[0]);
        await rig.EnterPreOperationalAsync();
        await rig.WriteU16Async(0x6000, 0, 10);
        await rig.FenceAsync();
        Assert.False(rig.Device.IsSafetyValid);
        Assert.Equal(0, await rig.ReadU8Async(0x63FE, 0));
    }

    private sealed class MultiSafetyRig : CanOpenProfileRig
    {
        public MultiSafetyRig() : this(new Cia410Device(new Cia410Configuration { Safety = true }),
            new Cia410Device(new Cia410Configuration { Safety = true, LogicalDevice = 1 }))
        { }
        private MultiSafetyRig(Cia410Device first, Cia410Device second)
            : base("cia410-two-safety-apps", Cia410Device.AddTo(Cia410Device.AddTo(WritablePdoRecords, first), second), null) { }
    }

    [Fact]
    public async Task SeparateInverseRequiresItsOwnApplicationToBeValid()
    {
        using var rig = new MultiSafetyRig();
        var mapping = new SrdoMapping()
            .Add(new CanKit.Pro.CANopen.Pdo.PdoMappingEntry(0x6210, 1, 8),
                new CanKit.Pro.CANopen.Pdo.PdoMappingEntry(0x6A11, 1, 8));
        rig.Node.Safety().ConfigureSrdoProducer(1, mapping, System.TimeSpan.FromMilliseconds(25));
        rig.Node.Safety().CommitSafetyConfiguration();
        var signature = Cia410Safety.ComputeSignature(Cia410Class.C1, 0, 0, 0, 0);
        await rig.WriteU16Async(0x63FF, 1, signature);
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        await rig.StartAsync();
        await rig.Node.Safety().TriggerSrdoAsync(1);
        await rig.DrainAsync();
        Assert.Equal(0, rig.Count(0x121));

        await rig.EnterPreOperationalAsync();
        await rig.WriteU16Async(0x6BFF, 1, signature);
        await rig.WriteU8Async(0x6BFE, 0, 0xA5);
        await rig.StartAsync();
        await rig.Node.Safety().TriggerSrdoAsync(1);
        await rig.WaitForCountAsync(0x122, 1);
        Assert.Equal((byte)0, rig.Payloads(0x121)[0][0]);
        Assert.Equal((byte)255, rig.Payloads(0x122)[0][0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolutionChangeOrResetRequiresFreshSafetyCalibrationBeforeAcknowledgement(bool reset)
    {
        using var rig = new Rig(new Cia410Configuration { Safety = true });
        rig.Device.SetMeasurement(Cia410Axis.Longitudinal, 1000);
        await rig.FenceAsync();
        await rig.WriteU8Async(0x6200, 5, 2);
        await rig.WriteI16Async(0x6200, 1, 0);
        var signature = Cia410Safety.ComputeSignature(Cia410Class.C1, 0, 0, 2, 0);
        await rig.WriteU16Async(0x63FF, 1, signature);
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        if (reset)
        {
            await rig.ResetAsync(CanKit.Pro.CANopen.Nmt.NmtCommand.ResetNode);
            await rig.WriteU8Async(0x6200, 5, 2);
        }
        else await rig.WriteU16Async(0x6000, 0, 10);
        await rig.WriteU16Async(0x63FF, 1, signature);
        Assert.Equal(0x80, (await rig.DownloadU8Async(0x63FE, 0, 0xA5))[0]);
        Assert.False(rig.Device.IsSafetyValid);
        await rig.WriteI16Async(0x6200, 1, 0);
        await rig.WriteU16Async(0x63FF, 1, signature);
        await rig.WriteU8Async(0x63FE, 0, 0xA5);
        Assert.True(rig.Device.IsSafetyValid);
        Assert.Equal(0, await rig.ReadU8Async(0x6210, 1));
        Assert.Equal(0, await rig.ReadU8Async(0x6210, 2));
    }

}
