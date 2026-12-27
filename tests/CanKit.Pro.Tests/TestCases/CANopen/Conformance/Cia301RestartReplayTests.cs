using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-002 to FR-CO-004, #735. Row RESTART of cia301-sdo-replay.md.
// CiA 301 v4.2.0 §7.2.4.3.2 and §7.2.4.3.5 end an open sequence when a new initiate arrives. The
// client's outstanding service is then the new initiate, and §7.2.4.2.16 makes an abort its
// confirmation. So the server's only frame is the answer to the new request. Each step fails on
// any frame beyond the listed ones. Frames follow the bit layouts of §7.2.4.3, block size 3 and
// CRC support are the fixture's server options.
public class Cia301RestartReplayTests
{
    private static SdoReplay Server()
    {
        var replay = new SdoReplay();
        replay.Node.ObjectDictionary.AddDomain(0x2235, 3, SdoReplay.Bytes("ABCD"));
        replay.Node.ObjectDictionary.AddDomain(0x2243, 0, SdoReplay.Bytes("0102030405060708"));
        return replay;
    }

    private static string Stored(SdoReplay replay) => SdoReplay.Hex(replay.Node.ObjectDictionary.ReadRaw(0x2235, 3));

    private static async Task OpenDownloadAsync(SdoReplay replay)
    {
        await replay.FromClientAsync("2135220308000000", "6035220300000000");
        await replay.FromClientAsync("0001020304050607", "2000000000000000");
    }

    private static async Task OpenUploadAsync(SdoReplay replay)
    {
        await replay.FromClientAsync("4043220000000000", "4143220008000000");
        await replay.FromClientAsync("6000000000000000", "0001020304050607");
    }

    [Fact]
    public async Task Download_Initiate_Replaces_An_Open_Download_Of_The_Same_Object()
    {
        using var replay = Server();
        await OpenDownloadAsync(replay);
        await replay.FromClientAsync("2135220302000000", "6035220300000000");
        Stored(replay).Should().Be("ABCD", "the abandoned seven bytes are not stored");
        await replay.FromClientAsync("0BEEFF0000000000", "2000000000000000"); // Toggle zero again, two bytes, last.
        Stored(replay).Should().Be("EEFF");
    }

    [Fact]
    public async Task Upload_Initiate_Replaces_An_Open_Upload_Of_The_Same_Object()
    {
        using var replay = Server();
        await OpenUploadAsync(replay);
        await replay.FromClientAsync("4043220000000000", "4143220008000000");
        await replay.FromClientAsync("6000000000000000", "0001020304050607"); // Toggle zero again, from the first byte.
        await replay.FromClientAsync("7000000000000000", "1D08000000000000");
    }

    [Fact]
    public async Task Initiate_Of_The_Other_Direction_Replaces_The_Open_Transfer()
    {
        using var replay = Server();
        await OpenDownloadAsync(replay);
        await replay.FromClientAsync("4035220300000000", "4B352203ABCD0000"); // Expedited upload of the two old bytes.

        await OpenUploadAsync(replay);
        await replay.FromClientAsync("2B432200EEFF0000", "6043220000000000"); // Expedited download.
        SdoReplay.Hex(replay.Node.ObjectDictionary.ReadRaw(0x2243, 0)).Should().Be("EEFF");
    }

    [Fact]
    public async Task Block_Download_Initiate_Replaces_An_Open_Segmented_Download()
    {
        using var replay = Server();
        await OpenDownloadAsync(replay);
        await replay.FromClientAsync("C235220302000000", "A435220303000000"); // Two bytes, server block size 3.
        Stored(replay).Should().Be("ABCD");
    }

    [Fact]
    public async Task Block_Upload_Initiate_Replaces_An_Open_Segmented_Upload()
    {
        using var replay = Server();
        await OpenUploadAsync(replay);
        await replay.FromClientAsync("A043220003000000", "C643220008000000"); // Client block size 3, eight bytes.
    }

    // A block download in its segment phase is not in this list: there every frame is a segment,
    // whatever its first byte spells (§7.2.4.3.10, CanOpenSdoCorrectnessTests).
    [Fact]
    public async Task Segmented_Initiate_Replaces_A_Block_Upload_Awaiting_Its_Start()
    {
        using var replay = Server();
        await replay.FromClientAsync("A043220003000000", "C643220008000000");
        await replay.FromClientAsync("4043220000000000", "4143220008000000");
        // The block upload is gone, not parked: its start finds no block session and is refused
        // with 0504 0001h naming no object. The segmented upload goes on.
        await replay.FromClientAsync("A300000000000000", "8000000001000405");
        await replay.FromClientAsync("6000000000000000", "0001020304050607");
    }
}
