using System;
using System.Linq;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Lss;
using CanKit.Pro.Tests.Infrastructure.Replay;
using Xunit;
using LssStep = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.LssReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.LssReplay.Observation>;
using State = CanKit.Pro.Tests.TestCases.CANopen.Conformance.LssReplay.Status;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-048. Vectors for the cia305.lss.slave register. The script is the LSS master on 7E5h and
// the NMT master on 000h, the node answers on 7E4h. Every frame is written out from the protocol
// figures and value tables of CiA 305 v3.0.0 clause 7 for the LSS address 11223344h, 55667788h,
// 00010002h, 0A0B0C0Dh. A slave is either configured with node-ID 2Ah or has none (FFh).
public class Cia305LssSlaveReplayTests
{
    private const uint Vendor = 0x11223344, Product = 0x55667788, Revision = 0x00010002, Serial = 0x0A0B0C0D;
    private const byte Own = 0x2A, None = LssReplay.Unconfigured;

    private const string ToConfiguration = "0401000000000000";
    private const string ToWaiting = "0400000000000000";
    private const string SelectiveResponse = "4400000000000000";
    private const string IdentifySlave = "4F00000000000000";
    private const string NonConfiguredSlave = "5000000000000000";
    private const string IdentifyNonConfigured = "4C00000000000000";
    private const string NodeIdOk = "1100000000000000";
    private const string InquireNodeId = "5E00000000000000";

    private static Func<LssReplay> Configured => () => new LssReplay(Own);
    private static Func<LssReplay> Unconfigured => () => new LssReplay(None);
    private static Func<LssReplay> With(LssSlaveOptions options, byte nodeId = Own) => () => new LssReplay(nodeId, options);

    private static Task Run(string rule, string vector, Func<LssReplay> slave, params LssStep[] steps) =>
        ReplayRunner.RunAsync(CanOpenRules.LssSlave, rule, vector, slave, steps);

    private static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    // A command specifier with one UNSIGNED32, least significant byte first, and three reserved bytes.
    private static string U32(byte cs, uint value) => $"{cs:X2}{Le(value)}000000";

    private static LssReplay.Observation Answer(string data) => new LssReplay.Wire(0x7E4, data);

    private static LssReplay.Observation BootUp(byte nodeId) => new LssReplay.Wire(0x700u + nodeId, "00");

    private static LssStep Tx(string request, params string[] responses) =>
        new(new LssReplay.Master(request), responses.Select(Answer).ToArray());

    // A request answered by frames of two kinds: the LSS response and the boot-up message of a
    // slave that has just been given its node-ID. They leave on different paths and the slave does
    // not order them, so the step expects both and leaves their order open (#784).
    private static LssStep TxAny(string request, params LssReplay.Observation[] sent) => new LssStep(new LssReplay.Master(request), sent).InAnyOrder();

    private static LssStep Nmt(string command, params LssReplay.Observation[] sent) => new(new LssReplay.Nmt(command), sent);

    private static LssStep Is(string lss, byte nodeId) => new LssStep(new LssReplay.Inspect(), new State(lss, nodeId)).Check();

    private static LssStep Configure(byte nodeId, string response = NodeIdOk) => Tx($"11{nodeId:X2}000000000000", response);

    private static LssStep[] Selective(uint vendor = Vendor, uint product = Product, uint revision = Revision, uint serial = Serial, bool answered = true) =>
    [
        Tx(U32(0x40, vendor)), Tx(U32(0x41, product)), Tx(U32(0x42, revision)),
        answered ? Tx(U32(0x43, serial), SelectiveResponse) : Tx(U32(0x43, serial))
    ];

    private static LssStep[] Identify(uint vendor = Vendor, uint product = Product, uint revisionLow = Revision, uint revisionHigh = Revision,
        uint serialLow = Serial, uint serialHigh = Serial, bool answered = true) =>
    [
        Tx(U32(0x46, vendor)), Tx(U32(0x47, product)), Tx(U32(0x48, revisionLow)), Tx(U32(0x49, revisionHigh)), Tx(U32(0x4A, serialLow)),
        answered ? Tx(U32(0x4B, serialHigh), IdentifySlave) : Tx(U32(0x4B, serialHigh))
    ];

    // cs = 51h, IDNumber, BitCheck, LSSSub, LSSNext.
    private static LssStep Fastscan(uint idNumber, byte bitCheck, byte sub, byte next, bool answered = true) =>
        answered ? Tx($"51{Le(idNumber)}{bitCheck:X2}{sub:X2}{next:X2}", IdentifySlave) : Tx($"51{Le(idNumber)}{bitCheck:X2}{sub:X2}{next:X2}");

    private static LssStep FastscanReset(bool answered = true) => Fastscan(0, 0x80, 0, 0, answered);

    private static LssStep[] Acting(LssStep[] steps) => steps.Select(step => step.Act()).ToArray();

    private static LssStep[] Checking(LssStep[] steps) => steps.Select(step => step.Check()).ToArray();

    private static LssStep[] Seq(params object[] parts) =>
        parts.SelectMany(part => part as LssStep[] ?? [(LssStep)part]).ToArray();

    [Fact]
    public async Task Slave_Starts_In_Waiting_And_Follows_Switch_State_Global()
    {
        await Run("FSA.INITIAL", "configured", Configured, Is(State.Waiting, Own).Act());
        await Run("FSA.INITIAL", "unconfigured", Unconfigured, Is(State.Waiting, None).Act());
        await Run("FSA.GLOBAL", "to-configuration", Configured, Tx(ToConfiguration).Act(), Is(State.Configuration, Own));
        await Run("FSA.GLOBAL", "to-waiting", Configured, Tx(ToConfiguration), Tx(ToWaiting).Act(), Is(State.Waiting, Own));
        await Run("FSA.GLOBAL", "repeated", Configured, Tx(ToConfiguration), Tx(ToConfiguration).Act(), Is(State.Configuration, Own));
        await Run("FSA.GLOBAL", "waiting-in-waiting", Configured, Tx(ToWaiting).Act(), Is(State.Waiting, Own));
        await Run("FSA.GLOBAL", "unconfigured", Unconfigured, Tx(ToConfiguration).Act(), Is(State.Configuration, None));
    }

    [Fact]
    public async Task Switch_State_Selective_Answers_The_Own_Address_Only()
    {
        await Run("FSA.SELECTIVE", "configured", Configured, Seq(Acting(Selective()), Is(State.Configuration, Own)));
        await Run("FSA.SELECTIVE", "unconfigured", Unconfigured, Seq(Acting(Selective()), Is(State.Configuration, None)));
        await Run("FSA.SELECTIVE", "after-another-address", Configured,
            Seq(Selective(vendor: Vendor + 1, answered: false), Acting(Selective()), Is(State.Configuration, Own)));
        await Run("MSG.FORMAT", "selective-response", Configured, Acting(Selective()));
        await Run("FSA.SELECTIVE.STATE", "own-address", Configured, Seq(Tx(ToConfiguration), Acting(Selective(answered: false)), Is(State.Configuration, Own)));
    }

    [Theory]
    [InlineData("vendor", 1, 0, 0, 0)]
    [InlineData("product", 0, 1, 0, 0)]
    [InlineData("revision", 0, 0, 1, 0)]
    [InlineData("serial", 0, 0, 0, 1)]
    public Task Switch_State_Selective_Ignores_Another_Address(string vector, uint vendor, uint product, uint revision, uint serial) =>
        Run("FSA.SELECTIVE.OTHER", vector, Configured,
            Seq(Acting(Selective(Vendor + vendor, Product + product, Revision + revision, Serial + serial, answered: false)), Is(State.Waiting, Own)));

    // Four matching values are not the address if one of its parts was never sent.
    [Fact]
    public Task Switch_State_Selective_Needs_All_Four_Parts() =>
        Run("FSA.SELECTIVE.OTHER", "revision-in-place-of-product", Configured,
            Tx(U32(0x40, Vendor)).Act(), Tx(U32(0x42, Revision)).Act(), Tx(U32(0x42, Revision)).Act(), Tx(U32(0x43, Serial)).Act(), Is(State.Waiting, Own));

    [Theory]
    [InlineData("reset-communication", "822A")]
    [InlineData("reset-node", "812A")]
    [InlineData("reset-communication-all", "8200")]
    public Task Nmt_Resets_Leave_The_Lss_State(string vector, string command) =>
        Run("FSA.NMT", vector, Configured, Tx(ToConfiguration), Nmt(command, BootUp(Own)).Act(), Is(State.Configuration, Own));

    [Fact]
    public async Task Invalid_Messages_Are_Ignored()
    {
        await Run("MSG.INVALID", "mode-2", Configured, Tx("0402000000000000").Act(), Is(State.Waiting, Own));
        await Run("MSG.INVALID", "mode-ff-in-configuration", Configured, Tx(ToConfiguration), Tx("04FF000000000000").Act(), Is(State.Configuration, Own));
        await Run("MSG.INVALID", "seven-bytes", Configured, Tx("04010000000000").Act(), Is(State.Waiting, Own));
        await Run("MSG.INVALID", "one-byte-inquiry", Configured, Tx(ToConfiguration), Tx("5E").Act(), Is(State.Configuration, Own));
        await Run("MSG.INVALID", "reserved-cs-00", Configured, Tx(ToConfiguration), Tx("0000000000000000").Act(), Is(State.Configuration, Own));
        await Run("MSG.INVALID", "reserved-cs-45", Configured, Tx("4544332211000000").Act(), Is(State.Waiting, Own));
        await Run("MSG.INVALID", "reserved-cs-5f", Configured, Tx(ToConfiguration), Tx("5F00000000000000").Act(), Is(State.Configuration, Own));
    }

    [Fact]
    public async Task Unsupported_Services_Are_Ignored()
    {
        await Run("MSG.UNSUPPORTED", "node-id", With(new LssSlaveOptions { NodeIdConfigurationSupported = false }),
            Tx(ToConfiguration), Tx("1120000000000000").Act(), Tx(InquireNodeId, "5E2A000000000000").Check(), Nmt("822A", BootUp(Own)).Check());
        await Run("MSG.UNSUPPORTED", "bit-timing", With(new LssSlaveOptions { BitTimingSupported = false }),
            Tx(ToConfiguration), Tx("1300020000000000").Act(), Tx(InquireNodeId, "5E2A000000000000").Check());
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x20)]
    [InlineData(0x7F)]
    [InlineData(0xFF)]
    public Task Configure_Node_Id_Accepts_1_To_127_And_255(byte nodeId) =>
        Run("NID.CONFIGURE", $"node-id-{nodeId:X2}", Configured, Tx(ToConfiguration), Configure(nodeId).Act());

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x80)]
    [InlineData(0xFE)]
    public Task Configure_Node_Id_Refuses_Other_Values(byte nodeId) =>
        Run("NID.RANGE", $"node-id-{nodeId:X2}", Configured, Tx(ToConfiguration), Configure(0x20), Configure(nodeId, "1101000000000000").Act(),
            Nmt("822A", BootUp(0x20)).Check(), Is(State.Configuration, 0x20));

    [Fact]
    public async Task Configured_Node_Id_Becomes_Active_At_The_Next_Reset_Communication()
    {
        await Run("NID.PENDING", "selective-reset", Configured, Tx(ToConfiguration), Configure(0x20),
            Tx(InquireNodeId, "5E2A000000000000").Act(), Nmt("822A", BootUp(0x20)).Act(), Is(State.Configuration, 0x20),
            Tx(InquireNodeId, "5E20000000000000").Check());
        await Run("NID.PENDING", "reset-all-in-waiting", Configured, Tx(ToConfiguration), Configure(0x20), Tx(ToWaiting),
            Is(State.Waiting, Own).Act(), Nmt("8200", BootUp(0x20)).Act(), Is(State.Waiting, 0x20));
        // The old node-ID no longer addresses the slave.
        await Run("NID.PENDING", "old-node-id-is-gone", Configured, Tx(ToConfiguration), Configure(0x20), Nmt("822A", BootUp(0x20)).Act(),
            Nmt("822A").Check(), Nmt("8220", BootUp(0x20)).Check());
    }

    [Fact]
    public async Task Reset_Node_Returns_To_The_Persistent_Node_Id()
    {
        var stored = With(new LssSlaveOptions { Store = new LssReplay.Storage(works: true) });
        await Run("NID.PERSISTENT", "not-stored", Configured, Tx(ToConfiguration), Configure(0x20), Nmt("812A", BootUp(Own)).Act(), Is(State.Configuration, Own));
        await Run("NID.PERSISTENT", "not-stored-after-activation", Configured, Tx(ToConfiguration), Configure(0x20), Nmt("822A", BootUp(0x20)),
            Nmt("8120", BootUp(Own)).Act(), Is(State.Configuration, Own));
        await Run("NID.PERSISTENT", "stored", stored, Tx(ToConfiguration), Configure(0x20), Tx("1700000000000000", "1700000000000000"),
            Nmt("812A", BootUp(0x20)).Act(), Is(State.Configuration, 0x20));
        // Store 20h, configure 21h: reset communication takes the pending, reset node the stored value.
        await Run("NID.PERSISTENT", "stored-then-changed", stored, Tx(ToConfiguration), Configure(0x20), Tx("1700000000000000", "1700000000000000"),
            Configure(0x21), Nmt("822A", BootUp(0x21)).Act(), Nmt("8121", BootUp(0x20)).Act(), Is(State.Configuration, 0x20));
    }

    [Fact]
    public async Task Unconfigured_Slave_Boots_As_Soon_As_It_Has_A_Node_Id()
    {
        await Run("NID.BOOT", "node-id-20", Unconfigured, Tx(ToConfiguration), TxAny("1120000000000000", Answer(NodeIdOk), BootUp(0x20)).Act(),
            Is(State.Configuration, 0x20));
        await Run("NID.BOOT", "stays-without-ff", Unconfigured, Tx(ToConfiguration), Configure(0xFF).Act(), Is(State.Configuration, None));
        await Run("NID.BOOT", "refused-then-valid", Unconfigured, Tx(ToConfiguration), Configure(0x80, "1101000000000000").Act(), Is(State.Configuration, None).Act(),
            TxAny("117F000000000000", Answer(NodeIdOk), BootUp(0x7F)).Act(), Is(State.Configuration, 0x7F));
    }

    [Fact]
    public async Task Invalid_Pending_Node_Id_Keeps_The_Slave_In_Reset_Communication()
    {
        await Run("NID.INVALID", "ff-then-reset", Configured, Tx(ToConfiguration), Configure(0xFF), Nmt("822A").Act(), Is(State.Configuration, None),
            Tx(IdentifyNonConfigured, NonConfiguredSlave).Check(), Tx(InquireNodeId, "5EFF000000000000").Check());
        await Run("NID.INVALID", "ff-then-valid", Configured, Tx(ToConfiguration), Configure(0xFF), Nmt("822A").Act(),
            TxAny("1121000000000000", Answer(NodeIdOk), BootUp(0x21)).Check(), Is(State.Configuration, 0x21));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public Task Configure_Bit_Timing_Accepts_A_Supported_Rate(byte index) =>
        Run("BIT.CONFIGURE", $"table-0-index-{index}", Configured, Tx(ToConfiguration), Tx($"1300{index:X2}0000000000", "1300000000000000").Act());

    [Theory]
    [InlineData("reserved-index-5", "1300050000000000")]
    [InlineData("index-10", "13000A0000000000")]
    [InlineData("reserved-table-1", "1301020000000000")]
    [InlineData("absent-table-80", "1380000000000000")]
    public Task Configure_Bit_Timing_Refuses_What_The_Slave_Does_Not_Support(string vector, string request) =>
        Run("BIT.UNSUPPORTED", vector, Configured, Tx(ToConfiguration), Tx(request, "1301000000000000").Act());

    [Fact]
    public async Task Store_Configuration_Reports_Its_Result()
    {
        const string store = "1700000000000000";
        await Run("STORE", "stored", With(new LssSlaveOptions { Store = new LssReplay.Storage(works: true) }), Tx(ToConfiguration), Tx(store, "1700000000000000").Act());
        await Run("STORE", "not-supported", Configured, Tx(ToConfiguration), Tx(store, "1701000000000000").Act());
        await Run("STORE", "media-access", With(new LssSlaveOptions { Store = new LssReplay.Storage(works: false) }), Tx(ToConfiguration), Tx(store, "1702000000000000").Act());
    }

    [Fact]
    public async Task Inquiries_Answer_In_Configuration_State()
    {
        LssStep[] address =
        [
            Tx("5A00000000000000", "5A44332211000000").Act(), Tx("5B00000000000000", "5B88776655000000").Act(),
            Tx("5C00000000000000", "5C02000100000000").Act(), Tx("5D00000000000000", "5D0D0C0B0A000000").Act()
        ];
        await Run("INQ.ADDRESS", "all-four", Configured, Seq(Tx(ToConfiguration), address));
        await Run("MSG.FORMAT", "inquiry", Configured, Seq(Tx(ToConfiguration), address));
        await Run("INQ.NODEID", "active", Configured, Tx(ToConfiguration), Tx(InquireNodeId, "5E2A000000000000").Act());
        await Run("INQ.NODEID", "pending-in-initialisation", Unconfigured, Tx(ToConfiguration), Tx(InquireNodeId, "5EFF000000000000").Act());
        await Run("INQ.NODEID", "active-not-pending", Configured, Tx(ToConfiguration), Configure(0x20), Tx(InquireNodeId, "5E2A000000000000").Act());
    }

    [Theory]
    [InlineData("configure-node-id", "1120000000000000")]
    [InlineData("configure-bit-timing", "1300020000000000")]
    [InlineData("store", "1700000000000000")]
    [InlineData("inquire-vendor", "5A00000000000000")]
    [InlineData("inquire-product", "5B00000000000000")]
    [InlineData("inquire-revision", "5C00000000000000")]
    [InlineData("inquire-serial", "5D00000000000000")]
    [InlineData("inquire-node-id", "5E00000000000000")]
    public Task Configuration_And_Inquiry_Are_Not_Served_In_Waiting(string vector, string request) =>
        Run("STATE.WAITING", vector, Configured, Tx(request).Act(), Is(State.Waiting, Own), Nmt("822A", BootUp(Own)).Check());

    [Fact]
    public async Task Identify_Remote_Slave_Answers_A_Selection_That_Includes_The_Slave()
    {
        await Run("ID.REMOTE", "exact", Unconfigured, Acting(Identify()));
        await Run("MSG.FORMAT", "identify-slave", Unconfigured, Acting(Identify()));
        await Run("ID.REMOTE", "everything", Unconfigured, Acting(Identify(revisionLow: 0, revisionHigh: 0xFFFFFFFF, serialLow: 0, serialHigh: 0xFFFFFFFF)));
        await Run("ID.REMOTE", "lower-bounds", Unconfigured, Acting(Identify(revisionHigh: Revision + 1, serialHigh: Serial + 1)));
        await Run("ID.REMOTE", "upper-bounds", Unconfigured, Acting(Identify(revisionLow: Revision - 1, serialLow: Serial - 1)));
        await Run("ID.REMOTE", "in-configuration", Unconfigured, Seq(Tx(ToConfiguration), Acting(Identify()), Is(State.Configuration, None)));
        await Run("ID.REMOTE", "twice", Unconfigured, Seq(Identify(), Acting(Identify())));
        await Run("P-ID.CONFIGURED", "active-node-id", Configured, Acting(Identify()));
    }

    [Theory]
    [InlineData("vendor", 1u, 0u, 0, 0, 0, 0)]
    [InlineData("product", 0u, 1u, 0, 0, 0, 0)]
    [InlineData("revision-below-range", 0u, 0u, 1, 1, 0, 0)]
    [InlineData("revision-above-range", 0u, 0u, -1, -1, 0, 0)]
    [InlineData("serial-below-range", 0u, 0u, 0, 0, 1, 1)]
    [InlineData("serial-above-range", 0u, 0u, 0, 0, -1, -1)]
    public Task Identify_Remote_Slave_Ignores_A_Selection_That_Excludes_The_Slave(string vector, uint vendor, uint product,
        int revisionLow, int revisionHigh, int serialLow, int serialHigh) =>
        Run("ID.REMOTE.OTHER", vector, Unconfigured, Seq(Acting(Identify(Vendor + vendor, Product + product,
            (uint)(Revision + revisionLow), (uint)(Revision + revisionHigh), (uint)(Serial + serialLow), (uint)(Serial + serialHigh), answered: false)),
            Checking(Identify())));

    [Fact]
    public async Task Identify_Remote_Slave_Takes_Only_The_Whole_Sequence()
    {
        await Run("P-ID.SEQUENCE", "product-before-vendor", Unconfigured,
            Tx(U32(0x47, Product)).Act(), Tx(U32(0x46, Vendor)).Act(), Tx(U32(0x48, Revision)).Act(), Tx(U32(0x49, Revision)).Act(),
            Tx(U32(0x4A, Serial)).Act(), Tx(U32(0x4B, Serial)).Act());
        await Run("P-ID.SEQUENCE", "product-missing", Unconfigured,
            Tx(U32(0x46, Vendor)).Act(), Tx(U32(0x48, Revision)).Act(), Tx(U32(0x49, Revision)).Act(), Tx(U32(0x4A, Serial)).Act(), Tx(U32(0x4B, Serial)).Act());
        await Run("P-ID.SEQUENCE", "last-message-alone", Unconfigured, Tx(U32(0x4B, Serial)).Act());
    }

    [Fact]
    public async Task Identify_Non_Configured_Answers_Only_Without_A_Node_Id()
    {
        await Run("ID.NONCONFIGURED", "unconfigured", Unconfigured, Tx(IdentifyNonConfigured, NonConfiguredSlave).Act());
        await Run("ID.NONCONFIGURED", "unconfigured-in-configuration", Unconfigured, Tx(ToConfiguration), Tx(IdentifyNonConfigured, NonConfiguredSlave).Act());
        await Run("ID.NONCONFIGURED", "configured", Configured, Tx(IdentifyNonConfigured).Act(), Tx(ToConfiguration).Check(), Tx(InquireNodeId, "5E2A000000000000").Check());
        await Run("ID.NONCONFIGURED", "configured-by-lss", Unconfigured, Tx(ToConfiguration), TxAny("1120000000000000", Answer(NodeIdOk), BootUp(0x20)),
            Tx(IdentifyNonConfigured).Act(), Tx(InquireNodeId, "5E20000000000000").Check());
    }

    [Fact]
    public async Task Fastscan_Reset_Is_Answered_By_Every_Unconfigured_Slave_In_Waiting()
    {
        await Run("FS.RESET", "first", Unconfigured, FastscanReset().Act());
        // After the vendor-ID matched the slave expects the product code. The reset returns it to the vendor-ID.
        await Run("FS.RESET", "mid-scan", Unconfigured, FastscanReset(), Fastscan(Vendor, 0, 0, 1), FastscanReset().Act(), Fastscan(Vendor, 0, 0, 1).Check());
        await Run("FS.PARTICIPANT", "active-node-id", Configured, FastscanReset(answered: false).Act(), Fastscan(Vendor, 0, 0, 1, answered: false).Check());
        await Run("FS.PARTICIPANT", "in-configuration", Unconfigured, Tx(ToConfiguration), FastscanReset(answered: false).Act(), Is(State.Configuration, None));
        await Run("FS.PARTICIPANT", "configured-by-lss", Unconfigured, Tx(ToConfiguration), TxAny("1120000000000000", Answer(NodeIdOk), BootUp(0x20)),
            Tx(ToWaiting), FastscanReset(answered: false).Act());
    }

    [Theory]
    [InlineData("bit-31-equal", 0x00000000u, 31, true)]
    [InlineData("bit-31-differs", 0x80000000u, 31, false)]
    [InlineData("bits-28-to-31-equal", 0x10000000u, 28, true)]
    [InlineData("bits-28-to-31-differ", 0x00000000u, 28, false)]
    [InlineData("low-bits-not-compared", 0x112233FFu, 8, true)]
    [InlineData("bit-8-differs", 0x112232FFu, 8, false)]
    [InlineData("all-bits-equal", 0x11223344u, 0, true)]
    [InlineData("bit-0-differs", 0x11223345u, 0, false)]
    public Task Fastscan_Compares_Bits_From_BitCheck_Upwards(string vector, uint idNumber, byte bitCheck, bool answered) =>
        Run("FS.MATCH", vector, Unconfigured, FastscanReset(), Fastscan(idNumber, bitCheck, 0, 0, answered).Act(), Is(State.Waiting, None));

    [Fact]
    public async Task Fastscan_Follows_The_Position_The_Master_Announces()
    {
        await Run("FS.POSITION", "other-part", Unconfigured, FastscanReset(), Fastscan(Product, 0, 1, 2, answered: false).Act());
        await Run("FS.POSITION", "next-part", Unconfigured, FastscanReset(), Fastscan(Vendor, 0, 0, 1).Act(), Fastscan(Vendor, 0, 0, 1, answered: false).Act(),
            Fastscan(Product, 0, 1, 2).Act());
        await Run("FS.POSITION", "same-part-again", Unconfigured, FastscanReset(), Fastscan(0x10000000, 28, 0, 0).Act(), Fastscan(Vendor, 0, 0, 1).Act(),
            Fastscan(Product, 0, 1, 1).Act());
        await Run("FS.POSITION", "skips-to-serial", Unconfigured, FastscanReset(), Fastscan(Vendor, 0, 0, 3).Act(), Fastscan(Product, 0, 1, 2, answered: false).Act(),
            Fastscan(Serial, 0, 3, 0).Act(), Is(State.Configuration, None));
        // A mismatch does not move the position.
        await Run("FS.POSITION", "after-a-mismatch", Unconfigured, FastscanReset(), Fastscan(Vendor + 1, 0, 0, 1, answered: false).Act(), Fastscan(Vendor, 0, 0, 1).Act());
    }

    [Fact]
    public async Task Fastscan_Switches_The_Identified_Slave_To_Configuration()
    {
        LssStep[] three = [FastscanReset(), Fastscan(Vendor, 0, 0, 1), Fastscan(Product, 0, 1, 2), Fastscan(Revision, 0, 2, 3)];
        await Run("FS.DONE", "whole-address", Unconfigured, Seq(three, Fastscan(Serial, 0, 3, 0).Act(), Is(State.Configuration, None)));
        await Run("FS.DONE", "bitcheck-1", Unconfigured, Seq(three, Fastscan(Serial & ~1u, 1, 3, 0).Act(), Is(State.Waiting, None)));
        await Run("FS.DONE", "next-not-below-sub", Unconfigured, Seq(three, Fastscan(Serial, 0, 3, 3).Act(), Is(State.Waiting, None)));
        await Run("FS.DONE", "after-two-parts", Unconfigured, FastscanReset(), Fastscan(Vendor, 0, 0, 1), Fastscan(Product, 0, 1, 0).Act(), Is(State.Configuration, None));
        // The identified slave is configured like any other and then no longer takes part.
        await Run("FS.DONE", "then-configured", Unconfigured, Seq(three, Fastscan(Serial, 0, 3, 0).Act(),
            TxAny("1120000000000000", Answer(NodeIdOk), BootUp(0x20)).Check(), Tx(ToWaiting).Check(), FastscanReset(answered: false).Check(), Is(State.Waiting, 0x20)));
    }
}
