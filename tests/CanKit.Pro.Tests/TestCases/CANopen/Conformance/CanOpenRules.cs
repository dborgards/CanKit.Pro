using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// The published replay registers. Identifiers are stable within each scope. Change the version
// when obligations change.
[ReplayCatalog]
internal static class CanOpenRules
{
    private const string Exp = "FR-CO-002", Seg = "FR-CO-003", Blk = "FR-CO-004";

    private static ReplayRule N(string id, string clause, string when, string act, string expect, string alternatives, string srs) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "SDO server", when, act, expect, alternatives, srs);

    private static ReplayRule P(string id, string clause, string when, string act, string expect, string srs) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "SDO server", when, act, expect, "None", srs);

    // Every obligation CiA 301 v4.2.0 §7.2.4 places on an SDO server, in this repository's words, with
    // the library's own choices as policy rows. Written from the specification, not from the tests:
    // a rule without a vector stays in the denominator and is reported as untested.
    internal static readonly ReplayRegister SdoServer = new("cia301.sdo.server", 2,
    [
        // Expedited and segmented download, §7.2.4.3.2 to 7.2.4.3.4.
        N("DL-INIT", "7.2.4.3.3", "Idle channel, writable object larger than four bytes",
            "Initiate a download with e = 0", "scs = 3 with the same multiplexer, every other bit and byte zero", "None", Seg),
        N("DL-INIT.SIZE", "7.2.4.3.3", "Idle channel", "Initiate with e = 0, s = 1 and the byte count in d, least significant byte first",
            "The count applies to the whole value transferred in the following segments", "s = 0 leaves the size open", Seg),
        N("DL-INIT.UNSIZED", "7.2.4.3.3, 7.2.4.3.4", "Idle channel, writable object larger than four bytes",
            "Initiate with e = 0 and s = 0, then send the segments", "The value is every byte received up to the segment with c = 1", "None", Seg),
        N("DL-EXP", "7.2.4.3.2, 7.2.4.3.3", "Idle channel, writable object of one to four bytes",
            "Initiate with e = 1, s = 1 and n = 4 minus the length", "scs = 3 completes the download, the object holds exactly 4 - n bytes", "None", Exp),
        N("DL-EXP.UNSIZED", "7.2.4.3.3", "Idle channel, writable object of one to four bytes",
            "Initiate with e = 1 and s = 0", "The download completes with the length the object defines", "None", Exp),
        N("DL-SEG", "7.2.4.3.4", "Segmented download open", "Send segments with the toggle starting at zero and alternating",
            "Each response is scs = 1 with the toggle of its request, every other bit and byte zero", "None", Seg),
        N("DL-SEG.N", "7.2.4.3.4", "Segmented download open", "Send a segment with n unused bytes",
            "Only bytes 1 to 7 - n contribute to the value", "None", Seg),
        N("DL-END", "7.2.4.3.2, 7.2.4.3.4", "At least the initiate accepted", "Send a segment with c = 1",
            "Its response completes the sequence and the object holds the complete value", "None", Seg),
        N("DL-TOGGLE", "7.2.4.3.2", "A segment was accepted", "Send the next segment with the same toggle",
            "The content of that segment does not contribute to the value", "The application may abort the download", Seg),
        N("DL-RESTART", "7.2.4.3.2", "Download open", "Initiate another download on the same channel",
            "The open sequence ends without success and a new one starts with toggle zero", "None", Seg),
        N("DL-ABORT.RX", "7.2.4.2.16, 7.2.4.3.2", "Download open", "Receive an abort from the client",
            "The sequence ends without success, nothing is answered and the channel accepts a new initiate", "None", Seg),
        N("DL-FAIL", "7.2.4.2.3, 7.2.4.2.4", "Idle channel or download open", "Receive a request the server cannot carry out",
            "An abort transfer instead of the response", "None", Exp),

        // Expedited and segmented upload, §7.2.4.3.5 to 7.2.4.3.7.
        N("UL-EXP", "7.2.4.3.5, 7.2.4.3.6", "Idle channel, readable object of one to four bytes", "Initiate an upload",
            "scs = 2 with e = 1, the same multiplexer and the data in d completes the upload. With s = 1, n is 4 minus the length",
            "s = 0 leaves the length to the object", Exp),
        N("UL-INIT", "7.2.4.3.6", "Idle channel, readable object larger than four bytes", "Initiate an upload",
            "scs = 2 with e = 0 and the same multiplexer. With s = 1, d holds the byte count, least significant byte first",
            "s = 0 with d zero leaves the size open", Seg),
        N("UL-SEG", "7.2.4.3.7", "Segmented upload open", "Request segments with the toggle starting at zero and alternating",
            "Each response is scs = 0 with the toggle of its request, at most seven data bytes and n counting the unused ones", "None", Seg),
        N("UL-END", "7.2.4.3.5, 7.2.4.3.7", "Segmented upload open", "Request segments until the value is exhausted",
            "c = 1 on the last segment only, and the segments together are the complete value", "None", Seg),
        N("UL-RESTART", "7.2.4.3.5", "Upload open", "Initiate another upload on the same channel",
            "The open sequence ends without success and a new one starts with toggle zero", "None", Seg),
        N("UL-ABORT.RX", "7.2.4.2.16, 7.2.4.3.5", "Upload open", "Receive an abort from the client",
            "The sequence ends without success, nothing is answered and the channel accepts a new initiate", "None", Seg),
        N("UL-FAIL", "7.2.4.2.6, 7.2.4.2.7", "Idle channel or upload open", "Receive a request the server cannot carry out",
            "An abort transfer instead of the response", "None", Exp),

        // Block download, §7.2.4.3.8 to 7.2.4.3.11. The server receives.
        N("BD-INIT", "7.2.4.3.9", "Idle channel, writable object", "Initiate a block download with ccs = 6, cs = 0",
            "scs = 5, ss = 0 with the same multiplexer, the server's CRC support and a block size from 1 to 127, reserved bytes zero", "None", Blk),
        N("BD-INIT.UNSIZED", "7.2.4.3.9", "Idle channel, writable object", "Initiate a block download with s = 0 and the size field zero",
            "The same response, and the value is every byte received up to the end request", "None", Blk),
        N("BD-ACK", "7.2.4.2.10, 7.2.4.3.10", "Block download in its sub-block phase", "Send a block with sequence numbers from 1 to the block size",
            "scs = 5, ss = 2 with ackseq naming the last segment received in sequence and a block size from 1 to 127 for the next block", "None", Blk),
        N("BD-GAP", "7.2.4.2.10, 7.2.4.3.10", "Block download in its sub-block phase", "Omit or reorder a segment within a block",
            "ackseq names the last segment before the gap, zero if the first one is missing, and the server accepts the rest again in the next block", "None", Blk),
        N("BD-LAST", "7.2.4.3.8, 7.2.4.3.10", "Block download in its sub-block phase", "Send a segment with c = 1",
            "After its acknowledgement the server expects the end request", "None", Blk),
        N("BD-END", "7.2.4.3.11", "Last block acknowledged", "End the block download with n unused bytes in the last segment",
            "scs = 5, ss = 1 and the object holds the data without those n bytes", "None", Blk),
        N("BD-CRC", "7.2.4.3.8, 7.2.4.3.11, 7.2.4.3.16", "Both sides announced CRC support", "End the block download with a checksum that differs from the data",
            "An abort transfer and no new value", "None", Blk),
        N("BD-NOCRC", "7.2.4.3.11", "At least one side announced no CRC support", "End the block download with crc = 0",
            "The download completes without a checksum comparison", "None", Blk),
        N("BD-ABORT.RX", "7.2.4.2.16, 7.2.4.3.8", "Block download open", "Receive an abort from the client",
            "The sequence ends without success and nothing is answered", "None", Blk),
        N("BD-FAIL", "7.2.4.2.9, 7.2.4.2.10, 7.2.4.2.11", "Idle channel or block download open", "Receive a request the server cannot carry out",
            "An abort transfer instead of the response", "None", Blk),

        // Block upload, §7.2.4.3.12 to 7.2.4.3.15. The server sends.
        N("BU-INIT", "7.2.4.3.13", "Idle channel, readable object", "Initiate a block upload with ccs = 5, cs = 0, a block size, CRC support and pst",
            "scs = 6, ss = 0 with the same multiplexer and the server's CRC support. With s = 1 the size field holds the byte count",
            "With pst > 0 and a value of at most pst bytes the server may answer with the SDO upload protocol", Blk),
        N("BU-BLKSIZE", "7.2.4.3.13, 7.2.4.3.14", "Idle channel or block upload open", "Announce a block size of 0 or above 127",
            "An abort transfer", "None", Blk),
        N("BU-SEQ", "7.2.4.2.14, 7.2.4.3.14", "Block upload initiated", "Start the upload with cs = 3",
            "Segments numbered from 1 up to the block size, c = 1 on the last segment of the value", "None", Blk),
        N("BU-RETRANSMIT", "7.2.4.2.14, 7.2.4.3.14", "A block was sent", "Acknowledge fewer segments than were sent, or none with ackseq = 0",
            "The next block starts with the first unacknowledged data and uses the block size of that acknowledgement", "None", Blk),
        N("BU-END", "7.2.4.3.15", "Last block of the value sent", "Acknowledge it in full",
            "scs = 6, ss = 1 with n unused bytes of the last segment and the CRC, or zero unless both sides announced support", "None", Blk),
        N("BU-CLOSE", "7.2.4.3.15", "End response sent", "Confirm with ccs = 5, cs = 1", "The upload is complete and nothing is answered", "None", Blk),
        N("BU-ABORT.RX", "7.2.4.2.16, 7.2.4.3.12", "Block upload open", "Receive an abort from the client",
            "The sequence ends and no further segment is sent", "None", Blk),

        // Abort transfer, §7.2.4.3.17.
        N("ABORT.FORMAT", "7.2.4.3.17", "Any request the server answers with an abort", "Observe the abort frame",
            "cs = 4 with the multiplexer of the transfer and the code as UNSIGNED32, least significant byte first", "None", Exp),
        N("ABORT.CODES", "7.2.4.3.17, Table 22", "Any request the server answers with an abort", "Observe the abort code",
            "One of the codes of Table 22. All others are reserved", "None", Exp),
        N("CRC.POLY", "7.2.4.3.16", "Block transfer with CRC on both sides", "Transfer known data",
            "The checksum uses x^16 + x^12 + x^5 + 1 from zero. 123456789 gives 31C3h", "None", Blk),

        // CanKit.Pro's choices where the specification leaves one.
        P("P-TOGGLE.ABORT", "7.2.4.3.2, 7.2.4.3.5 / Table 22", "A segment was accepted", "Repeat its toggle in a download or upload",
            "Abort 0503 0000h naming the object. A download leaves the previous value", Seg),
        P("P-COMMIT", "7.2.4.3.2 / FR-CO-003", "Download open, segmented or block", "Read the object before the transfer completes",
            "The previous value. The new one is visible only after the final response", Seg),
        P("P-IDLE.SERVER", "7.2.4.3.17 / SdoServerTimeout", "Segmented download open, timeout 100 ms", "Advance to 99 ms, then 100 ms without progress",
            "Silent at 99 ms, abort 0504 0000h at 100 ms, old value intact", Seg),
        P("P-CS", "7.2.4.3.17 / Table 22", "Idle channel", "Send a request with a command specifier the server does not know",
            "Abort 0504 0001h naming no object", Exp),
        P("P-SEQNO", "7.2.4.3.10 / Table 22", "Block download in its sub-block phase, block size three", "Send sequence number 4",
            "Abort 0504 0003h naming the object, previous value retained", Blk),
    ]);

    private static ReplayRule C(string id, string clause, string when, string act, string expect, string alternatives, string srs) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "SDO client", when, act, expect, alternatives, srs);

    private static ReplayRule CP(string id, string clause, string when, string act, string expect, string srs) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "SDO client", when, act, expect, "None", srs);

    // What CiA 301 v4.2.0 §7.2.4 asks of an SDO client in expedited, segmented and block transfers,
    // written from the specification like the server register.
    internal static readonly ReplayRegister SdoClient = new("cia301.sdo.client", 2,
    [
        C("DL-EXP", "7.2.4.3.3", "Idle channel", "Download one to four bytes",
            "ccs = 1 with e = 1, s = 1, n = 4 minus the length, the multiplexer and the data", "A segmented download of the same bytes", Exp),
        C("DL-INIT", "7.2.4.3.3", "Idle channel", "Download more than four bytes",
            "ccs = 1 with e = 0, the multiplexer and, with s = 1, the byte count, least significant byte first", "s = 0 with d zero", Seg),
        C("DL-WAIT", "7.2.4.2.3, 7.2.4.2.4", "A request is on the wire", "Wait without a response",
            "No further request: one confirmed service is outstanding at a time", "None", Seg),
        C("DL-SEG", "7.2.4.3.4", "Initiate confirmed with scs = 3", "Receive each response",
            "Segments with ccs = 0, toggle zero first and alternating, seven bytes each until the last", "None", Seg),
        C("DL-LAST", "7.2.4.3.4", "All but the last bytes confirmed", "Receive that response",
            "A segment with c = 1 and n counting its unused bytes", "None", Seg),
        C("DL-DONE", "7.2.4.3.2", "Expedited initiate or last segment sent", "Receive its response",
            "The download has succeeded and nothing more is sent", "None", Seg),
        C("UL-INIT", "7.2.4.3.6", "Idle channel", "Upload an object", "ccs = 2 with the multiplexer, every other bit and byte zero", "None", Exp),
        C("UL-EXP", "7.2.4.3.5, 7.2.4.3.6", "Upload initiated", "Receive scs = 2 with e = 1",
            "The upload has succeeded with 4 - n bytes for s = 1 and nothing more is sent", "None", Exp),
        C("UL-EXP.UNSIZED", "7.2.4.3.6", "Upload initiated", "Receive scs = 2 with e = 1 and s = 0",
            "The upload has succeeded with the data field as the server sent it", "None", Exp),
        C("UL-SEG", "7.2.4.3.7", "Upload initiate answered with e = 0", "Receive that response and each segment without c",
            "Requests with ccs = 3, toggle zero first and alternating, every other bit and byte zero", "None", Seg),
        C("UL-END", "7.2.4.3.5, 7.2.4.3.7", "Segmented upload open", "Receive a segment with c = 1",
            "The upload has succeeded with the 7 - n bytes of every segment in order, and nothing more is sent", "None", Seg),
        C("UL-TOGGLE", "7.2.4.3.5", "A segment was received", "Receive the next segment with the same toggle",
            "Its content is not part of the uploaded value", "The application may abort the upload", Seg),
        // Block download, §7.2.4.3.8 to 7.2.4.3.11. The client sends.
        C("BD-INIT", "7.2.4.3.9", "Idle channel", "Download an object in block mode",
            "ccs = 6, cs = 0 with the multiplexer and the client's CRC support. With s = 1 the size field holds the byte count",
            "s = 0 with a size field of zero", Blk),
        C("BD-SEG", "7.2.4.2.10, 7.2.4.3.10", "Initiate confirmed with a block size", "Receive that response",
            "Segments of seven bytes numbered from 1 without waiting in between, c = 1 on the last segment of the object", "None", Blk),
        C("BD-BLKSIZE", "7.2.4.2.10, 7.2.4.3.10", "A block size was announced by the initiate response or by an acknowledgement", "Send the next block",
            "At most that many segments, numbered from 1 again", "None", Blk),
        C("BD-RETRANSMIT", "7.2.4.2.10, 7.2.4.3.10", "A block was sent", "Receive an acknowledgement of fewer segments, or of none with ackseq = 0",
            "The next block starts with the data after the last acknowledged segment", "The application may abort the transfer", Blk),
        C("BD-END", "7.2.4.3.11", "Last block of the object sent", "Receive its acknowledgement in full",
            "ccs = 6, cs = 1 with n unused bytes of the last segment and the CRC of the object", "None", Blk),
        C("BD-NOCRC", "7.2.4.3.11", "Client or server announced no CRC support", "End the block download",
            "The crc field is zero", "None", Blk),
        C("BD-DONE", "7.2.4.2.11, 7.2.4.3.11", "End request sent", "Receive scs = 5, ss = 1",
            "The download has succeeded and nothing more is sent. Until then it is outstanding", "None", Blk),

        // Block upload, §7.2.4.3.12 to 7.2.4.3.15. The client receives.
        C("BU-INIT", "7.2.4.3.13", "Idle channel", "Upload an object in block mode",
            "ccs = 5, cs = 0 with the multiplexer, the client's CRC support, a block size of 1 to 127 and pst",
            "pst > 0 allows the server to answer with the SDO upload protocol", Blk),
        C("BU-START", "7.2.4.3.13", "Block upload initiated", "Receive scs = 6, ss = 0 for the multiplexer",
            "ccs = 5, cs = 3, every other bit and byte zero", "None", Blk),
        C("BU-ACK", "7.2.4.2.14, 7.2.4.3.14", "Upload started", "Receive a full block, or a segment with c = 1",
            "ccs = 5, cs = 2 with the sequence number of the last segment received and the block size for the next block. Nothing before that",
            "The client may change the block size with each acknowledgement", Blk),
        C("BU-GAP", "7.2.4.2.14, 7.2.4.3.14", "Upload started", "Receive a block with a segment missing",
            "ackseq names the last segment received in sequence, zero if the first is missing. Later segments of that block are not part of the value",
            "None", Blk),
        C("BU-END", "7.2.4.3.15", "Last segment acknowledged", "Receive scs = 6, ss = 1 with n and a matching CRC",
            "ccs = 5, cs = 1 and the upload has succeeded with the segment data less the last n bytes", "None", Blk),
        C("BU-CRC", "7.2.4.3.12, 7.2.4.3.16", "Both sides announced CRC support", "Receive an end with a CRC that differs from the received data",
            "An abort transfer and the upload has failed", "None", Blk),
        C("BU-NOCRC", "7.2.4.3.15", "Client or server announced no CRC support", "Receive an end with crc = 0",
            "The upload succeeds without a checksum comparison", "None", Blk),
        C("BU-UNSIZED", "7.2.4.3.13", "Block upload initiated", "Receive the initiate response with s = 0",
            "The upload proceeds and the length follows from the segments and n", "None", Blk),

        C("ABORT.RX", "7.2.4.2.16", "A confirmed service is outstanding", "Receive an abort for the transfer",
            "The transfer has failed with the server's code and nothing is answered", "None", Exp),
        C("ABORT.FORMAT", "7.2.4.3.17", "Any transfer the client gives up", "Observe the abort frame",
            "cs = 4 with the multiplexer of the transfer and a code of Table 22 as UNSIGNED32, least significant byte first", "None", Exp),

        // CanKit.Pro's choices where the specification leaves one.
        CP("P-EXP", "7.2.4.3.3 / FR-CO-002", "Idle channel", "Download one to four bytes, or more",
            "Expedited up to four bytes, segmented with the size indicated above", Exp),
        CP("P-TOGGLE.ABORT", "7.2.4.3.2, 7.2.4.3.5 / Table 22", "A segment is outstanding", "Receive a response with the other toggle",
            "Abort 0503 0000h, the transfer has failed at the client", Seg),
        CP("P-CS", "7.2.4.3.17 / HandleSdoClientResponse", "A request is outstanding", "Receive a response of another service for the same object",
            "Nothing is sent and the transfer stays open for the right response", Exp),
        CP("P-MUX", "7.2.4.3.3 / cia301-sdo-replay.md", "A request is outstanding", "Receive a response naming another sub-index",
            "Nothing is sent and the transfer stays open for the right response", Exp),
        CP("P-PST", "7.2.4.3.13 / BeginSdoBlockUpload", "Idle channel", "Upload in block mode, then receive an SDO upload response",
            "pst = 0 in the request. The response of the other protocol is not taken and the upload stays open", Blk),
        CP("P-BLKSIZE", "7.2.4.3.9, 7.2.4.3.10 / Table 22", "Block download open", "Receive a block size of 0 or above 127",
            "Abort 0504 0002h, the transfer has failed at the client", Blk),
        CP("P-ACKSEQ", "7.2.4.3.10 / SdoBlockMaxRetransmissions", "A block of three segments was sent", "Receive ackseq = 4, or a fourth request to retransmit",
            "Abort 0800 0000h, the transfer has failed at the client", Blk),
        CP("P-SEQNO", "7.2.4.3.14 / Table 22", "Upload started with block size three", "Receive sequence number 0 or 4",
            "Abort 0504 0003h, the transfer has failed at the client", Blk),
        CP("P-SIZE", "7.2.4.3.13 / Table 22", "Upload started with a size of 14 or 16 bytes", "Receive 15 bytes and the end",
            "Abort 0607 0012h for too many bytes and 0607 0013h for too few", Blk),
        CP("P-IDLE.CLIENT", "7.2.4.3.17 / SdoTimeout", "A request is outstanding, timeout 100 ms", "Advance to 99 ms, then 100 ms without a response",
            "Silent and pending at 99 ms, abort 0504 0000h at 100 ms, the transfer has failed at the client", Seg),
    ]);

    // A strict subset of cia304-srdo-replay.md, not yet checked against the text of EN 50325-5.
    internal static readonly ReplayRegister Srdo = new("cia304.passive.single", 1,
    [
        new("INV.MATCH", RuleKind.Normative, "EN 50325-5", "2010", "7.1.1", "Passive SRDO observer",
            "11h pending, both windows open", "Capture EEh", "Pair decodes to 11h", "None", "FR-CO-061"),
        new("P-RACE.SRVT", RuleKind.Policy, "EN 50325-5", "2010", "7.1.2 / ForeignSrdoMonitor", "Passive SRDO observer",
            "11h pending, SRVT 10 ms, SCT 30 ms", "Capture EEh exactly at SRVT",
            "Validation expires before the inverse, out of order, no current value", "None", "FR-CO-061")
    ]);
}
