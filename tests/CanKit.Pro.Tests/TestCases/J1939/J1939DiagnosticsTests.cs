using System;
using System.Linq;
using AwesomeAssertions;
using CanKit.Pro.J1939;
using CanKit.Pro.J1939.Diagnostics;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

/// <summary>FR-J1939-073. Wire examples derived directly from the DM1/DM2 field positions.</summary>
public class J1939DiagnosticsTests
{
    [Theory]
    [InlineData(65226u, J1939DiagnosticMessageType.Dm1)]
    [InlineData(65227u, J1939DiagnosticMessageType.Dm2)]
    public void OnlyTheZeroDtcDenotesAnEmptyList(uint pgn, J1939DiagnosticMessageType type)
    {
        var report = Decode(pgn, 0x00, 0xFF, 0, 0, 0, 0, 0xFF, 0xFF);
        report.MessageType.Should().Be(type);
        report.SourceAddress.Should().Be(0x82);
        report.TroubleCodes.Should().BeEmpty();
        report.MalfunctionIndicator.Status.Should().Be(J1939LampStatus.Off);
        report.Protect.FlashStatus.Should().Be(J1939LampFlashStatus.DoNotFlashOrNotAvailable);
    }

    [Fact]
    public void LampPairsRunFromMilToProtectInEachByteIndependently()
    {
        var report = Decode(0xFECA, 0b01_10_11_00, 0b10_00_01_11, 0xBE, 0, 3, 5, 0xFF, 0xFF);
        report.MalfunctionIndicator.Status.Should().Be(J1939LampStatus.On);
        report.MalfunctionIndicator.FlashStatus.Should().Be(J1939LampFlashStatus.Reserved);
        report.RedStop.Status.Should().Be(J1939LampStatus.Reserved);
        report.RedStop.FlashStatus.Should().Be(J1939LampFlashStatus.Slow);
        report.AmberWarning.Status.Should().Be(J1939LampStatus.NotAvailable);
        report.AmberWarning.FlashStatus.Should().Be(J1939LampFlashStatus.Fast);
        report.Protect.Status.Should().Be(J1939LampStatus.Off);
        report.Protect.FlashStatus.Should().Be(J1939LampFlashStatus.DoNotFlashOrNotAvailable);
    }

    [Fact]
    public void SingleDtcKeepsAllNineteenSpnBitsAndOwnsTheRawBytes()
    {
        // A7 = SPN high bits 101 and FMI 00111. The two FF padding bytes are outside the DTC.
        byte[] bytes = { 0x40, 0xFF, 0x34, 0x12, 0xA7, 0x7E, 0xFF, 0xFF };
        var report = Decode(0xFECA, bytes);
        Array.Clear(bytes, 0, bytes.Length);
        report.RawPayload.ToArray().Should().Equal(0x40, 0xFF, 0x34, 0x12, 0xA7, 0x7E, 0xFF, 0xFF);
        var code = Assert.Single(report.TroubleCodes);
        code.Raw.Should().Be(0x7EA71234u);
        code.ConversionMethod.Should().Be(J1939ConversionMethod.Version4);
        code.Spn.Should().Be(0x51234u);
        code.Fmi.Should().Be(7);
        code.OccurrenceCount.Should().Be(126);
    }

    [Fact]
    public void ReassembledDm2KeepsWireOrderAndDistinguishesUnavailableFromZero()
    {
        var report = Decode(0xFECB, 0xFF, 0xFF,
            0xBE, 0, 0x1F, 0,           // SPN 190, FMI 31, count zero
            0x01, 0x02, 0x40, 0x7F,     // SPN 0x20201, FMI 0, count unavailable
            0x34, 0x12, 0xA7, 0x85);    // CM set, count 5, no unique SPN
        report.MessageType.Should().Be(J1939DiagnosticMessageType.Dm2);
        var codes = report.TroubleCodes;
        codes.Should().HaveCount(3);
        codes[0].Spn.Should().Be(190u);
        codes[0].Fmi.Should().Be(31);
        codes[0].OccurrenceCount.Should().Be(0);
        codes[1].Spn.Should().Be(0x20201u);
        codes[1].Fmi.Should().Be(0);
        codes[1].OccurrenceCount.Should().BeNull();
        codes[1].Raw.Should().Be(0x7F400201u);
        codes[2].ConversionMethod.Should().Be(J1939ConversionMethod.AmbiguousLegacy);
        codes[2].Spn.Should().BeNull();
        codes[2].Raw.Should().Be(0x85A71234u);
        codes[2].Fmi.Should().Be(7);
        codes[2].OccurrenceCount.Should().Be(5);
    }

    [Fact]
    public void AllOnesInTheCountByteAloneIsNotPadding()
    {
        var code = Assert.Single(Decode(0xFECA, 0, 0xFF, 0xBE, 0, 1, 0xFF, 0xFF, 0xFF).TroubleCodes);
        code.ConversionMethod.Should().Be(J1939ConversionMethod.AmbiguousLegacy);
        code.OccurrenceCount.Should().BeNull();
        code.Raw.Should().Be(0xFF0100BEu);
    }

    [Theory]
    [InlineData(0xFECCu)]  // DM3
    [InlineData(0x1FECAu)] // different data page
    [InlineData(0xE800u)]  // acknowledgement
    public void UnrelatedPgnIsNotADiagnosticReport(uint pgn) =>
        Reject(pgn, 0, 0xFF, 0, 0, 0, 0, 0xFF, 0xFF);

    [Fact]
    public void RejectsShortFramesAndPartialTpRecordsEvenAfterCompleteDtcs()
    {
        byte[] payload = { 0, 0xFF, 1, 0, 2, 1, 0xFF, 0xFF, 4, 1, 0xFF, 0xFF, 0xFF };
        foreach (int length in Enumerable.Range(0, payload.Length + 1).Except(new[] { 8, 10 }))
            Reject(0xFECA, payload.Take(length).ToArray());
    }

    [Fact]
    public void PaddingAndContradictoryMarkersNeverProduceEmptyOrPartialReports()
    {
        Reject(0xFECA, 0, 0xFF, 0, 0, 0, 0, 0, 0xFF);
        Reject(0xFECA, 0, 0xFF, 1, 0, 2, 1, 0xFF, 0);
        Reject(0xFECB, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);
        Reject(0xFECB, 0, 0xFF, 0, 0, 0, 0, 1, 0, 2, 1);
        Reject(0xFECB, 0, 0xFF, 1, 0, 2, 1, 0, 0, 0, 0);
        Reject(0xFECB, 0, 0xFF, 1, 0, 2, 1, 0xFF, 0xFF, 0xFF, 0xFF);
    }

    [Fact]
    public void OnlyCompleteRecordsWithinTheTpLimitFit()
    {
        // 255 packets of 7 bytes leave room for two lamp bytes and 445 complete DTCs.
        var payload = Enumerable.Repeat((byte)1, 1786).ToArray();
        Reject(0xFECA, payload);
        Decode(0xFECA, payload.Take(1782).ToArray()).TroubleCodes.Should().HaveCount(445);
    }

    private static J1939DiagnosticReport Decode(uint pgn, params byte[] payload)
    {
        Assert.True(J1939Diagnostics.TryDecode(new J1939Message(pgn, payload, sourceAddress: 0x82), out var report));
        return report;
    }

    private static void Reject(uint pgn, params byte[] payload)
    {
        Assert.False(J1939Diagnostics.TryDecode(new J1939Message(pgn, payload), out var report));
        Assert.Null(report);
    }
}
