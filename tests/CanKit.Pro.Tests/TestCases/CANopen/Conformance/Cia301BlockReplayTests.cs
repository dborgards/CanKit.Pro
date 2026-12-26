using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-004. In both directions the sender emits C6h and the receiver A4h
// during negotiation with CRC and size. Upload also needs the A3h start.
public class Cia301BlockReplayTests
{
    private const string Data = "0102030405060708090A0B0C0D0E0F";
    private const string Size = "C60120020F000000";
    private const string Window = "A401200203000000";
    private const string Start = "A300000000000000";
    private const string One = "0101020304050607";
    private const string Two = "0208090A0B0C0D0E";
    private const string Last = "830F000000000000";
    private const string RetryOne = "0108090A0B0C0D0E";
    private const string RetryLast = "820F000000000000";
    private const string RetryAck = "A202030000000000";
    private const string End = "D93D510000000000";
    private const string Done = "A100000000000000";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Senders_Repeat_Only_Unconfirmed_Bytes(bool download)
    {
        using var r = new SdoReplay();
        Task? put = null;
        if (download)
        {
            put = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, Bytes(Data), SdoTransferMode.Block);
            await r.ExpectAsync("block write", Client, Size);
            await r.FromServerAsync(Window, One, Two, Last);
        }
        else
        {
            r.Node.ObjectDictionary.AddDomain(0x2001, 2, Bytes(Data));
            await r.FromClientAsync(Window, Size);
            await r.FromClientAsync(Start, One, Two, Last);
        }

        Task ConfirmAsync(string ack, params string[] expected) => download
            ? r.FromServerAsync(ack, expected) : r.FromClientAsync(ack, expected);

        await ConfirmAsync("A200030000000000", One, Two, Last);
        await ConfirmAsync("A201030000000000", RetryOne, RetryLast);
        await ConfirmAsync(RetryAck, End);
        if (put != null) put.IsCompleted.Should().BeFalse();
        await ConfirmAsync(Done);
        if (put != null) await put.WithTimeoutAsync(Guard);
        await r.AdvanceAsync(101);
    }

    private static async Task ConfirmBothAsync(SdoReplay r, string ack, params string[] expected)
    {
        await r.FromServerAsync(ack, expected);
        await r.FromClientAsync(ack, expected);
    }

    // #730 and #134. Both senders must use the new window immediately. The
    // second partial ACK is relative to the retry, even after an earlier rewind.
    [Fact]
    public async Task Repeated_Partial_Acks_Move_The_Anchor_And_Resize_The_Retry()
    {
        using var r = new SdoReplay();
        var data = Bytes(Data + "10111213141516");
        r.Node.ObjectDictionary.AddDomain(0x2001, 2, data);
        var put = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, data, SdoTransferMode.Block);
        await r.ExpectAsync("22-byte write", Client, "C601200216000000");
        await r.FromClientAsync(Window, "C601200216000000");
        await r.FromServerAsync(Window, One, Two, "030F101112131415");
        await r.FromClientAsync(Start, One, Two, "030F101112131415");

        await ConfirmBothAsync(r, "A201020000000000", RetryOne, "020F101112131415");
        await ConfirmBothAsync(r, "A201010000000000", "010F101112131415");
        await ConfirmBothAsync(r, "A201010000000000", "8116000000000000");
        await ConfirmBothAsync(r, "A201010000000000", "D9168A0000000000");
        await ConfirmBothAsync(r, Done);
        await put.WithTimeoutAsync(Guard);
        await r.AdvanceAsync(101);
    }

    [Fact]
    public async Task Both_Senders_Bound_Ack_Zero_And_Release_The_Channel()
    {
        using var r = new SdoReplay();
        r.Node.ObjectDictionary.AddDomain(0x2001, 2, Bytes(Data));
        var put = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, Bytes(Data), SdoTransferMode.Block);
        await r.ExpectAsync("write", Client, Size);
        await r.FromClientAsync(Window, Size);
        await r.FromServerAsync(Window, One, Two, Last);
        await r.FromClientAsync(Start, One, Two, Last);

        const string noProgress = "A200010000000000";
        for (int retry = 0; retry < 3; retry++)
        {
            await ConfirmBothAsync(r, noProgress, One);
        }
        await ConfirmBothAsync(r, noProgress, "8001200200000008");
        await AbortedAsync(put, 0x08000000);

        // A fresh transfer on each channel gets a fresh budget and payload.
        var next = Bytes("0102030405060708");
        r.Node.ObjectDictionary.WriteRaw(0x2001, 2, next);
        var retryPut = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, next, SdoTransferMode.Block);
        await r.ExpectAsync("restart", Client, "C601200208000000");
        await r.FromClientAsync(Window, "C601200208000000");
        await r.FromServerAsync(Window, One, "8208000000000000");
        await r.FromClientAsync(Start, One, "8208000000000000");
        await ConfirmBothAsync(r, "A201030000000000", "8108000000000000");
        await ConfirmBothAsync(r, "A201030000000000", "D9AC760000000000");
        await ConfirmBothAsync(r, Done);
        await retryPut.WithTimeoutAsync(Guard);
        await r.AdvanceAsync(101);
    }

    [Fact]
    public async Task Ack_Zero_Retries_Even_The_Empty_Final_Segment()
    {
        using var r = new SdoReplay();
        byte[] empty = [];
        r.Node.ObjectDictionary.AddDomain(0x2001, 2, empty);
        var put = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, empty, SdoTransferMode.Block);
        await r.ExpectAsync("empty write", Client, "C601200200000000");
        await r.FromClientAsync(Window, "C601200200000000");
        await r.FromServerAsync(Window, "8100000000000000");
        await r.FromClientAsync(Start, "8100000000000000");
        await ConfirmBothAsync(r, "A200010000000000", "8100000000000000");
        await ConfirmBothAsync(r, "A201010000000000", "DD00000000000000");
        await ConfirmBothAsync(r, Done);
        await put.WithTimeoutAsync(Guard);
        await r.AdvanceAsync(101);
    }

    [Theory]
    [InlineData(true, true, End, Done, true)]
    [InlineData(true, true, End, Done)]
    [InlineData(true, true, "D93C510000000000", "8001200204000405")] // flipped CRC bit
    [InlineData(true, false, "D900000000000000", Done)]
    [InlineData(false, true, "D900000000000000", Done)]
    [InlineData(false, false, "D900000000000000", Done)]
    public async Task Receivers_Acknowledge_Contiguous_Prefix_And_Validate_End(
        bool localCrc, bool peerCrc, string end, string result, bool loseRetryStart = false)
    {
        using var r = new SdoReplay(crc: localCrc);
        var od = r.Node.ObjectDictionary;
        od.AddDomain(0x2001, 2, Bytes("AABB"));
        var get = r.Node.SdoUploadAsync(0x11, 0x2001, 2, SdoTransferMode.Block);
        string window = localCrc ? Window : "A001200203000000";
        string size = peerCrc ? Size : "C20120020F000000";
        await r.ExpectAsync("block read", Client, window);
        await r.FromServerAsync(size, Start);
        await r.FromClientAsync(size, window);

        async Task SegmentAsync(string frame, params string[] expected)
        {
            await r.FromServerAsync(frame, expected);
            await r.FromClientAsync(frame, expected);
            get.IsCompleted.Should().BeFalse();
            od.ReadRaw(0x2001, 2).Should().Equal(Bytes("AABB"));
        }

        await SegmentAsync(One);
        await SegmentAsync("83FF000000000000", "A201030000000000"); // missing 2
        // Lose the first segment of the retry as well. ACK 0 refers only to
        // this block. It must neither erase nor count the first seven bytes.
        if (loseRetryStart) await SegmentAsync(RetryLast, "A200030000000000");
        await SegmentAsync(RetryOne);
        await SegmentAsync(RetryLast, RetryAck);
        await r.FromServerAsync(end, result);
        await r.FromClientAsync(end, result);
        if (result == Done)
        {
            (await get.WithTimeoutAsync(Guard)).Should().Equal(Bytes(Data));
            od.ReadRaw(0x2001, 2).Should().Equal(Bytes(Data));
        }
        else
        {
            await AbortedAsync(get, 0x05040004);
            od.ReadRaw(0x2001, 2).Should().Equal(Bytes("AABB"));
        }
        await r.AdvanceAsync(101);
    }

    [Theory]
    [InlineData("A401200200000000")]
    [InlineData("A401200280000000")]
    public async Task Both_Senders_Reject_Invalid_Block_Size(string invalid)
    {
        using var r = new SdoReplay();
        r.Node.ObjectDictionary.AddDomain(0x2001, 2, Bytes(Data));
        await r.FromClientAsync(invalid, "8001200202000405");
        var put = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, Bytes(Data), SdoTransferMode.Block);
        await r.ExpectAsync("block write", Client, Size);
        await r.FromServerAsync(invalid, "8001200202000405");
        await AbortedAsync(put, 0x05040002);
    }

    [Theory]
    [InlineData("0001020304050607")]
    [InlineData("0401020304050607")]
    public async Task Both_Receivers_Reject_Sequence_Outside_One_To_Three(string invalid)
    {
        using var r = new SdoReplay();
        var od = r.Node.ObjectDictionary;
        od.AddDomain(0x2001, 2, Bytes("AABB"));
        await r.FromClientAsync(Size, Window);
        await r.FromClientAsync(invalid, "8001200203000405");
        od.ReadRaw(0x2001, 2).Should().Equal(Bytes("AABB"));
        var get = r.Node.SdoUploadAsync(0x11, 0x2001, 2, SdoTransferMode.Block);
        await r.ExpectAsync("block read", Client, Window);
        await r.FromServerAsync(Size, Start);
        await r.FromServerAsync(invalid, "8001200203000405");
        await AbortedAsync(get, 0x05040003);
    }

    [Fact]
    public async Task Maximum_Window_Then_Minimum_Restarts_At_One()
    {
        using var r = new SdoReplay();
        var payload = Enumerable.Range(1, 890).Select(i => (byte)(i & 255)).ToArray();
        var expected = Enumerable.Range(1, 127)
            .Select(i => $"{i:X2}" + Hex(payload.Skip((i - 1) * 7).Take(7).ToArray())).ToArray();
        expected[0].Should().Be(One);
        expected[126].Should().Be("7F73747576777879");
        var put = r.Node.SdoDownloadAsync(0x11, 0x2001, 2, payload, SdoTransferMode.Block);
        await r.ExpectAsync("890 bytes", Client, "C60120027A030000");
        await r.FromServerAsync("A40120027F000000", expected);
        await r.FromServerAsync("A27F010000000000", "817A000000000000");
        await r.FromServerAsync("A201010000000000", "D96F1D0000000000");
        await r.FromServerAsync(Done);
        await put.WithTimeoutAsync(Guard);
    }

    [Theory]
    [InlineData("A001200201000000", "C100000000000000")]
    [InlineData("A401200201000000", "C1929B0000000000")]
    public async Task Full_Last_Segment_Has_No_Padding(string window, string end)
    {
        using var r = new SdoReplay();
        r.Node.ObjectDictionary.AddDomain(0x2001, 2, Bytes("0102030405060708090A0B0C0D0E"));
        await r.FromClientAsync(window, "C60120020E000000");
        await r.FromClientAsync(Start, One);
        await r.FromClientAsync("A201010000000000", "8108090A0B0C0D0E");
        await r.FromClientAsync("A201010000000000", end);
        await r.FromClientAsync(Done);
        await r.AdvanceAsync(101);
    }
}
