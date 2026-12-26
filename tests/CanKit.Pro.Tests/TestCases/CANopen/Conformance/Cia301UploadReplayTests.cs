using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-002/003. Each side sees a scripted peer, never the other endpoint's output.
public class Cia301UploadReplayTests
{
    private const string Read = "4001200200000000";
    private const string Even = "6000000000000000";
    private const string Odd = "7000000000000000";
    private const string First = "0001020304050607";
    private const string Init = "4101200208000000";

    [Theory]
    [InlineData("01", "2F01200201000000", "4F01200201000000")]
    [InlineData("0102", "2B01200201020000", "4B01200201020000")]
    [InlineData("010203", "2701200201020300", "4701200201020300")]
    [InlineData("01020304", "2301200201020304", "4301200201020304")]
    public async Task Expedited_Read_And_Write(string data, string write, string answer)
    {
        using var r = new SdoReplay();
        r.Node.ObjectDictionary.AddDomain(0x2001, 2, Bytes("AA"));
        var value = Bytes(data);
        var put = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, value);
        await r.ExpectAsync("write", Client, write);
        await r.FromServerAsync("6001200300000000");
        put.IsCompleted.Should().BeFalse();
        await r.FromServerAsync("6001200200000000");
        await put.WithTimeoutAsync(Guard);

        await r.FromClientAsync(write, "6001200200000000");
        r.Node.ObjectDictionary.ReadRaw(0x2001, 2).Should().Equal(value);
        await r.FromClientAsync(Read, answer);

        var get = r.Node.SdoUploadAsync(0x11, 0x2001, 2);
        await r.ExpectAsync("read", Client, Read);
        await r.FromServerAsync(answer);
        (await get.WithTimeoutAsync(Guard)).Should().Equal(value);
    }

    [Theory]
    [InlineData("0102030405", "4101200205000000", "0501020304050000")]
    [InlineData("01020304050607", "4101200207000000", "0101020304050607")]
    [InlineData("0102030405060708", Init, First, "1D08000000000000")]
    [InlineData("0102030405060708090A0B0C0D0E", "410120020E000000", First, "1108090A0B0C0D0E")]
    [InlineData("0102030405060708090A0B0C0D0E0F", "410120020F000000", First, "1008090A0B0C0D0E", "0D0F000000000000")]
    public async Task Sized_Upload_In_Both_Roles(string data, string init, params string[] segments)
    {
        using var r = new SdoReplay();
        var value = Bytes(data);
        r.Node.ObjectDictionary.AddDomain(0x2001, 2, value);
        await r.FromClientAsync(Read, init);
        var get = r.Node.SdoUploadAsync(0x11, 0x2001, 2);
        await r.ExpectAsync("read", Client, Read);
        await r.FromServerAsync("4102200208000000"); // wrong index
        await r.FromServerAsync("4101200308000000"); // wrong sub-index
        get.IsCompleted.Should().BeFalse();
        await r.FromServerAsync(init, Even);

        string request = Even;
        for (int i = 0; i < segments.Length; i++)
        {
            await r.FromClientAsync(request, segments[i]);
            get.IsCompleted.Should().BeFalse();
            request = request == Even ? Odd : Even;
            await r.FromServerAsync(segments[i], i + 1 == segments.Length ? [] : [request]);
            r.Node.ObjectDictionary.ReadRaw(0x2001, 2).Should().Equal(value);
        }
        (await get.WithTimeoutAsync(Guard)).Should().Equal(value);
    }

    [Theory]
    [InlineData("0D08000000000000", "8001200200000305", 0x05030000u)]
    [InlineData("1B08090000000000", "8001200212000706", 0x06070012u)]
    [InlineData("8001200200000008", null, 0x08000000u)]
    public async Task Interrupted_Client_Discards_Prefix_And_Restarts_Unsized(string input, string? abort, uint code)
    {
        using var r = new SdoReplay();
        var first = r.Node.SdoUploadAsync(0x11, 0x2001, 2);
        await r.ExpectAsync("read", Client, Read);
        await r.FromServerAsync(Init, Even);
        await r.FromServerAsync(First, Odd);
        await r.FromServerAsync("8001200300000008"); // another multiplexer
        first.IsCompleted.Should().BeFalse();
        await r.FromServerAsync(input, abort == null ? [] : [abort]);
        await AbortedAsync(first, code, abort == null ? SdoAbortOrigin.Peer : SdoAbortOrigin.Local);

        var next = r.Node.SdoUploadAsync(0x11, 0x2001, 2);
        await r.ExpectAsync("restart", Client, Read);
        await r.FromServerAsync("4001200200000000", Even);
        await r.FromServerAsync("0091929394959697", Odd);
        await r.FromServerAsync("1D98000000000000");
        (await next.WithTimeoutAsync(Guard)).Should().Equal(Bytes("9192939495969798"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_Server_Restarts_With_Fresh_Snapshot(bool peerAbort)
    {
        using var r = new SdoReplay();
        var od = r.Node.ObjectDictionary;
        od.AddDomain(0x2001, 2, Bytes("0102030405060708"));
        await r.FromClientAsync(Read, Init);
        await r.FromClientAsync(Even, First);
        if (peerAbort) await r.FromClientAsync("8001200200000008");
        else await r.FromClientAsync(Even, "8001200200000305");
        await r.AdvanceAsync(101);
        od.ReadRaw(0x2001, 2).Should().Equal(Bytes("0102030405060708"));
        od.WriteRaw(0x2001, 2, Bytes("9192939495969798"));
        await r.FromClientAsync(Read, Init);
        await r.FromClientAsync(Even, "0091929394959697");
        await r.FromClientAsync(Odd, "1D98000000000000");
    }
}
