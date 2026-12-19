using System;
using System.IO;
using AwesomeAssertions;
using CanKit.Pro.J1939;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.J1939;

public class J1939DbcTests
{
    internal static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestCases", "J1939", "Fixtures", name));

    [Fact]
    public void Signal_identity_includes_the_message_and_routing_is_separate_from_the_pgn()
    {
        var messages = J1939Dbc.Parse(Fixture("Vehicle.dbc"));
        var eec = messages[0];
        eec.Pgn.Should().Be(0xF004);
        eec.Fields.DestinationAddress.Should().BeNull();
        eec.Fields.Priority.Should().Be(6);
        eec.Fields.SourceAddress.Should().Be(0x80);
        var speed = eec.Signals[0];
        speed.Spn.Should().Be(190);
        speed.Unit.Should().Be("rpm");
        var payload = new byte[8];
        speed.Write(payload, 1500);
        payload.Should().Equal(0, 0, 0, 0xE0, 0x2E, 0, 0, 0);
        speed.Extract(payload).Value.Should().Be(1500);
        speed.WriteIndicator(payload, J1939SpnValueKind.NotAvailable);
        speed.Extract(payload).Raw.Should().Be(0xFFFF);
        speed.Extract(payload).IsNotAvailable.Should().BeTrue();
        speed.WriteRaw(payload, 0xFE23);
        speed.Extract(payload).IsError.Should().BeTrue();

        var vendor = messages[1];
        vendor.Pgn.Should().Be(0xEF00);
        vendor.Fields.DestinationAddress.Should().Be(0x33);
        vendor.Fields.Priority.Should().Be(3);
        vendor.Fields.SourceAddress.Should().Be(0x81);
        var signed = vendor.Signals[0];
        signed.Name.Should().Be(speed.Name);
        signed.Spn.Should().BeNull();
        signed.Unit.Should().Be("°/s");
        payload = new byte[] { 0xA5, 0x80 };
        signed.Write(payload, -2.5);
        payload.Should().Equal(0xC5, 0xBF);
        signed.Extract(payload).Value.Should().Be(-2.5);
        vendor.Signals[1].WriteIndicator(payload, J1939SpnValueKind.Error);
        payload.Should().Equal(0xC6, 0xBF);
    }

    [Theory]
    [InlineData("BO_ 123 Standard: 8 Node", "extended")]
    [InlineData("BO_ 4294967295 Flag: 8 Node", "extended")]
    [InlineData("BO_ 2565817728 Other: 2 Node", "Ambiguous")]
    [InlineData("BO_ 2565866624 Other: 1786 Node", "Payload length")]
    [InlineData("SG_ Value M : 0|4@1+ (1,0) [0|0] \"\" Node", "Multiplex")]
    [InlineData("SG_ Value m1 : 0|4@1+ (1,0) [0|0] \"\" Node", "Multiplex")]
    [InlineData("SG_MUL_VAL_ 2364486529 A B 1-2;", "multiplex")]
    [InlineData("SIG_VALTYPE_ 2364486529 A : 1;", "SIG_VALTYPE_")]
    [InlineData("SG_ Value : 14|3@1+ (1,0) [0|0] \"\" Node", "past")]
    [InlineData("SG_ Value : 7|3@1+ (1,0) [0|0] \"\" Node", "overlaps")]
    [InlineData("SG_ A : 0|1@1+ (1,0) [0|0] \"\" Node", "Duplicate")]
    [InlineData("SG_ B : 0|1@1+ (0,0) [0|0] \"\" Node", "Factor")]
    [InlineData("SG_ B : 0|1@1+ (1e999,0) [0|0] \"\" Node", "finite")]
    [InlineData("SG_ B : 0|1@1+ (1,foo) [0|0] \"\" Node", "finite")]
    [InlineData("SG_ broken", "Expected")]
    [InlineData("BA_ \"SPN\" SG_ 2364486529 Missing 123;", "Unknown")]
    [InlineData("BA_ \"SPN\" SG_ 2364486529 A 524288;", "SPN")]
    public void Invalid_layout_is_located_at_the_offending_declaration(string declaration, string expected)
    {
        const string header = "BO_ 2364486529 Vendor: 2 Node\r\n SG_ A : 5|9@1- (1,0) [0|0] \"\" Node\r\n";
        var error = Assert.Throws<J1939DbcException>(() => J1939Dbc.Parse(header + "  " + declaration, "bad.dbc"));
        error.Message.Should().Contain("bad.dbc(3,").And.Contain(expected);
        error.Column.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public void Motorola_diagnostic_points_to_the_byte_order()
    {
        var error = Assert.Throws<J1939DbcException>(() => J1939Dbc.Parse(Fixture("Invalid.dbc"), "Invalid.dbc"));
        error.Message.Should().Contain("Invalid.dbc(2,21)").And.Contain("Motorola");
    }

    [Fact]
    public void Exact_raw_bits_survive_double_precision_limits()
    {
        var signal = J1939Dbc.Parse(Fixture("Other.dbc"))[1].Signals[0];
        var payload = new byte[8];
        signal.WriteRaw(payload, 0xF123456789ABCDEF);
        signal.Extract(payload).Raw.Should().Be(0xF123456789ABCDEF);
        Assert.Throws<ArgumentOutOfRangeException>(() => signal.Write(payload, Math.Pow(2, 64)));
        signal.Extract(payload).Raw.Should().Be(0xF123456789ABCDEF);
    }

    [Fact]
    public void Spn_assignments_are_explicit_and_never_come_from_defaults()
    {
        const string text = """
            BO_ 2565866624 Engine: 8 Node
             SG_ Speed : 24|16@1+ (1.25e-1,0) [0|0] "rpm" Node
            BA_DEF_DEF_ "SPN" 190;
            """;
        var signal = J1939Dbc.Parse(text)[0].Signals[0];
        signal.Spn.Should().BeNull();
        signal.Factor.Should().Be(0.125);
        const string mapping = "\nBA_ \"SPN\" SG_ 2565866624 Speed 123;";
        J1939Dbc.Parse(text + mapping)[0].Signals[0].Spn.Should().Be(123);
        Assert.Throws<J1939DbcException>(() => J1939Dbc.Parse(text + mapping + mapping))
            .Reason.Should().Contain("Duplicate SPN");
    }

    [Fact]
    public void Vendor_bounds_do_not_reclassify_indicators_or_limit_raw_writes()
    {
        var speed = J1939Dbc.Parse(Fixture("Vehicle.dbc"))[0].Signals[0];
        var payload = new byte[8];
        Assert.Throws<ArgumentOutOfRangeException>(() => speed.Write(payload, 8191.875));
        speed.WriteRaw(payload, 65535);
        speed.Extract(payload).IsNotAvailable.Should().BeTrue();
        Assert.Throws<ArgumentOutOfRangeException>(() => speed.WriteRaw(payload, 65536));
        speed.Extract(payload).Raw.Should().Be(65535);
    }
}
