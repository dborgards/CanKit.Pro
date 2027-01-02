using System;
using CanKit.Pro.CANopen;

namespace CanKit.Pro.CANopenFd.Usdo;

// The USDO protocols of CiA 1301 §8.5.3.3 as data fields. Byte 0 is the destination address,
// byte 1 the command specifier, byte 2 the session-ID, byte 3 the sub-index and bytes 4 and 5 the
// index, low byte first. What follows depends on the protocol.
internal static class UsdoFrame
{
    internal const uint ServerBase = 0x580, ClientBase = 0x600;

    // Table 22.
    internal const byte DownloadRequest = 0x01, UploadRequest = 0x11, DownloadResponse = 0x21, UploadResponse = 0x31, Abort = 0x7F;

    // Table 22, the segmented transfers: the download's initial request, its segments and its
    // end with their responses, and the upload's segment request with the three responses of
    // an upload that is segmented.
    internal const byte DownloadInitiate = 0x02, DownloadSegment = 0x03, DownloadEnd = 0x04,
        DownloadInitiateResponse = 0x22, DownloadSegmentResponse = 0x23, DownloadEndResponse = 0x24,
        UploadSegment = 0x13, UploadInitiateResponse = 0x32, UploadSegmentResponse = 0x33, UploadEndResponse = 0x34;

    // Tables 27 and 28: the first frame of a segmented transfer carries the header, the data
    // type, a reserved byte and the size in four bytes.
    internal const int InitiateLength = 12;

    // A segment: destination, command specifier, session-ID, and the counter or the size of the
    // last segment; the data follows. A frame of 64 bytes leaves 60 for it.
    internal const int SegmentAt = 4, SegmentData = 60, Full = 64;

    // The size field of a transfer whose size is not known.
    internal const uint UnknownSize = 0xFFFF_FFFF;

    // The destination of a request to all servers (Tables 25 and 26).
    internal const byte AllServers = 0x00;

    // Destination, command specifier, session-ID and multiplexer.
    internal const int Header = 6;

    // The header, the data type and the size; the data follows.
    internal const int DataAt = 8;

    // Tables 23 and 24: an expedited transfer carries up to 38h bytes.
    internal const int MaxExpedited = 56;

    internal static byte[] Request(byte destination, byte commandSpecifier, byte session, ushort index, byte subIndex) =>
        [destination, commandSpecifier, session, subIndex, (byte)index, (byte)(index >> 8)];

    internal static byte[] AbortOf(byte destination, byte session, ushort index, byte subIndex, UsdoAbortCode code) =>
        [destination, Abort, session, subIndex, (byte)index, (byte)(index >> 8), (byte)code];

    // The first frame of a segmented transfer that says what is to come: the upload's response
    // and the download's request.
    internal static byte[] Initiate(byte destination, byte commandSpecifier, byte session, ushort index, byte subIndex,
        byte dataType, uint size) =>
    [
        destination, commandSpecifier, session, subIndex, (byte)index, (byte)(index >> 8), dataType, 0,
        (byte)size, (byte)(size >> 8), (byte)(size >> 16), (byte)(size >> 24),
    ];

    // A part of a segmented transfer without data: a request for a segment or the confirmation
    // of one, with its counter.
    internal static byte[] Segment(byte destination, byte commandSpecifier, byte session, byte counter) =>
        [destination, commandSpecifier, session, counter];

    // A segment with data. The fourth byte is the counter, or for the last segment the number of
    // its bytes. A segment that is not the last has 60 bytes and fills the frame; the last is as
    // long as its data needs (§8.5.3.3.6, §8.5.3.3.7).
    internal static byte[] Segment(byte destination, byte commandSpecifier, byte session, byte fourth, ReadOnlySpan<byte> data)
    {
        var field = new byte[FrameLength(SegmentAt + data.Length)];
        field[0] = destination;
        field[1] = commandSpecifier;
        field[2] = session;
        field[3] = fourth;
        data.CopyTo(field.AsSpan(SegmentAt));
        return field;
    }

    // Whether a data field is a last segment as the protocol has it: 1 to 60 bytes of data, in
    // the shortest frame that holds them.
    internal static bool IsLastSegment(byte[] field) =>
        field[3] is >= 1 and <= SegmentData && field.Length == FrameLength(SegmentAt + field[3]);

    internal static uint Size(byte[] field) => (uint)(field[8] | field[9] << 8 | field[10] << 16 | field[11] << 24);

    // The data field of a frame that carries data: §7.2, as long as the payload needs, which for
    // CAN FD is the next length a frame can have. The bytes behind the data are padding, 00h here;
    // the specification leaves their value open and the receiver ignores them (§8.5.3.1).
    internal static byte[] WithData(byte destination, byte commandSpecifier, byte session, ushort index, byte subIndex,
        byte dataType, ReadOnlySpan<byte> data)
    {
        var field = new byte[FrameLength(DataAt + data.Length)];
        field[0] = destination;
        field[1] = commandSpecifier;
        field[2] = session;
        field[3] = subIndex;
        field[4] = (byte)index;
        field[5] = (byte)(index >> 8);
        field[6] = dataType;
        field[7] = (byte)data.Length;
        data.CopyTo(field.AsSpan(DataAt));
        return field;
    }

    // The shortest data field of a CAN FD frame that holds this many bytes, up to 64.
    internal static int FrameLength(int bytes) => bytes switch
    {
        <= 8 => bytes,
        <= 24 => (bytes + 3) / 4 * 4,
        <= 32 => 32,
        <= 48 => 48,
        _ => 64,
    };

    internal static ushort Index(byte[] field) => (ushort)(field[4] | field[5] << 8);

    // The dt field for a data type: the low byte of the index of its DEFTYPE. 0001h is reserved
    // in CiA 1301 (Table 63), so a BOOLEAN of the dictionary is indicated as no data type.
    internal static byte DataType(OdDataType type) => type == OdDataType.Boolean ? (byte)0 : (byte)type;
}
