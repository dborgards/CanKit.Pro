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

    private static ReplayRule M(string id, string clause, string when, string act, string expect, string srs, string alternatives = "None", string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "NMT slave", when, act, expect, alternatives, srs, excluded);

    private static ReplayRule MP(string id, string clause, string when, string act, string expect, string srs) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "NMT slave", when, act, expect, "None", srs);

    private const string Nmt = "FR-CO-007", Hb = "FR-CO-008", Guard = "FR-CO-009", Life = "FR-CO-021", Behaviour = "FR-CO-011";

    // What CiA 301 v4.2.0 clause 7.2.8 and the state machine of clause 7.3.2 ask of an NMT slave:
    // node control, boot-up, heartbeat production and the response of node guarding. The NMT
    // master, the heartbeat consumer and the guarding master are roles of their own.
    internal static readonly ReplayRegister NmtSlave = new("cia301.nmt.slave", 5,
    [
        // State machine, clause 7.3.2 with Figure 48, and node control, clause 7.2.8.3.1.
        M("NMT.BOOT", "7.3.2.1, 7.2.8.3.3", "Power-on", "Observe the device",
            "One message on 700h + node-ID with one byte of value 0, and the state Pre-operational", Nmt),
        M("NMT.START", "7.2.8.3.1.1, 7.3.2.1 Figure 48", "Pre-operational or Stopped", "Receive cs = 1 for the node-ID", "Operational. Nothing is sent", Nmt),
        M("NMT.STOP", "7.2.8.3.1.2, 7.3.2.1 Figure 48", "Pre-operational or Operational", "Receive cs = 2 for the node-ID", "Stopped. Nothing is sent", Nmt),
        M("NMT.PREOP", "7.2.8.3.1.3, 7.3.2.1 Figure 48", "Operational or Stopped", "Receive cs = 128 for the node-ID", "Pre-operational. Nothing is sent", Nmt),
        M("NMT.RESET.NODE", "7.2.8.3.1.4, 7.3.2.2.1", "Pre-operational, Operational or Stopped", "Receive cs = 129 for the node-ID",
            "The device passes through Initialisation: a boot-up message, then Pre-operational", Nmt),
        M("NMT.RESET.COMM", "7.2.8.3.1.5, 7.3.2.2.1", "Pre-operational, Operational or Stopped", "Receive cs = 130 for the node-ID",
            "The device passes through Initialisation: a boot-up message, then Pre-operational", Nmt),
        M("NMT.ADDRESS", "7.2.8.2.1, 7.3.3", "Any state", "Receive a node control command for node-ID 0, or for another node-ID",
            "Node-ID 0 addresses every device. A command for another node-ID changes nothing", Nmt),
        M("NMT.RESET.VALUES", "7.3.2.2.1", "A communication parameter changed by SDO", "Reset communication, or reset node",
            "The parameter has its power-on value again", Nmt),

        // Table 37, clause 7.3.2.2.5.
        M("STATE.SDO", "7.3.2.2.2 to 7.3.2.2.5 Table 37", "Pre-operational, Operational or Stopped", "Send an SDO request",
            "Served in Pre-operational and Operational. In Stopped nothing is answered", Nmt),
        M("STATE.CONTROL", "7.3.2.2.4, 7.3.2.2.5 Table 37", "Stopped", "Send node control commands, wait for a heartbeat, poll the guarding",
            "Node control and error control work as in the other states", Nmt),
        M("STATE.OBJECTS", "7.3.2.2.5 Table 37", "Pre-operational, Operational or Stopped", "Use PDO, SYNC, TIME or EMCY",
            "PDO in Operational only. SYNC, TIME and EMCY in Pre-operational and Operational", Nmt,
            excluded: "These rows of Table 37 are replayed with the registers of those objects: STATE of cia301.pdo.producer and cia301.pdo.consumer, " +
                "STATE.STOPPED of cia301.sync.producer, RX.STATE of cia301.sync.consumer, and STATE.STOPPED of cia301.emcy.producer. TIME has no register yet"),

        // Heartbeat, clause 7.2.8.3.2.2.
        M("HB.FORMAT", "7.2.8.3.2.2", "Heartbeat producer time set", "Observe a heartbeat in each state",
            "700h + node-ID with one byte: bit 7 zero, state 127 in Pre-operational, 5 in Operational, 4 in Stopped", Hb),
        M("HB.CYCLE", "7.2.8.3.2.2, 7.5.2.20", "Heartbeat producer time set to a value in milliseconds", "Let that time pass, repeatedly",
            "One heartbeat per producer time", Hb),
        M("HB.OFF", "7.5.2.20", "Heartbeat producer time 0, or set back to 0", "Let time pass", "No heartbeat", Hb),
        M("HB.START", "7.2.8.3.2.2", "A device that starts with a heartbeat producer time other than 0", "Power-on, or a reset of the communication or of the node",
            "The boot-up message stands alone and counts as the first heartbeat: the cycle counts from it, and the next heartbeat follows one producer time later", Hb),

        // Node guarding, clause 7.2.8.3.2.1.
        M("GUARD.RESPONSE", "7.2.8.3.2.1", "Heartbeat producer time 0", "Send a remote frame on 700h + node-ID",
            "A data frame on that CAN-ID with one byte: the state in bits 0 to 6", Guard),
        M("GUARD.TOGGLE", "7.2.8.3.2.1", "Guarding polled repeatedly", "Observe bit 7 of the responses",
            "0 in the first response, then alternating. Back to 0 after reset communication and after no other change of state", Guard),
        M("GUARD.EXCLUSIVE", "7.2.8.3.2.2", "Heartbeat producer time other than 0", "Send the remote frame of node guarding",
            "Not answered: with a producer time other than 0 the heartbeat protocol is the one in use", Guard),
        M("GUARD.LIFE", "7.2.8.2.2.2, 7.2.8.3.2.1", "Guard time and life time factor set, and the device has been polled", "Stop polling",
            "The life guarding event is indicated as occurred when guard time x life time factor has passed since the last poll, not before", Life),
        M("GUARD.LIFE.RESOLVED", "7.2.8.2.2.2", "The life guarding event has occurred", "Poll the device again",
            "The poll is answered and the event is indicated as resolved. The node life time runs from that poll", Life),
        M("GUARD.LIFE.OFF", "7.5.2.11, 7.5.2.12", "Guard time 0, or life time factor 0", "Poll the device, then stop polling",
            "No life guarding event. The polls are answered all the same", Life),
        M("GUARD.LIFE.OBJECTS", "7.5.2.11, 7.5.2.12", "Power-on", "Read 100Ch and 100Dh, and write them",
            "Both are 0 and take a new value: the guard time in milliseconds as UNSIGNED16, the life time factor as UNSIGNED8", Life),
        M("BEHAVIOUR.LIFE", "7.5.2.32 Table 63", "A device with the error behaviour object, Operational, life guarding running", "Stop polling",
            "With the life guarding event the device enters Pre-operational with 00h, stays with 01h and enters Stopped with 02h", Behaviour),

        // CanKit.Pro's choices where the specification leaves one.
        MP("P-LIFE.FIRST", "7.2.8.3.2.1 / OnGuardingPollReceived", "Guard time and life time factor set", "Do not poll the device at all",
            "No life guarding event: the node life time starts with the first poll", Life),
        MP("P-LIFE.ONCE", "7.2.8.2.2.2 / OnLifeGuardingExpired", "The life guarding event has occurred", "Let the polls stay away",
            "The event is not repeated. The next poll resolves it", Life),
        MP("P-LIFE.CHANGE", "7.5.2.11, 7.5.2.12 / ApplyLifeGuardingConfiguration", "Life guarding running", "Write another guard time or life time factor, or 0",
            "The node life time runs anew with the new values from the write. With 0 life guarding ends, and an event that has occurred is dropped without being indicated as resolved", Life),
        MP("P-BEHAVIOUR.LIFE.RESOLVED", "7.5.2.32 / OnGuardingPollReceived", "The device has left Operational for a life guarding event", "Poll the device again",
            "The event is resolved and the state stays. Until then a command to Operational leads to the state 1029h names", Behaviour),
        MP("P-NMT.CS", "7.2.8.3.1 / HandleNmtCommand", "Pre-operational", "Receive a command specifier other than 1, 2, 128, 129 and 130",
            "Nothing changes and nothing is sent", Nmt),
        MP("P-NMT.LENGTH", "7.2.8.3.1 / HandleNmtCommand", "Pre-operational", "Receive a node control frame with one byte, or with three",
            "One byte is ignored. Of a longer frame the first two bytes are taken", Nmt),
        MP("P-HB.FIRST", "7.2.8.3.2.2 / 1017h", "Heartbeat producer time written by SDO", "Observe when the first heartbeat leaves",
            "One producer time after the write, not with it", Hb),
        MP("P-HB.LATE", "7.2.8.3.2.2 / HeartbeatProducer", "Heartbeat producer time set", "Handle a tick late, by less than a producer time or by several",
            "The cycle keeps its grid: the late heartbeat leaves at once and the next one at its own time. Of several ticks overdue one heartbeat is sent and the others are skipped", Hb),
        MP("P-HB.CHANGE", "7.2.8.3.2.2 / ApplyNmtTransition", "Heartbeat producer time set, or 0", "Change the state by node control",
            "With the producer on a heartbeat with the new state leaves at once and the cycle does not move. With the producer off nothing is sent", Hb),
    ]);

    private static ReplayRule E(string id, string clause, string when, string act, string expect, string srs = Emcy, string alternatives = "None", string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "EMCY producer", when, act, expect, alternatives, srs, excluded);

    private static ReplayRule EP(string id, string clause, string when, string act, string expect, string srs = Emcy) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "EMCY producer", when, act, expect, "None", srs);

    private const string Emcy = "FR-CO-011", History = "FR-CO-062", CobId = "FR-CO-018";

    // What CiA 301 v4.2.0 clause 7.2.7 asks of an emergency producer, with the objects it depends
    // on: 1001h, 1003h, 1014h and 1015h. The application decides what an error is and reports it.
    // The emergency consumer is a role of its own.
    internal static readonly ReplayRegister EmcyProducer = new("cia301.emcy.producer", 3,
    [
        // Emergency state machine and protocol, clause 7.2.7.
        E("EMCY.FREE", "7.2.7.1 transition 0", "Power-on without an error", "Observe the device",
            "No emergency object. The error register is 0 and the error history is empty"),
        E("EMCY.FORMAT", "7.2.7.2.1, 7.2.7.3.1", "An error is reported", "Observe the emergency object",
            "CAN-ID 80h + node-ID with eight bytes: the error code least significant byte first, the error register, five bytes of the manufacturer-specific field"),
        E("EMCY.ERROR", "7.2.7.1 transitions 1 and 3", "Error free, or an error already present", "Report an error",
            "One emergency object with that error code and the error register"),
        E("EMCY.ONCE", "7.2.7.1", "An error was reported", "Let time pass", "No further emergency object as long as no new error is reported"),
        E("EMCY.RESET", "7.2.7.1 transition 4, Table 26", "An error was reported", "Report that all errors are gone",
            "One emergency object with error code 0000h, and the error register is 0"),
        E("EMCY.CODES", "7.2.7.1", "Error free", "Report 1000h, then 0000h", "Both error codes are transmitted"),
        E("EMCY.RTR", "7.2.7.3.1", "Error free, or an error present", "Send a remote frame on the CAN-ID of the emergency object", "Not answered"),

        // Error register, clause 7.5.2.2.
        E("REGISTER.VALUE", "7.5.2.2", "An error was reported with a set of register bits", "Read 1001h", "The register the emergency object carried"),
        E("REGISTER.GENERIC", "7.5.2.2 Table 54", "Error free, or an error present", "Report an error whose register names a specific bit only, or none, or an error reset that leaves one",
            "Bit 0 is set as well: the generic error is signalled at any error situation"),
        E("REGISTER.RESERVED", "7.5.2.2 Table 54", "Error free", "Report an error with bit 6 of the register set", "Bit 6 is transmitted and read as 0"),

        // Pre-defined error field, clause 7.5.2.4.
        E("HISTORY.COUNT", "7.5.2.4", "Errors were reported", "Read 1003h:00h", "The number of errors recorded", History),
        E("HISTORY.ORDER", "7.5.2.4, 7.2.7.1 transition 3", "Errors were reported one after another", "Read 1003h:01h and the following sub-indices",
            "The newest error at sub-index 01h, older ones at the next higher sub-indices. The error code is in the lower 16 bits", History),
        E("HISTORY.CLEAR", "7.5.2.4", "Errors were reported", "Write 00h to 1003h:00h", "The history is empty", History),
        E("HISTORY.WRITE", "7.5.2.4", "Any history", "Write a value other than 00h to 1003h:00h", "Abort 0609 0030h and the history is unchanged", History),

        // COB-ID EMCY, clause 7.5.2.17.
        E("COBID.DEFAULT", "7.5.2.17, 7.3.3 Table 39", "Power-on", "Read 1014h", "80h + node-ID with bit 31 clear", CobId),
        E("COBID.VALID", "7.5.2.17 Table 59", "Bit 31 of 1014h set by SDO", "Report an error", "No emergency object is transmitted", CobId),
        E("COBID.LOCKED", "7.5.2.17", "1014h valid", "Write another CAN-ID with bit 31 clear", "The CAN-ID is not changed", CobId),
        E("COBID.CHANGE", "7.5.2.17", "1014h set invalid", "Write another CAN-ID with bit 31 set, then clear bit 31, then report an error",
            "The emergency object leaves on the new CAN-ID", CobId),
        E("COBID.FRAME", "7.5.2.17", "A device for the CAN base frame format", "Write 1014h with bit 29 set", "Abort 0609 0030h", CobId),

        // NMT states, clause 7.3.2.2.
        E("STATE.STOPPED", "7.3.2.2.4, 7.3.2.2.5 Table 37", "Stopped", "Report an error", "No emergency object while the device is in Stopped"),
        // The inhibit time, clauses 4.4.1 and 7.5.2.18. Object 1015h is optional.
        E("INHIBIT", "4.4.1, 7.2.7.2.1, 7.5.2.18", "1015h set to n", "Report errors in a row",
            "At least n times 100 microseconds between two emergency objects, the one that reports an error reset included. 0 disables the inhibit time"),
        E("INHIBIT.OBJECT", "7.5.2.18", "A device with object 1015h", "Read and write it",
            "UNSIGNED16, read and written, 0 by default and again after a reset of the communication. A value of another length is refused"),
        // Bus-off is the communication error replayed here. The heartbeat event is replayed as
        // BEHAVIOUR.DEFAULT, BEHAVIOUR.NONE and BEHAVIOUR.STOPPED of cia301.heartbeat.consumer,
        // the life guarding event as BEHAVIOUR.LIFE of cia301.nmt.slave.
        E("BEHAVIOUR", "7.2.7.1, 7.5.2.32 Table 63", "A device with the error behaviour object, Operational", "Let the CAN controller go bus-off",
            "The device enters Pre-operational with 00h in 1029h, stays with 01h and enters Stopped with 02h"),

        // CanKit.Pro's choices where the specification leaves one.
        EP("P-BUSOFF.POLL", "7.5.2.32 / BusStateMonitor", "A device with the error behaviour object, Operational", "Let the CAN controller go bus-off",
            "The device reads the state of its controller every 50 ms and reacts when it reads bus-off, not before"),
        EP("P-BUSOFF.RECOVERY", "7.5.2.32 / ObserveControllerEmcyState", "The device has left Operational for a bus-off", "Command it to Operational, let the controller recover, and command it again",
            "While the controller is bus-off the command leads to the state 1029h names. Its recovery leaves the state, and the next command is followed"),
        EP("P-BUSOFF.OPT-IN", "7.5.2.32 / CanOpenNodeOptions.EnableErrorBehavior", "A device without EnableErrorBehavior, Operational", "Let the CAN controller go bus-off",
            "The device stays Operational: the default of the clause is followed only with the option, as P-BEHAVIOUR.OPT-IN of cia301.heartbeat.consumer says"),
        EP("P-CONTROLLER.PASSIVE", "7.2.7.1 Table 26 / CanOpenNodeOptions.EmitControllerErrorEmcy", "A device with that option, error free", "Let the CAN controller go error passive, then error active again",
            "An emergency object with 8120h and the communication bit of the register when error passive is read, ended with 0000h when error active is read. Without the option nothing is sent"),
        EP("P-CONTROLLER.RECOVERED", "7.2.7.1 Table 26 / CanOpenNodeOptions.EmitBusOffRecoveryEmcy", "A device with that option", "Let the CAN controller go bus-off and recover",
            "An emergency object with 8140h when the recovery is read, followed at once by 0000h: the recovery is an event and no lasting error. Without the option nothing is sent"),
        EP("P-INHIBIT.OPT-IN", "7.5.2.18 / CanOpenNodeOptions.EnableEmcyInhibit", "A device without EnableEmcyInhibit", "Read 1015h and report errors in a row",
            "The optional object does not exist, abort 0602 0000h, and no emergency object waits"),
        EP("P-INHIBIT.ORDER", "7.5.2.18 / SendWithEmcyInhibitAsync", "An inhibit time", "Report several errors within it",
            "Every emergency object leaves, in the order reported, one per inhibit time. None is dropped and none replaces another, unlike the events of a PDO"),
        EP("P-INHIBIT.PROMPT", "7.5.2.18 / WaitForEmcySlot", "An inhibit time", "Report an error when the time has passed since the last emergency object, or as the first after boot-up",
            "The emergency object leaves at once: the inhibit time delays nothing it does not have to"),
        EP("P-INHIBIT.CHANGE", "7.5.2.18 / ApplyEmcyInhibitConfiguration", "An emergency object waits for its inhibit time", "Write another value to 1015h",
            "The new value counts for the one that waits, from the emergency object before it: it leaves at once where that time has passed, and waits for the rest where not"),
        EP("P-INHIBIT.STOPPED", "7.3.2.2.5 Table 37, 7.5.2.18 / WaitForEmcySlot", "An emergency object waits for its inhibit time", "Command the device to Stopped and, later, out of it",
            "It keeps waiting in Stopped, however long, and leaves when the device leaves Stopped and the inhibit time has passed. The one kept back in Stopped, P-PENDING, follows an inhibit time later"),
        EP("P-INHIBIT.RESET", "7.5.2.18 / ICanOpenNode.SendEmcyAsync", "An emergency object waits for its inhibit time", "Reset the communication or the node",
            "The one that waits is dropped. After the boot-up the inhibit time starts afresh: the next emergency object leaves at once"),
        EP("P-INHIBIT.DISABLED", "7.5.2.17, 7.5.2.18 / WaitForEmcySlot", "An emergency object waits for its inhibit time", "Set bit 31 of 1014h",
            "The one that waits is released without a frame, and 1001h keeps what the last emergency object carried"),
        EP("P-PENDING", "7.3.2.2.4 / SendEmcyAsync", "Errors reported in Stopped", "Leave Stopped",
            "The most recent one is transmitted, the earlier ones are not"),
        EP("P-DISABLED", "7.5.2.17 / SendEmcyAsync", "Bit 31 of 1014h set", "Report an error", "The application is told that the report was not taken"),
        EP("P-HISTORY.EMPTY", "7.5.2.4 NOTE", "Empty history", "Read 1003h:01h", "Abort 0800 0024h", History),
        EP("P-HISTORY.RESET", "7.5.2.4 / 1003h", "An error was reported", "Report that all errors are gone", "The history keeps the error and gains no entry for 0000h", History),
        EP("P-HISTORY.CAPACITY", "7.5.2.4 / ErrorHistoryCapacity", "A history of four entries, full", "Report a fifth error",
            "Four entries, the oldest one dropped", History),
        EP("P-HISTORY.INFO", "7.5.2.4 Figure 53 / 1003h", "Error free", "Report an error with a manufacturer-specific field",
            "The upper 16 bits of the entry are the first two bytes of that field, least significant byte first", History),
    ]);

    private static ReplayRule Y(string role, string id, string clause, string when, string act, string expect, string srs = Sync, string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, role, when, act, expect, "None", srs, excluded);

    private static ReplayRule YP(string role, string id, string clause, string when, string act, string expect, string srs = Sync) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, role, when, act, expect, "None", srs);

    private const string Sync = "FR-CO-010", SyncCounter = "FR-CO-052", SyncProducer = "SYNC producer", SyncConsumer = "SYNC consumer";

    // What CiA 301 v4.2.0 clause 7.2.5 asks of the device that generates the SYNC, with the objects
    // that configure it: 1005h, 1006h and 1019h.
    internal static readonly ReplayRegister SyncProducerRules = new("cia301.sync.producer", 2,
    [
        Y(SyncProducer, "SYNC.OFF", "7.5.2.5 Table 55, 7.5.2.6", "Power-on, or bit 30 of 1005h clear, or 1006h zero", "Let time pass",
            "No SYNC. A device generates it only with bit 30 set and a cycle period other than 0"),
        Y(SyncProducer, "SYNC.FORMAT", "7.2.5.3.1, 7.5.2.5, 7.5.2.22", "Generating with 1019h = 0", "Observe the SYNC",
            "A frame on the CAN-ID of 1005h, 80h by default, with a data length of 0"),
        Y(SyncProducer, "SYNC.PERIOD", "7.2.5.1, 7.5.2.6", "Generating with a cycle period in microseconds", "Let that period pass, repeatedly",
            "One SYNC per period"),
        Y(SyncProducer, "SYNC.START", "7.5.2.5, 7.5.2.6", "Bit 30 set with a period configured, or a period set with bit 30 set", "Let one period pass",
            "The first SYNC has left within it"),
        Y(SyncProducer, "SYNC.STOP", "7.5.2.5 Table 55, 7.5.2.6", "Generating", "Clear bit 30, or set the period to 0", "No further SYNC"),
        Y(SyncProducer, "PERIOD.CHANGE", "7.5.2.6", "Generating", "Write another period",
            "The next SYNC leaves within one period of the new value, and the following ones at that period"),
        Y(SyncProducer, "COUNTER.LENGTH", "7.5.2.22", "1019h = 0, or 2 to 240", "Observe the SYNC",
            "A data length of 0 for 0, of 1 with the counter in the byte otherwise", SyncCounter),
        Y(SyncProducer, "COUNTER.SEQUENCE", "7.2.5.2.2", "Generating with a counter", "Observe consecutive SYNCs",
            "The counter grows by 1 with every transmission up to the value of 1019h and is 1 in the one after", SyncCounter),
        Y(SyncProducer, "COUNTER.START", "7.5.2.5, 7.5.2.6", "A counter that has advanced", "Clear and set bit 30, or set the period to 0 and back",
            "The first SYNC after it carries 1", SyncCounter),
        Y(SyncProducer, "COUNTER.STOPPED", "7.2.5.2.2", "A counter that has advanced", "Stop the device, then enter Pre-operational or Operational",
            "The first SYNC after it carries 1", SyncCounter),
        Y(SyncProducer, "COUNTER.LOCKED", "7.5.2.22", "A cycle period other than 0", "Write another value to 1019h",
            "Abort 0800 0022h or 0800 0000h. With a period of 0 the value is taken", SyncCounter),
        Y(SyncProducer, "COBID.LOCKED", "7.5.2.5", "Bit 30 of 1005h set", "Write another CAN-ID with bit 30 set", "The CAN-ID is not changed", CobId),
        Y(SyncProducer, "COBID.CHANGE", "7.5.2.5", "Bit 30 clear", "Write another CAN-ID, then set bit 30", "The SYNC leaves on the new CAN-ID", CobId),
        Y(SyncProducer, "COBID.FRAME", "7.5.2.5", "A device for the CAN base frame format", "Write 1005h with bit 29 set", "Abort 0609 0030h", CobId),
        Y(SyncProducer, "STATE.STOPPED", "7.3.2.2.5 Table 37", "Generating", "Stop the device", "No SYNC while it is in Stopped. In Pre-operational and Operational it generates"),

        YP(SyncProducer, "P-FIRST", "7.5.2.5, 7.5.2.6 / ApplySyncConfiguration", "Bit 30 set, or a period written", "Observe when the first SYNC leaves",
            "One full period after the write, not earlier"),
        YP(SyncProducer, "P-RESUME", "7.3.2.2.5 Table 37 / ScheduleSyncProducerTick", "Generating, then Stopped for a while", "Leave Stopped",
            "The cycle went on in Stopped: the next SYNC leaves at its next tick, not one period after the state change"),
        YP(SyncProducer, "P-LATE", "7.2.5.1, 7.5.2.6 / ArmSyncProducerTick", "Generating", "Handle a tick late, by less than a period or by several",
            "The cycle keeps its grid: the late SYNC leaves at once and the next one at its own time. Of several ticks overdue one SYNC is sent and the others are skipped, and the counter counts SYNCs, not ticks"),
        YP(SyncProducer, "P-COUNTER.RESERVED", "7.5.2.22 / ValidateSyncCounterOverflow", "A cycle period of 0", "Write 1, or 241 to 255, to 1019h",
            "Abort 0609 0030h", SyncCounter),
        YP(SyncProducer, "P-OWN", "7.2.5.2.2 / HandleSync", "Generating", "Observe the device's own indication",
            "The device takes the SYNC it generated as a SYNC of its own"),
    ]);

    // What the same clauses ask of a device that receives the SYNC. What a SYNC does to a PDO is in
    // the scope of the PDO, and so is the synchronous window 1007h.
    internal static readonly ReplayRegister SyncConsumerRules = new("cia301.sync.consumer", 1,
    [
        Y(SyncConsumer, "RX.INDICATION", "7.2.5.2.2, 7.2.5.3.1", "Pre-operational or Operational, 1019h = 0", "Receive a frame of data length 0 on the CAN-ID of 1005h",
            "The SYNC is indicated"),
        Y(SyncConsumer, "RX.COBID", "7.5.2.5", "1005h set to another CAN-ID", "Receive a frame on the old CAN-ID, then on the new one",
            "Only the one on the CAN-ID of 1005h is a SYNC", CobId),
        Y(SyncConsumer, "RX.COUNTER", "7.5.2.22", "1019h = 4", "Receive SYNCs with counters out of sequence and above 4",
            "Each is indicated with its counter. The consumer does not hold the counter against its own overflow value", SyncCounter),
        Y(SyncConsumer, "RX.STATE", "7.3.2.2.4, 7.3.2.2.5 Table 37", "Stopped", "Receive a SYNC", "Not indicated. After leaving Stopped it is again"),
        Y(SyncConsumer, "RX.PDO", "7.2.5.1, 7.5.2.7, 7.5.2.37", "Synchronous PDOs configured", "Receive a SYNC",
            "Synchronous TPDOs are sent and synchronous RPDOs applied, within the synchronous window",
            excluded: "Replayed with the PDO: TYPE.ACYCLIC, TYPE.CYCLIC and TYPE.RTR.SYNC of cia301.pdo.producer, TYPE.SYNC and WINDOW of cia301.pdo.consumer"),

        YP(SyncConsumer, "P-RX.LENGTH", "7.5.2.22 / TryAcceptSync", "1019h = 0, or 2 to 240", "Receive a SYNC of the other data length, then one of the right length",
            "Not indicated, and EMCY 8240h with register 11h, once. The right length is indicated again and ends the error with EMCY 0000h", SyncCounter),
        YP(SyncConsumer, "P-RX.RESERVED", "7.5.2.22 / TryAcceptSync", "1019h = 4", "Receive a SYNC with counter 0, or 241 to 255",
            "Not indicated and no EMCY: these values are no counter", SyncCounter),
    ]);

    private static ReplayRule T(string id, string clause, string when, string act, string expect, string srs, string alternatives = "None", string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "PDO producer", when, act, expect, alternatives, srs, excluded);

    private static ReplayRule TP(string id, string clause, string when, string act, string expect, string srs) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "PDO producer", when, act, expect, "None", srs);

    private const string Map = "FR-CO-005", MapCheck = "FR-CO-020", Trigger = "FR-CO-006", Types = "FR-CO-015", Timing = "FR-CO-016",
        States = "FR-CO-022", Window = "FR-CO-053";

    // What CiA 301 v4.2.0 asks of a device that transmits a PDO: clause 7.2.2, the communication
    // parameter 1800h (clause 7.5.2.37) and the mapping parameter 1A00h (clause 7.5.2.38). The
    // parameters are written by SDO, which takes a device that lets them be written. The
    // multiplex PDO of clause 7.2.3, the mapping values FEh and FFh with it, is a scope of its own.
    internal static readonly ReplayRegister PdoProducer = new("cia301.pdo.producer", 1,
    [
        // The communication parameter, clause 7.5.2.37.
        T("COMM.RECORD", "7.5.2.37", "A device with inhibit time, event timer and SYNC start value", "Read sub-index 00h, and read and write sub-index 04h",
            "Sub-index 00h is 06h. Sub-index 04h is not there: abort 0609 0011h on both", CobId),
        T("COMM.CONNECTION", "7.5.2.37 Table 71, 7.3.3", "Power-on", "Read sub-index 01h of 1800h to 1803h",
            "The CAN-IDs 180h, 280h, 380h and 480h + node-ID in the base frame format", CobId),
        T("COBID.VALID", "7.5.2.37 Table 70", "A TPDO with its event", "Clear bit 31, then set it",
            "With the bit clear the PDO is transmitted. With the bit set it does not exist and nothing is transmitted", CobId),
        T("COBID.LOCKED", "7.5.2.37", "Bit 31 clear", "Write another CAN-ID, or another frame bit",
            "Refused, here with abort 0609 0030h, and the PDO keeps its CAN-ID. Bit 30 alone may change", CobId,
            alternatives: "The abort code is given only for a device that supports no more than enabling and disabling"),
        T("COBID.RTR", "7.5.2.37 Table 70, 7.2.2.5.2", "A TPDO that answers a remote frame", "Send the remote frame with bit 30 clear, then with it set",
            "Answered with the PDO while the bit is clear, not answered while it is set", CobId),
        T("COBID.FRAME", "7.5.2.37 Table 70", "Bit 31 set", "Write a 29-bit CAN-ID with bit 29 set and clear bit 31",
            "The PDO leaves on the 29-bit CAN-ID", CobId, alternatives: "A device for the CAN base frame format only: abort 0609 0030h"),
        T("COBID.RESTRICTED", "7.3.5 Table 40", "Bit 31 set", "Write a CAN-ID of Table 40, and the CAN-IDs next to its ranges",
            "The restricted ones are refused, here with abort 0609 0030h. The others are taken", CobId),

        // The transmission type, Table 72, with clauses 7.2.2.2 and 7.2.2.3.
        T("TYPE.RESERVED", "7.5.2.37 Table 72", "Bit 31 set", "Write F1h to FBh to sub-index 02h", "Abort 0609 0030h. 00h to F0h and FCh to FFh are taken", Types),
        T("TYPE.ACYCLIC", "7.2.2.2, 7.5.2.37 Table 72", "Transmission type 00h", "Receive SYNCs, with and without an event before them",
            "The PDO follows a SYNC only if the event occurred before it, once for each event", Types),
        T("TYPE.CYCLIC", "7.2.2.2, 7.5.2.37 Table 72", "Transmission type 01h, or n up to F0h", "Receive SYNCs",
            "The PDO follows every SYNC, or every n-th. An event changes nothing", Types),
        T("TYPE.RTR.SYNC", "7.5.2.37 Table 72", "Transmission type FCh", "Receive SYNCs, change the data, send remote frames",
            "No PDO follows a SYNC. A remote frame is answered with the data as they were at the last SYNC", Types),
        T("TYPE.RTR.EVENT", "7.5.2.37 Table 72", "Transmission type FDh", "Change the data, send remote frames",
            "Nothing is transmitted on an event or a SYNC. A remote frame is answered at once with the data as they are then", Types),
        T("TYPE.EVENT", "7.2.2.2, 7.2.2.3, 7.5.2.37 Table 72", "Transmission type FEh or FFh", "Report events, receive SYNCs",
            "The PDO is transmitted on each event, at any time. A SYNC triggers nothing", Trigger),
        T("RTR.EVENT", "7.2.2.3, 7.2.2.5.2", "Transmission type FEh or FFh, remote frame allowed", "Send the remote frame", "The PDO is transmitted", Types),

        // Inhibit time, event timer and SYNC start value.
        T("INHIBIT", "7.5.2.37", "Transmission type FEh or FFh, inhibit time n x 100 us", "Report events closer together than the inhibit time",
            "Two transmissions are at least the inhibit time apart. With the value 0 every event is transmitted at once", Timing),
        T("INHIBIT.LOCKED", "7.5.2.37", "Bit 31 clear", "Write sub-index 03h", "Refused, here with abort 0609 0030h. With bit 31 set the value is taken", Timing),
        T("EVENT.TIMER", "7.5.2.37", "Transmission type FEh or FFh, event timer n x 1 ms", "Let the time pass without an event",
            "The PDO is transmitted when the time has elapsed since the last transmission. With the value 0 time alone transmits nothing", Timing),
        T("SYNC.START", "7.5.2.37", "1019h other than 0, a cyclic transmission type, SYNC start value 1 to 240", "Receive SYNCs with their counter",
            "The SYNC whose counter equals the start value counts as the first one. Before it nothing is transmitted, and a device that enters Operational behind it waits for the next cycle", SyncCounter,
            alternatives: "The text does not say whether the PDO of a type n follows the start SYNC itself or the n-th SYNC counted from it. Here it is the n-th"),
        T("SYNC.START.OFF", "7.5.2.37", "SYNC start value 0, or 1019h = 0", "Receive SYNCs", "The counter plays no part: the PDO follows every n-th SYNC as without a start value", SyncCounter),
        T("SYNC.START.LOCKED", "7.5.2.37", "Bit 31 clear", "Write sub-index 06h", "Refused, here with abort 0609 0030h. With bit 31 set the value is taken", SyncCounter),

        // The mapping parameter, clause 7.5.2.38.
        T("MAP.LAYOUT", "7.5.2.38 Figure 73, Figure 74, 7.2.2.5.1", "Objects of 8, 16 and 32 bit mapped", "Transmit the PDO",
            "The data of the mapped objects in the order of the sub-indices, each with its length, least significant byte first", Map),
        T("MAP.OBJECT", "7.5.2.38", "Bit 31 set and sub-index 00h = 0", "Map an object that does not exist, one that cannot be mapped or cannot be read, and one with a wrong length",
            "Abort 0602 0000h for the first, 0604 0041h for the others", MapCheck, alternatives: "0602 0000h or 0604 0041h for each of them"),
        T("MAP.ENABLE", "7.5.2.38", "Entries written", "Set sub-index 00h to a number whose entries are longer than a PDO, or are not all there",
            "Abort 0604 0042h for the length, 0602 0000h for an entry that is not there. The number of valid entries is taken", MapCheck,
            alternatives: "0602 0000h or 0604 0042h for each of them"),
        T("MAP.COUNT", "7.5.2.38 Table 73", "Bit 31 set", "Write 41h to FDh to sub-index 00h", "Refused, here with abort 0609 0030h", MapCheck),
        T("MAP.REMAP", "7.5.2.38", "A TPDO in use, in Pre-operational and in Operational", "Destroy it, disable the mapping, change the entries, enable the mapping, create it",
            "Each step is taken and the PDO then carries the new objects", Map),

        T("STATE", "7.3.2.2.5 Table 37", "TPDOs of every transmission type", "Report events, send remote frames and SYNCs, let the event timer run, in each state",
            "A PDO is transmitted in Operational only", States),
        T("STATE.CREATE", "7.3.2.2.3", "Parameters written outside Operational", "Enter Operational",
            "The PDO is in use with the parameters the object dictionary holds at that moment", States),
        T("WINDOW", "7.2.2.2, 7.5.2.7", "A synchronous window length in 1007h", "Receive a SYNC",
            "A synchronous PDO is transmitted within the window after the SYNC, not after it", Window,
            excluded: "Needs a PDO held in the send path past the window, which this adapter does not do. CanOpenPdoCoverageTests covers it"),

        TP("P-DEFAULT", "7.5.2.37, 7.5.2.38 / PopulatePdoObjects", "Power-on", "Read the parameters of a TPDO",
            "Not valid and no remote frame allowed (bits 31 and 30 set), transmission type FEh, inhibit time, event timer and SYNC start value 0, no object mapped", CobId),
        TP("P-CONST", "7.5.2.37, 7.5.2.38 / WritableCommunicationParameters", "A device that does not let the PDO parameters be written", "Write them",
            "Abort 0601 0002h, as for any constant object", CobId),
        TP("P-COBID.SYNC", "7.5.2.5, 7.5.2.37 / ValidatePdoCommunicationWrite", "Bit 31 set", "Clear bit 31 with the CAN-ID that 1005h holds",
            "Abort 0609 0030h: a frame on that CAN-ID is a SYNC", CobId),
        TP("P-START.RANGE", "7.5.2.37 / ValidatePdoCommunicationWrite", "Bit 31 set", "Write 241 to 255 to sub-index 06h", "Abort 0609 0030h. 240 is taken", SyncCounter),
        TP("P-MAP.LOCKED", "7.5.2.38 / ValidatePdoMappingWrite", "Sub-index 00h other than 0, or bit 31 clear", "Write an entry, or sub-index 00h",
            "Abort 0601 0000h: an entry is written only while the mapping is disabled, and the number only while the PDO does not exist", MapCheck),
        TP("P-MAP.LENGTH", "7.5.2.38 / ValidatePdoMappingWrite", "Sub-index 00h = 0", "Write an entry with a length of 0 or of more than 64 bit", "Abort 0607 0010h", MapCheck),
        TP("P-MAP.DUMMY", "7.5.2.36, 7.5.2.38 / BuildTpdoPayload", "An entry on a data type, index 0001h to 0007h", "Transmit the PDO",
            "The entry is taken, and its place in the PDO is filled with zeros", MapCheck),
        TP("P-MAP.EMPTY", "7.5.2.38 / EmitTpdo", "Bit 31 clear and sub-index 00h = 0", "Report the event", "A PDO with a data length of 0", Map),
        TP("P-EVENT", "7.2.2.3 / TriggerTpdoOnActor, OnOdEntryWrittenForCoS", "Transmission type FEh or FFh", "Report the event, write a mapped object as the application, write it by SDO, write an object that is not mapped",
            "The reported event and the application's write to a mapped object are events, the latter also when the value stays the same. The other two are not", Trigger),
        TP("P-INHIBIT.PENDING", "7.5.2.37 / RequestEventDrivenTransmission", "Inhibit time running", "Report several events and send a remote frame",
            "One PDO when the inhibit time has elapsed, with the data as they are then. The first PDO of a TPDO is not delayed", Timing),
        TP("P-WINDOW.RTR", "7.2.2.2, 7.5.2.7 / HandleTpdoRtr, SendPdoPayload", "Transmission type FCh and a synchronous window length in 1007h", "Send the remote frame inside the window and after it",
            "Answered inside the window only. The next SYNC opens it again", Window),
        TP("P-RTR.SYNC", "7.2.2.3 / HandleTpdoRtr", "A transmission type of 00h to F0h, or FCh before the first SYNC", "Send the remote frame", "Not answered", Types),
        TP("P-FRESH", "7.3.2.2.3 / OnEnterOperational", "A TPDO of any transmission type", "Enter Operational, for the first time or again",
            "The PDO starts afresh: SYNCs are counted from there, an event reported before is not kept for an acyclic PDO, a sample taken before answers no remote frame, and the event time starts. Entering transmits nothing by itself", States),
    ]);

    private static ReplayRule R(string id, string clause, string when, string act, string expect, string srs, string alternatives = "None", string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "PDO consumer", when, act, expect, alternatives, srs, excluded);

    private static ReplayRule RP(string id, string clause, string when, string act, string expect, string srs) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "PDO consumer", when, act, expect, "None", srs);

    private const string RxSync = "FR-CO-017", RxLength = "FR-CO-024", Deadline = "FR-CO-054";

    // What the same clauses ask of a device that receives a PDO: the communication parameter 1400h
    // (clause 7.5.2.35) and the mapping parameter 1600h (clause 7.5.2.36). A PDO requested by a
    // remote frame, clause 7.2.2.5.2, is the producer's side of it; the multiplex PDO is a scope of
    // its own.
    internal static readonly ReplayRegister PdoConsumer = new("cia301.pdo.consumer", 1,
    [
        // The communication parameter, clause 7.5.2.35.
        R("COMM.RECORD", "7.5.2.35", "A device with inhibit time and event timer", "Read sub-index 00h, and read and write sub-indices 04h and 06h",
            "Sub-index 00h is 05h. Sub-indices 04h and 06h are not there: abort 0609 0011h", CobId),
        R("COMM.CONNECTION", "7.5.2.35 Table 67, 7.3.3", "Power-on", "Read sub-index 01h of 1400h to 1403h",
            "The CAN-IDs 200h, 300h, 400h and 500h + node-ID in the base frame format", CobId),
        R("COBID.VALID", "7.5.2.35 Table 66", "An RPDO with its mapping", "Clear bit 31, then set it",
            "With the bit clear a PDO on the CAN-ID is passed to the application. With the bit set the RPDO does not exist and the frame is ignored", CobId),
        R("COBID.LOCKED", "7.5.2.35", "Bit 31 clear", "Write another CAN-ID, or another frame bit",
            "Refused, here with abort 0609 0030h, and the RPDO keeps its CAN-ID. Bit 30 is of no account and is taken", CobId,
            alternatives: "The abort code is given only for a device that supports no more than enabling and disabling"),
        R("COBID.FRAME", "7.5.2.35 Table 66", "Bit 31 set", "Write a 29-bit CAN-ID with bit 29 set and clear bit 31",
            "A frame in the extended frame format on that CAN-ID is the PDO. A base frame on its lower 11 bit is not", CobId,
            alternatives: "A device for the CAN base frame format only: abort 0609 0030h"),
        R("COBID.RESTRICTED", "7.3.5 Table 40", "Bit 31 set", "Write a CAN-ID of Table 40, and the CAN-IDs next to its ranges",
            "The restricted ones are refused, here with abort 0609 0030h. The others are taken", CobId),
        R("TYPE.RESERVED", "7.5.2.35 Table 68", "Bit 31 set", "Write F1h to FDh to sub-index 02h", "Abort 0609 0030h. 00h to F0h, FEh and FFh are taken", Types),
        R("TYPE.SYNC", "7.2.2.2, 7.5.2.35 Table 68", "Transmission type 00h to F0h", "Receive the PDO, then a SYNC",
            "The data reach the application with the SYNC that follows, not before, whatever the value of the type", RxSync),
        R("TYPE.EVENT", "7.2.2.2, 7.5.2.35 Table 68", "Transmission type FEh or FFh", "Receive the PDO", "The data reach the application at once. A SYNC plays no part", RxSync),
        R("INHIBIT.LOCKED", "7.5.2.35", "Bit 31 clear", "Write sub-index 03h", "Refused, here with abort 0609 0030h. With bit 31 set the value is taken", Timing),
        R("DEADLINE", "7.5.2.35", "Event timer n x 1 ms", "Receive the PDO, then let more than that time pass",
            "The application is told once that the RPDO stayed away. Monitoring starts with the first PDO received after the timer was set, and every PDO starts the time anew. With the value 0 nothing is monitored", Deadline),

        // The mapping parameter, clause 7.5.2.36.
        R("MAP.LAYOUT", "7.5.2.36 Figure 69, Figure 70", "Objects of 8, 16 and 32 bit mapped", "Receive the PDO",
            "Each mapped object takes its part of the data, in the order of the sub-indices and with its length, least significant byte first", Map),
        R("MAP.DUMMY", "7.5.2.36", "An entry on a data type, index 0001h to 0007h", "Receive the PDO",
            "The entry is taken. Its part of the data reaches no object, and the objects behind it take theirs", MapCheck),
        R("MAP.OBJECT", "7.5.2.36", "Bit 31 set and sub-index 00h = 0", "Map an object that does not exist, one that cannot be mapped or cannot be written, and one with a wrong length",
            "Abort 0602 0000h for the first, 0604 0041h for the others", MapCheck, alternatives: "0602 0000h or 0604 0041h for each of them"),
        R("MAP.ENABLE", "7.5.2.36", "Entries written", "Set sub-index 00h to a number whose entries are longer than a PDO, or are not all there",
            "Abort 0604 0042h for the length, 0602 0000h for an entry that is not there. The number of valid entries is taken", MapCheck,
            alternatives: "0602 0000h or 0604 0042h for each of them"),
        R("MAP.COUNT", "7.5.2.36 Table 69", "Bit 31 set", "Write 41h to FDh to sub-index 00h", "Refused, here with abort 0609 0030h", MapCheck),
        R("MAP.REMAP", "7.5.2.36", "An RPDO in use, in Pre-operational and in Operational", "Destroy it, disable the mapping, change the entries, enable the mapping, create it",
            "Each step is taken and the PDO then reaches the new objects", Map),
        R("LENGTH.LONG", "7.5.2.36", "An RPDO of n mapped bytes", "Receive a PDO with more data bytes", "The first n bytes are used", RxLength,
            alternatives: "An EMCY may be sent as well. Here none is"),
        R("LENGTH.SHORT", "7.5.2.36", "An RPDO of n mapped bytes and the EMCY in use", "Receive a PDO with fewer data bytes", "EMCY 8210h. Here the data are not used", RxLength),

        R("STATE", "7.3.2.2.5 Table 37", "RPDOs of both kinds", "Receive the PDO in each state", "The data reach the application in Operational only", States),
        R("STATE.CREATE", "7.3.2.2.3", "Parameters written outside Operational", "Enter Operational",
            "The RPDO is in use with the parameters the object dictionary holds at that moment", States),
        R("WINDOW", "7.5.2.7", "A synchronous RPDO and a synchronous window length in 1007h", "Receive the PDO inside the window after a SYNC, and after it",
            "The one received after the window is discarded. The next SYNC opens the window again. With the value 0 there is no window", Window,
            alternatives: "Discarding is allowed, not required"),

        RP("P-DEFAULT", "7.5.2.35, 7.5.2.36 / PopulatePdoObjects", "Power-on", "Read the parameters of an RPDO",
            "Not valid (bit 31 set), transmission type FEh, inhibit time and event timer 0, no object mapped", CobId),
        RP("P-CONST", "7.5.2.35, 7.5.2.36 / WritableCommunicationParameters", "A device that does not let the PDO parameters be written", "Write them",
            "Abort 0601 0002h, as for any constant object", CobId),
        RP("P-COBID.SYNC", "7.5.2.5, 7.5.2.35 / ValidatePdoCommunicationWrite", "Bit 31 set", "Clear bit 31 with the CAN-ID that 1005h holds",
            "Abort 0609 0030h: a frame on that CAN-ID is a SYNC", CobId),
        RP("P-MAP.LOCKED", "7.5.2.36 / ValidatePdoMappingWrite", "Sub-index 00h other than 0, or bit 31 clear", "Write an entry, or sub-index 00h",
            "Abort 0601 0000h: an entry is written only while the mapping is disabled, and the number only while the RPDO does not exist", MapCheck),
        RP("P-MAP.LENGTH", "7.5.2.36 / ValidateMappingEntry", "Sub-index 00h = 0", "Write an entry with a length of 0 or of more than 64 bit", "Abort 0607 0010h", MapCheck),
        RP("P-SYNC.LATEST", "7.2.2.2 / HandleRpdo, HandleSync", "A synchronous RPDO", "Receive the PDO several times before the SYNC, and none before the next",
            "The SYNC passes the data received last, once. A SYNC with nothing received before it passes nothing", RxSync),
        RP("P-SHORT.ONCE", "7.5.2.36 / HandleRpdo", "A PDO with too few data bytes received", "Receive more of them, then one of the right length",
            "EMCY 8210h is sent once, with register 11h. The first PDO that is long enough ends the error with EMCY 0000h", RxLength),
        RP("P-DEADLINE.EMCY", "7.5.2.35 / RestartRpdoDeadline", "Event timer set and the EMCY in use", "Let the RPDO stay away, then receive it",
            "With the indication goes EMCY 8250h, once, with register 11h. The next PDO ends the error with EMCY 0000h and starts the time anew. A PDO that is too short does not start it", Deadline),
        RP("P-DEADLINE.STATE", "7.5.2.35 / OnLeaveOperational", "Monitoring started", "Leave Operational, wait, and come back",
            "No indication outside Operational and none after coming back, until a PDO has been received again", Deadline),
        RP("P-ERROR.STATE", "7.2.7.1 / EndCommunicationError, EndRpdoCommunicationErrors", "EMCY 8210h or 8250h sent for an RPDO", "Leave Operational and come back",
            "The error stands, with its bit in 1001h, until a PDO that is long enough is received in Operational, or the RPDO is destroyed", Emcy),
        RP("P-RTR", "7.2.2.5.2 / HandleIncomingFrame", "An RPDO in use", "Receive a remote frame on its CAN-ID", "Ignored: nothing is passed and nothing is sent", Types),
        RP("P-FRESH", "7.3.2.2.3 / OnEnterOperational, OnLeaveOperational", "A synchronous RPDO received and not yet passed", "Leave Operational and come back, then receive a SYNC",
            "The data are not passed", RxSync),
    ]);

    private static ReplayRule G(string id, string clause, string when, string act, string expect, string srs = NmtMaster) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "NMT master", when, act, expect, "None", srs);

    private static ReplayRule GP(string id, string clause, string when, string act, string expect, string srs = Guarding, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "NMT master", when, act, expect, alternatives, srs);

    private const string NmtMaster = "FR-CO-007", Guarding = "FR-CO-009";

    // What CiA 301 v4.2.0 asks of an NMT master: the node control services and protocols of
    // clauses 7.2.8.2.1 and 7.2.8.3.1, and node guarding as the master sees it, clauses 7.2.8.2.2.1
    // and 7.2.8.3.2.1. The application requests a service and starts and stops the guarding of a
    // node. Booting slaves and the NMT inhibit time are CiA 302 and not part of this register.
    internal static readonly ReplayRegister NmtMasterRegister = new("cia301.nmt.master", 1,
    [
        G("CONTROL.START", "7.2.8.2.1.2, 7.2.8.3.1.1 Figure 39", "Any state", "Request start remote node for a node-ID", "A frame on CAN-ID 0 with command specifier 1 and the node-ID"),
        G("CONTROL.STOP", "7.2.8.2.1.3, 7.2.8.3.1.2 Figure 40", "Any state", "Request stop remote node for a node-ID", "A frame on CAN-ID 0 with command specifier 2 and the node-ID"),
        G("CONTROL.PREOP", "7.2.8.2.1.4, 7.2.8.3.1.3 Figure 41", "Any state", "Request enter pre-operational for a node-ID", "A frame on CAN-ID 0 with command specifier 128 and the node-ID"),
        G("CONTROL.RESET.NODE", "7.2.8.2.1.5, 7.2.8.3.1.4 Figure 42", "Any state", "Request reset node for a node-ID", "A frame on CAN-ID 0 with command specifier 129 and the node-ID"),
        G("CONTROL.RESET.COMM", "7.2.8.2.1.6, 7.2.8.3.1.5 Figure 43", "Any state", "Request reset communication for a node-ID", "A frame on CAN-ID 0 with command specifier 130 and the node-ID"),
        G("CONTROL.ALL", "7.2.8.2.1.1, 7.2.8.3.1", "Any state", "Request a service for all devices", "The frame carries node-ID 0"),
        G("CONTROL.RANGE", "7.2.8.3.1 Figures 39 to 43", "Any state", "Request a service for a node-ID above 127",
            "Refused, and nothing is sent: the node-ID of a command is 0, or 1 to 127"),
        G("CONTROL.UNCONFIRMED", "7.2.8.2.1", "No other device on the bus", "Request several services in a row",
            "Each frame leaves, in the order requested. No response is waited for"),
        G("GUARD.POLL", "7.2.8.3.2.1 Figure 44", "A node is guarded with a guard time", "Let time pass",
            "A remote frame on 700h + its node-ID every guard time", Guarding),
        G("GUARD.RESPONSE", "7.2.8.3.2.1 Figure 44", "A node is guarded", "Receive its response with each NMT state",
            "The response is indicated with the state of bits 0 to 6, 4 Stopped, 5 Operational, 127 Pre-operational, and the toggle bit of bit 7", Guarding),
        G("GUARD.TOGGLE", "7.2.8.3.2.1", "A response was received", "Receive a response with the same toggle bit, then one with the other",
            "The one with the same toggle bit is handled as if it was not received: not indicated, and the node life time runs on", Guarding),
        G("GUARD.EVENT", "7.2.8.3.2.1, 7.2.8.2.2.1", "A node is guarded with a guard time and a life time factor", "Give no response, or stop responding",
            "A node guarding event when guard time x life time factor has passed since the guarding began or since the last response, not before", Guarding),
        G("GUARD.RESOLVED", "7.2.8.2.2.1", "A node guarding event has occurred", "Receive a response of that node again",
            "It is indicated, and the node life time runs from it", Guarding),
        G("GUARD.EACH", "7.2.8.3.2.1", "Two nodes guarded with different guard times and life time factors", "Let time pass, with one of them responding",
            "Each is polled at its own guard time and has its own node life time", Guarding),

        GP("P-CONTROL.CS", "7.2.8.3.1 / SendNmtCommandAsync", "Any state", "Request a command specifier other than 1, 2, 128, 129 and 130",
            "Refused, and nothing is sent", NmtMaster),
        GP("P-CONTROL.OWN", "7.2.8.2.1.1 / HandleNmtCommand", "A bus that hands the device its own frames back", "Request a service for all devices, or for the device's own node-ID",
            "The device obeys its own command like one received", NmtMaster,
            "The text leaves the master's own state to local services. On a bus that does not hand frames back the device's state stays"),
        GP("P-GUARD.FIRST", "7.2.8.3.2.1 / StartNodeGuardingConsumerCore", "A node is not guarded", "Start guarding it",
            "The first remote frame leaves at once. The first response is taken with either value of the toggle bit"),
        GP("P-GUARD.LATE", "7.2.8.3.2.1 / ScheduleNodeGuardingPoll", "A node is guarded", "Handle a poll late, by less than a guard time or by several",
            "The polls keep their grid: the late one leaves at once and the next at its own time. Of several polls overdue one is sent"),
        GP("P-GUARD.REPEAT", "7.2.8.2.2.1 / OnNodeGuardingTimeout", "A node guarding event has occurred", "Let the node stay silent",
            "The event is repeated every node life time while the silence lasts, and the polls go on"),
        GP("P-GUARD.STATE", "7.2.8.3.2.1 / HandleNodeGuardingResponse", "A node is guarded and was commanded to a state", "Receive a response that reports another state",
            "Indicated with the state it reports. No node guarding event: the application compares the state with the one it expects",
            alternatives: "The clause names a state other than the expected one as the second reason for the event. A device may keep the expected state itself (#769)"),
        GP("P-GUARD.BOOTUP", "7.2.8.3.3, 7.2.8.3.2.1 / HandleNodeGuardingResponse", "A guarded node has responded", "Receive its boot-up message",
            "Indicated as the boot-up of that node. It is no response: the node life time runs on, and the next response is taken with either toggle bit"),
        GP("P-GUARD.RESERVED", "7.2.8.3.2.1 / HandleNodeGuardingResponse", "A node is guarded", "Receive a response with a state that is none",
            "Not indicated. It is a response all the same: the node life time starts anew and its toggle bit counts"),
        GP("P-GUARD.STOP", "7.2.8.3.2.1 / StopNodeGuardingConsumer", "A node is guarded", "Stop guarding it",
            "No further remote frame and no event. A message on its CAN-ID is a heartbeat again"),
        GP("P-GUARD.RESTART", "7.2.8.3.2.1 / StartNodeGuardingConsumerCore", "A node is guarded", "Start guarding it again, with the same times or others",
            "A remote frame at once, a new grid and a new node life time from there, and the first response with either toggle bit"),
        GP("P-GUARD.ARGS", "7.2.8.3.2.1 / StartNodeGuardingConsumer", "Any state", "Start guarding with node-ID 0 or above 127, guard time 0 or life time factor 0",
            "Refused, and nothing is sent"),
    ]);

    private static ReplayRule X(string id, string role, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, role, when, act, expect, "None", Mpdo);

    private static ReplayRule XP(string id, string role, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, role, when, act, expect, alternatives, Mpdo);

    private const string Mpdo = "FR-CO-057", MpdoProducer = "MPDO producer", MpdoConsumer = "MPDO consumer";

    // What CiA 301 v4.2.0 asks of a device that sends or receives multiplex PDOs: clause 7.2.3,
    // the mapping counts FEh and FFh of clauses 7.5.2.36 and 7.5.2.38, the object scanner list
    // 1FA0h (7.5.2.39) and the object dispatching list 1FD0h (7.5.2.40).
    internal static readonly ReplayRegister MultiplexPdo = new("cia301.mpdo", 2,
    [
        X("TX.DAM", MpdoProducer, "7.2.3.4.1 Figure 19", "A TPDO with mapping count FFh, Operational", "Send data for an object of another device",
            "Eight bytes: bit 7 of byte 0 set with the node-ID of the consumer in bits 0 to 6, the index in bytes 1 and 2, least significant first, the sub-index in byte 3, the data from byte 4"),
        X("TX.DAM.ALL", MpdoProducer, "7.2.3.4.1 Figure 19", "A TPDO with mapping count FFh, Operational", "Send data for an object of all devices", "Byte 0 is 80h: node-ID 0"),
        X("TX.SAM", MpdoProducer, "7.2.3.2.2, 7.2.3.4.1 Figure 19", "A TPDO with mapping count FEh, Operational", "Send one of the device's objects",
            "Eight bytes: byte 0 is the device's own node-ID with bit 7 clear, then the index and sub-index of that object and its value"),
        X("TX.FILL", MpdoProducer, "7.2.3.4.1 Figure 19", "Operational", "Send an object or data of one, two or three bytes", "The data is filled up to four bytes with 00h"),
        X("TX.EVENT", MpdoProducer, "7.2.3.2.1, 7.2.3.2.2", "A TPDO that is an MPDO, Operational", "Receive a SYNC, and a remote frame on its CAN-ID",
            "Nothing is sent: an MPDO is not synchronously triggered and not remotely requested"),
        X("TX.CREATE", MpdoProducer, "7.2.3.2.1, 7.2.3.2.2, 7.5.2.38", "A TPDO set invalid", "Write mapping count FEh or FFh, a synchronous transmission type or an event timer, and set it valid",
            "The MPDO exists with an event-driven type and no event timer. A synchronous type or an event timer for it is refused with 0604 0043h"),
        X("TX.SAM.ONE", MpdoProducer, "7.2.3.2.2", "A TPDO with mapping count FEh exists", "Set a second TPDO with mapping count FEh valid",
            "Abort 0604 0043h: a device has one MPDO producer of this kind. A second one with FFh is taken"),
        X("TX.SCANNER", MpdoProducer, "7.5.2.39 Figure 75", "A scanner list with an entry of block size 2 and one of block size 0", "Report the event of the SAM-MPDO",
            "One MPDO for each object the list names, in the order of the list: the sub-index of the entry and the ones that follow it within the block, a block size of 0 standing for one. An entry of 0 names nothing"),
        X("TX.STATE", MpdoProducer, "7.3.2.2.5 Table 37", "Pre-operational or Stopped", "Send an MPDO", "Nothing is sent"),

        XP("P-TX.DROPPED", MpdoProducer, "7.3.2.2.5 / QueueMpdo", "Pre-operational or Stopped", "Send an MPDO, then enter Operational",
            "The request is taken without an error and is not kept: nothing is sent on entering Operational either"),
        XP("P-TX.SOURCE", MpdoProducer, "7.2.3.1 / ReadMpdoSource", "A TPDO with mapping count FEh, Operational", "Send an object that cannot be read, cannot be mapped or does not exist",
            "Refused, and nothing is sent"),
        XP("P-TX.ARGS", MpdoProducer, "7.2.3.4.1 / SendDestinationMpdoAsync", "Operational", "Send data for a node-ID above 127, data of no byte or of more than four, or through a TPDO of the other address mode",
            "Refused, and nothing is sent"),
        XP("P-TX.CHANGE", MpdoProducer, "7.2.3.2.2 / TriggerSourceMpdo", "A scanner list, Operational", "Change the value of an object the list names, and of one it does not name",
            "An MPDO with the new value for the object the list names. Nothing for the other"),
        XP("P-TX.INHIBIT", MpdoProducer, "7.2.3.3.1 / EmitQueuedMpdo", "An MPDO with an inhibit time", "Send several MPDOs in a row, two of them for the same node-ID and object",
            "The first leaves at once and one more each inhibit time, in the order requested. Of the two for the same object the later data is sent, once, in the place of the first"),

        X("RX.DAM", MpdoConsumer, "7.2.3.2.1, 7.2.3.4.1", "An RPDO with mapping count FFh, Operational", "Receive a DAM-MPDO with the device's node-ID",
            "The data is written to the object the multiplexer names, and the PDO is indicated"),
        X("RX.DAM.ALL", MpdoConsumer, "7.2.3.4.1 Figure 19", "An RPDO with mapping count FFh, Operational", "Receive a DAM-MPDO with node-ID 0", "Written and indicated: node-ID 0 addresses all devices"),
        X("RX.DAM.OTHER", MpdoConsumer, "7.2.3.4.1 Figure 19", "An RPDO with mapping count FFh, Operational", "Receive a DAM-MPDO with another node-ID", "Nothing is written and nothing is indicated"),
        X("RX.DAM.MISSING", MpdoConsumer, "7.2.3.2.1, 7.2.7.1 Table 26", "An RPDO with mapping count FFh, Operational", "Receive a DAM-MPDO for an object that does not exist",
            "An emergency object with error code 8230h. Nothing is indicated"),
        X("RX.SAM", MpdoConsumer, "7.5.2.40 Figure 76", "An RPDO with mapping count FEh and a dispatching list, Operational", "Receive a SAM-MPDO whose node-ID, index and sub-index an entry names",
            "The data is written to the local object of that entry, the sub-index moved by as much as the sender's within the block, and the PDO is indicated"),
        X("RX.SAM.UNLISTED", MpdoConsumer, "7.5.2.40", "An RPDO with mapping count FEh and a dispatching list, Operational", "Receive a SAM-MPDO of another node-ID, another object, or a sub-index outside the block",
            "Nothing is written and nothing is indicated"),
        X("RX.SIZE", MpdoConsumer, "7.2.3.1, 7.2.3.4.1 Figure 19", "Operational", "Receive an MPDO for an object of one, two or four bytes", "As many bytes as the object has are taken from byte 4 on"),
        X("RX.STATE", MpdoConsumer, "7.3.2.2.5 Table 37", "Pre-operational or Stopped", "Receive an MPDO", "Nothing is written and nothing is indicated"),

        XP("P-RX.LENGTH", MpdoConsumer, "7.2.3.4.1 Figure 19 / HandleMpdo", "An RPDO that is an MPDO, Operational", "Receive fewer than eight bytes on its CAN-ID",
            "Nothing is written. An emergency object with error code 8210h, once while it stands, ended with 0000h by the next MPDO of eight bytes"),
        XP("P-RX.MODE", MpdoConsumer, "7.2.3.4.1 Figure 19 / HandleMpdo", "An RPDO that is an MPDO, Operational", "Receive an MPDO of the other address type, or a SAM-MPDO with node-ID 0",
            "Nothing is written, nothing is indicated and no emergency object is sent"),
        XP("P-RX.TARGET", MpdoConsumer, "7.2.3.2.1 / IsMpdoTarget", "An RPDO with mapping count FFh, Operational", "Receive a DAM-MPDO for an object that cannot be written or cannot be mapped, and for one that can only be written",
            "The first two are answered like an object that does not exist, with 8230h. The write-only object is written",
            "The text names the object that does not exist. A device may write an object it would not let be mapped"),
        XP("P-RX.ONCE", MpdoConsumer, "7.2.3.2.1, 7.2.7.1 / RaiseCommunicationError", "8230h was sent for an RPDO", "Receive further MPDOs for objects that do not exist, then one that can be written",
            "No further emergency object while the error stands. The MPDO that is written ends it with error code 0000h"),
    ]);

    private static ReplayRule EC(string id, string clause, string when, string act, string expect, string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "EMCY consumer", when, act, expect, "None", Emcy, excluded);

    private static ReplayRule ECP(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "EMCY consumer", when, act, expect, alternatives, Emcy);

    // What CiA 301 v4.2.0 asks of a device that receives the emergency objects of other devices:
    // the protocol of clause 7.2.7.3.1. What a consumer does with an emergency is outside the
    // specification (clause 7.2.7.1); here it is passed on to the application.
    internal static readonly ReplayRegister EmcyConsumer = new("cia301.emcy.consumer", 1,
    [
        EC("INDICATION", "7.2.7.2.1, 7.2.7.3.1 Figure 38", "Any error code, error register and manufacturer-specific field", "Receive an emergency object of another device on 80h + its node-ID",
            "It is indicated with the node-ID, the emergency error code of bytes 0 and 1, least significant byte first, the error register of byte 2 and the field of bytes 3 to 7"),
        EC("RESET", "7.2.7.1 Table 26", "An emergency of a device was indicated", "Receive its emergency object with the error code 0000h",
            "It is indicated like any other, with the error register it carries"),
        EC("EACH", "7.2.7.2.2", "Several devices", "Receive emergency objects of each of them, and several of one", "Every one is indicated, in the order received"),
        EC("RTR", "7.2.7.3.1", "Any state", "Receive a remote frame on the CAN-ID of another device's emergency object", "Nothing is indicated and nothing is sent"),
        EC("OBJECT", "7.5.2.31", "An emergency consumer object 1028h", "Write the CAN-ID of a consumer, bit 31 and bit 29",
            "The consumers the object names are the ones that exist",
            excluded: "The object is optional and the device does not have it, see P-ALL"),

        ECP("P-ALL", "7.5.2.31, 7.3.3 Table 39 / HandleIncomingFrame", "No object 1028h", "Read 1028h, and receive emergency objects on 81h and on FFh",
            "Abort 0602 0000h. The device consumes the emergency object of every node-ID of the pre-defined connection set, 1 to 127",
            "A device with 1028h consumes the CAN-IDs written there, which need not be those of the pre-defined connection set"),
        ECP("P-STATE", "7.3.2.2.5 Table 37 / HandleIncomingFrame", "Pre-operational, Operational or Stopped", "Receive an emergency object of another device",
            "It is indicated in every state, Stopped included",
            "Table 37 lists the emergency object as not available in Stopped. A device may take that for the consumer too"),
        ECP("P-SHORT", "7.2.7.3.1 Figure 38 / HandleEmcy", "Any state", "Receive fewer than eight bytes on the CAN-ID of another device's emergency object",
            "Not indicated: the missing bytes are not made up"),
        ECP("P-OWN", "7.5.2.17 / HandleIncomingFrame", "The device's own emergency object on 80h + its node-ID", "Receive a message on that CAN-ID",
            "Not indicated: the device takes it for its own"),
        ECP("P-EXTENDED", "7.3.3 / CanOpenNode", "Any state", "Receive a message in the extended frame format whose CAN-ID ends in that of an emergency object",
            "Not indicated: the pre-defined connection set uses the base frame format"),
    ]);

    private static ReplayRule H(string id, string clause, string when, string act, string expect, string alternatives = "None", string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "Heartbeat consumer", when, act, expect, alternatives, HbConsumer, excluded);

    private static ReplayRule HP(string id, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "Heartbeat consumer", when, act, expect, "None", HbConsumer);

    private static ReplayRule HB(string id, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Normative, "CiA 301", "4.2.0", clause, "Heartbeat consumer", when, act, expect, "None", ErrorBehaviour);

    private static ReplayRule HBP(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 301", "4.2.0", clause, "Heartbeat consumer", when, act, expect, alternatives, ErrorBehaviour);

    private const string HbConsumer = "FR-CO-023";
    private const string ErrorBehaviour = "FR-CO-011";

    // What CiA 301 v4.2.0 asks of a device that watches the heartbeat of other devices: the
    // protocol of clause 7.2.8.3.2.2, the heartbeat event of clause 7.2.8.2.2.3 and the consumer
    // heartbeat time 1016h of clause 7.5.2.19, and what the event does to the device's own state
    // by clause 7.5.2.32. The EMCY a device may send for a lost heartbeat is switched on by an
    // option of its own and is not part of this register.
    internal static readonly ReplayRegister HeartbeatConsumer = new("cia301.heartbeat.consumer", 1,
    [
        H("RECORD", "7.5.2.19", "Power-on", "Read sub-index 00h and 01h of 1016h, and write sub-index 00h",
            "Sub-index 00h is the highest sub-index there is, here 01h, and cannot be written. Sub-index 01h is 0: no producer is watched"),
        H("INDICATION", "7.2.8.3.2.2 Figure 45", "Any state", "Receive a message on 700h + node-ID of another device, with each NMT state",
            "The heartbeat is indicated with the node-ID and the state it carries: 4 Stopped, 5 Operational, 127 Pre-operational"),
        H("START", "7.5.2.19", "A consumer heartbeat time written for a producer", "Let time pass, then receive the producer's first heartbeat",
            "No heartbeat event before the first heartbeat, however long it takes. Monitoring starts with it"),
        H("EVENT", "7.2.8.3.2.2, 7.2.8.2.2.3", "A producer that has been heard", "Receive no further heartbeat within the consumer heartbeat time",
            "A heartbeat event for that node-ID when the time has elapsed, not before"),
        H("RESTART", "7.2.8.3.2.2", "A producer that has been heard", "Receive its heartbeats closer together than the consumer heartbeat time",
            "No heartbeat event. The time runs from the last heartbeat"),
        H("TIME", "7.5.2.19 Figure 62", "A consumer heartbeat time of n", "Let the producer fall silent", "The event comes n milliseconds after the last heartbeat"),
        H("RESOLVED", "7.2.8.2.2.3", "A heartbeat event has occurred", "Receive a heartbeat of that producer again",
            "It is indicated, and monitoring goes on from it"),
        H("UNUSED", "7.5.2.19", "An entry with heartbeat time 0, or node-ID 0 or above 127", "Receive heartbeats and let time pass",
            "The entry is taken and watches nobody"),
        H("DUPLICATE", "7.5.2.19", "An entry with a heartbeat time other than 0 for a node-ID", "Write another entry with a time other than 0 for the same node-ID",
            "Abort 0604 0043h. Writing the entry itself again is not that"),
        H("EACH", "7.2.8.3.2.2", "Entries for two producers with different times", "Let one fall silent, then the other", "Each is monitored by itself, with its own time"),
        H("STATE", "7.3.2.2.4", "A producer that has been heard", "Stop the device, or bring it to Pre-operational, and let the producer fall silent",
            "The heartbeat is monitored in every state, Stopped included"),

        HP("P-RESERVED", "7.5.2.19 Figure 62 / ValidateConsumerHeartbeatWrite", "An entry", "Write it with one of bits 24 to 31 set", "Abort 0609 0030h: these bits are reserved"),
        HP("P-REPEAT", "7.2.8.2.2.3 / HeartbeatConsumer.OnMissed", "A heartbeat event has occurred", "Let the producer stay silent",
            "The event is repeated every consumer heartbeat time while the silence lasts"),
        HP("P-BOOTUP", "7.2.8.3.3, 7.5.2.19 / NoteHeartbeatForMonitoring", "A consumer heartbeat time written for a producer", "Receive the producer's boot-up message",
            "It is indicated as a message of that node in Initialisation, and it starts monitoring or starts the time anew like a heartbeat"),
        HP("P-INVALID", "7.2.8.3.2.2 / HandleIncomingFrame", "A producer that is watched", "Receive a message on its CAN-ID with a state that is none, or with bit 7 set",
            "Not indicated. It still counts as a sign of life: the time starts anew"),
        HP("P-RETIME", "7.5.2.19 / HeartbeatConsumer.Replace", "An entry for a producer", "Write another time into it",
            "For a producer that has been heard the new time runs from the write. For one never heard nothing runs"),
        HP("P-REWRITE", "7.5.2.19 / HeartbeatConsumer.Replace", "A producer that has been heard", "Switch its entry off and write it again, or write the entry only after a heartbeat",
            "The entry waits for a heartbeat received after it was written"),
        HP("P-OWN", "7.2.8.3.2.2 / HandleIncomingFrame", "No entry for the device's own node-ID", "Receive a message on 700h + its own node-ID",
            "Not indicated: the device takes it for its own"),

        // What the heartbeat event does to the device's own NMT state: clause 7.5.2.32 with the
        // error behaviour object 1029h. The device has it with EnableErrorBehavior. Of the other
        // two sources the clause names, the life guarding event is replayed as BEHAVIOUR.LIFE of
        // cia301.nmt.slave and bus-off as BEHAVIOUR of cia301.emcy.producer.
        HB("BEHAVIOUR.RECORD", "7.5.2.32", "A device with the error behaviour object, after power-on", "Read sub-index 00h and 01h of 1029h, and write sub-index 00h",
            "Sub-index 00h is 01h and cannot be written. Sub-index 01h, the communication error, is 00h"),
        HB("BEHAVIOUR.DEFAULT", "7.5.2.32 Table 63", "Operational, 1029h sub-index 01h at 00h", "Let a watched producer fall silent",
            "With the heartbeat event the device enters Pre-operational by itself"),
        HB("BEHAVIOUR.NONE", "7.5.2.32 Table 63", "Operational, 1029h sub-index 01h at 01h", "Let a watched producer fall silent",
            "The device stays Operational"),
        HB("BEHAVIOUR.STOPPED", "7.5.2.32 Table 63", "Operational, 1029h sub-index 01h at 02h", "Let a watched producer fall silent",
            "With the heartbeat event the device enters Stopped by itself"),
        HB("BEHAVIOUR.ELSEWHERE", "7.5.2.32 Table 63", "Stopped or Pre-operational, 1029h sub-index 01h at 00h", "Let a watched producer fall silent",
            "The state stays: 00h changes it only from Operational"),

        HBP("P-BEHAVIOUR.CLASS", "7.5.2.32 Table 63 / ValidateErrorBehaviorWrite", "1029h sub-index 01h", "Write a value above 02h",
            "Abort 0609 0030h, and the value stays: 03h to 7Fh are reserved, and the device has no behaviour of its own for 80h to FFh"),
        HBP("P-BEHAVIOUR.OUTSIDE", "7.5.2.32 / ApplyCommunicationErrorBehavior", "Pre-operational, 1029h sub-index 01h at 02h", "Let a watched producer fall silent",
            "The state stays: the device reacts to the event only from Operational, with 02h too",
            "Table 63 names Operational only with 00h. A device may read 02h as Stopped from Pre-operational as well"),
        HBP("P-BEHAVIOUR.ADMIT", "7.5.2.32 / ResolveErrorBehaviorTarget", "A producer that is silent since its heartbeat event", "Command the device to Operational",
            "The device enters what 1029h names instead: Pre-operational with 00h, from Stopped too, Stopped with 02h, and Operational with 01h"),
        HBP("P-BEHAVIOUR.RECOVERY", "7.5.2.32 / NoteHeartbeatForMonitoring", "The device has left Operational for a heartbeat event", "Receive a heartbeat of that producer again",
            "The state stays. The next command to Operational is followed"),
        HBP("P-BEHAVIOUR.RECONFIGURED", "7.5.2.32, 7.5.2.19 / ReconcileHeartbeatEmcyWatches", "A producer that is silent since its heartbeat event", "Switch its entry in 1016h off, or write another time into it, and command the device to Operational",
            "The event no longer stands: the device enters Operational. With another time the producer is watched on, and its next event is answered as 1029h says"),
        HBP("P-BEHAVIOUR.REWRITE", "7.5.2.32 / ApplyErrorBehaviorConfiguration", "Operational with 01h, and a producer that is silent since its heartbeat event", "Write 00h or 02h to 1029h sub-index 01h",
            "The device enters the state the new value names at once. Writing 01h afterwards does not bring it back"),
        HBP("P-BEHAVIOUR.OPT-IN", "7.5.2.32 / CanOpenNodeOptions.EnableErrorBehavior", "A device without EnableErrorBehavior, Operational", "Read 1029h, and let a watched producer fall silent",
            "Abort 0602 0000h: the object does not exist. The device stays Operational",
            "The clause asks for Pre-operational by default, with or without the object. The device does that only with the option, which is off by default so that a 1.x application keeps its behaviour (docs/reviews/2026-11-15-error-behavior.md)"),
    ]);

    private const string Lss = "FR-CO-048";

    private static ReplayRule L(string id, string clause, string when, string act, string expect, string alternatives = "None", string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 305", "3.0.0", clause, "LSS slave", when, act, expect, alternatives, Lss, excluded);

    private static ReplayRule LP(string id, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Policy, "CiA 305", "3.0.0", clause, "LSS slave", when, act, expect, "None", Lss);

    // What CiA 305 v3.0.0 asks of an LSS slave, written from the specification. The LSS master
    // has its own role and is not in this scope.
    internal static readonly ReplayRegister LssSlave = new("cia305.lss.slave", 1,
    [
        // Messages, clauses 4.5, 4.6 and 7.3.
        L("MSG.FORMAT", "7.3", "Any service the slave answers", "Observe the response",
            "CAN-ID 7E4h with eight bytes, the command specifier first and every reserved byte zero"),
        L("MSG.INVALID", "4.5, 7.3", "Any state", "Receive a message on 7E5h with a reserved command specifier, an invalid mode or a length other than eight",
            "Nothing is sent and the state does not change"),
        L("MSG.UNSUPPORTED", "4.6", "The slave does not support configuring the node-ID or the bit timing", "Request that service in LSS configuration state",
            "Nothing is sent"),

        // Finite state automaton, clause 5.2 with Table 3 and Figure 8.
        L("FSA.INITIAL", "5.2", "Start-up with a valid or an invalid node-ID", "Inspect the slave", "LSS waiting"),
        L("FSA.GLOBAL", "5.2, 6.3.2, 7.4.1", "LSS waiting or LSS configuration", "Switch state global with mode 1, or with mode 0",
            "LSS configuration after mode 1 and LSS waiting after mode 0. The service is not confirmed"),
        L("FSA.SELECTIVE", "6.3.3, 7.4.2", "LSS waiting", "Switch state selective with the four parts of the slave's own LSS address",
            "The response with cs = 44h after the serial number, and LSS configuration"),
        L("FSA.SELECTIVE.OTHER", "6.3.3, 7.4.2", "LSS waiting", "Switch state selective with an address that differs in one part",
            "Nothing is sent and the slave stays in LSS waiting"),
        L("FSA.SELECTIVE.STATE", "5.2 Table 3", "LSS configuration", "Switch state selective with the slave's own address", "Nothing is sent"),
        L("FSA.NMT", "5.2 Figure 8, 8.3.1.1", "LSS configuration", "Reset communication or reset node by NMT",
            "The slave is still in LSS configuration afterwards"),

        // Node-ID, clauses 4.2, 6.4.2, 7.5.1 and 8.3.
        L("NID.CONFIGURE", "6.4.2, 7.5.1", "LSS configuration", "Configure a node-ID of 01h to 7Fh, or FFh",
            "The response with cs = 11h and error code 0"),
        L("NID.RANGE", "7.5.1", "LSS configuration", "Configure node-ID 00h or one of 80h to FEh",
            "The response with error code 1, and the pending node-ID keeps its value"),
        L("NID.PENDING", "4.2 Table 1, 8.3.2.1", "A slave with an active node-ID, a different node-ID configured", "Inquire the node-ID, then reset communication by NMT",
            "The slave keeps its active node-ID until the reset and boots with the configured one after it"),
        L("NID.PERSISTENT", "4.2 Table 1, 8.3.1.1", "A node-ID configured, stored or not stored", "Reset node by NMT",
            "The slave boots with the configured node-ID if it was stored and with the previous one if it was not"),
        L("NID.BOOT", "8.3.1.1, 8.3.1.2", "A slave without an active node-ID in LSS configuration", "Configure a node-ID of 01h to 7Fh",
            "The slave takes it as active node-ID without a reset, sends its boot-up message and stays in LSS configuration"),
        L("NID.INVALID", "4.2, 8.3.1.1", "A slave with an active node-ID, FFh configured", "Reset communication by NMT",
            "No boot-up message. The slave has no active node-ID and identifies as non-configured"),

        // Bit timing, clauses 4.3, 6.4.3 to 6.4.5 and 7.5.2 to 7.5.4.
        L("BIT.CONFIGURE", "6.4.3, 7.5.2", "LSS configuration", "Configure a bit timing of table 0 the slave supports",
            "The response with cs = 13h and error code 0"),
        L("BIT.UNSUPPORTED", "7.5.2", "LSS configuration", "Configure a reserved index of table 0, or a table the slave does not have",
            "The response with error code 1"),
        L("BIT.ACTIVATE", "6.4.4, 7.5.3", "LSS configuration, a bit timing configured", "Activate the bit timing with a switch delay",
            "No response. The slave stops sending after the delay, switches, and sends again after a second delay",
            excluded: "Needs a driver that switches its bit rate and two real delays. LssSlaveTests covers it with a clocked bench"),
        L("STORE", "6.4.5, 7.5.4", "LSS configuration", "Store the configuration",
            "The response with cs = 17h and error code 0, 1 if storing is not supported, 2 if the storage media cannot be accessed"),

        // Inquiry, clauses 6.5 and 7.6.
        L("INQ.ADDRESS", "6.5.2, 7.6.1", "LSS configuration", "Inquire vendor-ID, product code, revision number and serial number",
            "Each response repeats the command specifier and carries the value of 1018h, least significant byte first"),
        L("INQ.NODEID", "6.5.3, 7.6.2", "LSS configuration", "Inquire the node-ID",
            "The active node-ID, or the pending node-ID while the slave is in NMT initialisation"),

        // Services by state, clause 5.2 Table 3.
        L("STATE.WAITING", "5.2 Table 3", "LSS waiting", "Request configure node-ID, configure bit timing, store or an inquiry",
            "Nothing is sent and nothing is configured"),

        // Identification, clauses 6.6 and 7.7.1 to 7.7.4.
        L("ID.REMOTE", "6.6.2, 6.6.3, 7.7.1, 7.7.2", "LSS waiting or LSS configuration", "Identify remote slave with the slave's vendor-ID and product code and ranges that include its revision and serial number",
            "LSS identify slave with cs = 4Fh after the sixth message. The bounds of a range belong to it"),
        L("ID.REMOTE.OTHER", "6.6.2, 7.7.1", "LSS waiting", "Identify remote slave with another vendor-ID or product code, or a range that excludes the slave",
            "Nothing is sent"),
        L("ID.NONCONFIGURED", "6.6.4, 6.6.5, 7.7.3, 7.7.4", "A slave with or without an active node-ID", "Identify non-configured remote slave",
            "cs = 50h from the slave whose pending node-ID is FFh and which has no active node-ID. Nothing from any other"),

        // Fastscan, clauses 6.7 and 7.7.5 with Figure 25.
        L("FS.RESET", "6.7.3 Figure 25", "A slave without an active node-ID in LSS waiting, at any position", "Fastscan with BitCheck = 80h",
            "LSS identify slave, and the slave expects the vendor-ID next"),
        L("FS.MATCH", "6.7.2, 6.7.3 Figure 25", "Fastscan reset", "Fastscan for the expected part with bits BitCheck to 31 equal to the slave's, or not equal",
            "LSS identify slave if they are equal, nothing if they are not"),
        L("FS.POSITION", "6.7.3 Figure 25", "Fastscan reset", "Fastscan for a part other than the expected one, then follow LSSNext",
            "Nothing for the other part. After a match the slave expects the part LSSNext names"),
        L("FS.DONE", "6.7.3 Figure 25, 5.2 Figure 8", "The first three parts matched", "Fastscan the serial number with BitCheck = 0 and LSSNext = 0",
            "LSS identify slave and LSS configuration. With BitCheck above 0 the slave stays in LSS waiting"),
        L("FS.PARTICIPANT", "6.7.3, 5.2 Table 3", "A slave with an active node-ID, or a slave in LSS configuration", "Fastscan with BitCheck = 80h",
            "Nothing is sent"),

        // CanKit.Pro's choices where the specification leaves one.
        LP("P-ID.CONFIGURED", "6.6.2 / 7.7.1 Table 16", "A slave with an active node-ID", "Identify remote slave with a matching selection",
            "The slave answers. Clause 6.6.2 addresses all slaves, Table 16 words the inquiry for unconfigured ones"),
        LP("P-ID.SEQUENCE", "7.7.1 / IdentifyLssRemote", "LSS waiting", "Send the six identify remote slave messages out of order",
            "Nothing is sent. Only the sequence 46h to 4Bh is taken as one request"),
    ]);

    private const string LssMasterSrs = "FR-CO-047";

    private static ReplayRule LM(string id, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Normative, "CiA 305", "3.0.0", clause, "LSS master", when, act, expect, "None", LssMasterSrs);

    private static ReplayRule LMP(string id, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Policy, "CiA 305", "3.0.0", clause, "LSS master", when, act, expect, "None", LssMasterSrs);

    // What CiA 305 v3.0.0 with its corrigendum 1 asks of an LSS master, written from the
    // specification. The application calls a service; the rules say what the master sends for it
    // and what it tells the application for what comes back.
    internal static readonly ReplayRegister LssMaster = new("cia305.lss.master", 1,
    [
        // Messages, clauses 4.5 and 7.3.
        LM("MSG.FORMAT", "6.1, 7.3", "Any service", "Observe the requests",
            "CAN-ID 7E5h in base format with eight bytes, the command specifier first, every number least significant byte first and every reserved byte zero"),
        LM("MSG.INVALID", "4.5, 7.3", "A confirmed service waits for its response", "A message with fewer than eight bytes, in extended format or on another CAN-ID arrives",
            "The message is ignored and the service keeps waiting"),

        // Switch state, clauses 6.3 and 7.4.
        LM("SW.GLOBAL", "6.3.2, 7.4.1", "Any state", "Switch state global to LSS configuration, or to LSS waiting",
            "One request with cs = 04h and mode 01h, or 00h. The service is not confirmed and returns when the request is sent"),
        LM("SW.SELECTIVE", "6.3.3, 7.4.2", "An LSS address", "Switch state selective",
            "Four requests with cs = 40h to 43h: vendor-ID, product code, revision number, serial number. The response with cs = 44h confirms the service"),

        // Configuration, clauses 6.4 and 7.5.
        LM("CFG.NODE-ID", "6.4.2, 7.5.1", "A node-ID", "Configure node-ID",
            "One request with cs = 11h and the node-ID. The response with cs = 11h confirms it; its error code and specific error go to the application"),
        LM("CFG.BIT-TIMING", "6.4.3, 7.5.2", "A table selector and a table index", "Configure bit timing parameters",
            "One request with cs = 13h, the selector and the index. The response with cs = 13h confirms it; its error code and specific error go to the application"),
        LM("CFG.ACTIVATE", "6.4.4, 7.5.3", "A switch delay in milliseconds", "Activate bit timing parameters",
            "One request with cs = 15h and the delay, least significant byte first. The service is not confirmed"),
        LM("CFG.STORE", "6.4.5, 7.5.4", "Any state", "Store configuration",
            "One request with cs = 17h. The response with cs = 17h confirms it; its error code and specific error go to the application"),

        // Inquiry, clauses 6.5 and 7.6.
        LM("INQ.ADDRESS", "6.5.2, 7.6.1", "Any state", "Inquire the vendor-ID, the product code, the revision number or the serial number",
            "One request with cs = 5Ah, 5Bh, 5Ch or 5Dh. The response with the same cs carries the number, which goes to the application"),
        LM("INQ.NODE-ID", "6.5.3, 7.6.2", "Any state", "Inquire node-ID",
            "One request with cs = 5Eh. The response with cs = 5Eh carries the node-ID, which goes to the application"),

        // Identification, clauses 6.6 and 7.7.
        LM("ID.REMOTE", "6.6.2, 6.6.3, 7.7.1, 7.7.2", "A vendor-ID, a product code and a range of revision and serial numbers", "LSS identify remote slave",
            "Six requests with cs = 46h to 4Bh: vendor-ID, product code, revision low, revision high, serial low, serial high. A message with cs = 4Fh says that a slave matches"),
        LM("ID.NONCONFIGURED", "6.6.4, 6.6.5, 7.7.3, 7.7.4", "Any state", "LSS identify non-configured remote slave",
            "One request with cs = 4Ch. A message with cs = 50h says that a slave has no node-ID"),

        // Fastscan, clauses 6.7 and 7.7.5 with Figures 25 to 27.
        LM("FS.FORMAT", "6.7.2, 7.7.5", "A Fastscan", "Observe the requests",
            "cs = 51h, then IDNumber least significant byte first, BitCheck, LSSSub and LSSNext"),
        LM("FS.RESET", "6.7.2 Figure 22, 6.7.3", "A Fastscan", "Start it",
            "The first request has BitCheck 80h. Without a response there is no unconfigured slave and the scan ends"),
        LM("FS.BITS", "6.7.2, 6.7.3 Figure 26", "A slave answered the first request", "Determine one LSS number",
            "One request for each bit from 31 down to 0, with the bits decided so far in IDNumber. A response leaves the bit 0, none sets it to 1. Among several slaves the smaller number is found"),
        LM("FS.COMPLETE", "6.7.3, Figure 26", "The 32 bits of an LSS number are determined", "Observe the next request",
            "The complete number with BitCheck 0, always, whether the last bit is 1 or not: 33 requests for a number"),
        LM("FS.NEXT", "6.7.2 Figure 21, 6.7.3 Figure 25", "A Fastscan", "Observe LSSSub and LSSNext",
            "The 32 bit cycles name their own number as LSSNext. The complete number names the number that follows, and the slave goes on to it only then"),
        LM("FS.ORDER", "6.7.3 Figure 27", "A Fastscan", "Observe the order of the numbers",
            "Vendor-ID, product code, revision number, serial number: LSSSub 0, 1, 2, 3"),
        LM("FS.LAST", "6.7.3 with corrigendum 1", "The serial number is determined", "Observe the last request",
            "The complete serial number with BitCheck 0, LSSSub 3 and LSSNext 0. The scan has found the slave, which is in LSS configuration without switch state selective"),

        // What the text leaves to the implementation.
        LMP("P-TIMEOUT", "Annex A.2 / LssMasterOptions.ResponseTimeout", "A confirmed service", "No response arrives",
            "A timeout for the application after the response timeout, 1 s unless set, and not before. A timeout is no confirmation"),
        LMP("P-RESPONSE.OTHER", "7.2 / ReceiveRequiredAsync", "A confirmed service waits for its response", "A message with another command specifier arrives",
            "It is not the confirmation, and the service keeps waiting"),
        LMP("P-RESPONSE.EARLY", "Annex A.2 / SendAsync", "No service is in progress", "A response arrives, then its service is called",
            "What arrived before the request is not its confirmation"),
        LMP("P-RESPONSE.LATE", "Annex A.2 / SendAsync", "A confirmed service ended with a timeout", "Its response arrives afterwards, then a service is called",
            "The late response confirms neither the service that follows nor the same service called again"),
        LMP("P-SELECTIVE.NONE", "6.3.3 / ILssMaster.SwitchStateSelectiveAsync", "Switch state selective", "No response arrives",
            "After the response timeout the application is told that no slave matched, not that the service timed out"),
        LMP("P-NODE-ID.AS-GIVEN", "7.5.1 / ILssMaster.ConfigureNodeIdAsync", "A node-ID the protocol reserves", "Configure node-ID",
            "The value is sent as given, for the slave to judge with its error code"),
        LMP("P-GLOBAL.MODE", "7.4.1 / SwitchStateGlobalAsync", "A mode other than waiting or configuration", "Switch state global",
            "The service is refused and nothing is sent"),
        LMP("P-INQ.WHOLE", "6.5.2 / ILssMaster.InquireAddressAsync", "Any state", "Inquire the whole LSS address",
            "The four inquiries in the order of the address, each after the response to the one before, as one service"),
        LMP("P-IDENTIFY.WINDOW", "Annex A.3.3.2 / LssMasterOptions.IdentificationTimeout", "An identify service", "Slaves answer, or none does",
            "The service lasts the whole identification window, 100 ms unless set, and tells at its end whether any slave answered. Several answers are one, and the answer of the other identify service is none"),
        LMP("P-ACTIVATE.PERIODS", "6.4.4 Figure 15 / ActivateBitTimingAsync", "A switch delay", "Activate bit timing parameters",
            "The service returns when both switch delay periods have passed, and at once for a delay of 0. Nothing is sent in between"),
        LMP("P-ACTIVATE.WAITING", "6.4.4, 8.5.2 / ActivateBitTimingAsync", "A switch delay and a master that does not change its own bit rate", "Activate bit timing parameters and ask for the return to LSS waiting",
            "Switch state global to waiting goes out right behind the activation, before the first period ends. With a delay of 0 and no bit rate the service is refused"),
        LMP("P-FS.WINDOW", "Annex A.3.3.3 / LssMasterOptions.FastscanTimeout, FastscanCycleTime", "A Fastscan", "A slave answers a request, or none does",
            "Every request has the whole response window, 50 ms unless set, also after a response. The next request follows the cycle time later, 1 ms unless set"),
        LMP("P-FS.NO-MATCH", "6.7.3, annex A.3.5 / LssFastscanResult.NoMatch", "A Fastscan", "No slave answers the complete number",
            "The scan ends there. The application is told that nothing matched, with the numbers found before"),
        LMP("P-FS.KNOWN", "6.7.1, annex A.3.4 / LssFastscanRequest", "Parts of the LSS address are known", "Fastscan with a known prefix, a known number, or a number left out",
            "A known prefix is checked in one request and only the remaining bits are determined. A known number is sent complete at once. A number left out is not requested, and the last number requested ends the scan with LSSNext 0"),
        LMP("P-FS.REFUSED", "6.7.1 / ValidateFastscan", "A Fastscan that leaves out the vendor-ID or more than two numbers", "Start it",
            "The service is refused and nothing is sent"),
    ]);

    private const string SrdoTx = "FR-CO-039", SrdoRx = "FR-CO-040", Gfc = "FR-CO-041", SrdoValid = "FR-CO-038";

    private static ReplayRule SP(string id, string clause, string when, string act, string expect, string alternatives = "None", string srs = SrdoTx) =>
        new(id, RuleKind.Normative, "EN 50325-5", "2010", clause, "SRDO producer", when, act, expect, alternatives, srs);

    private static ReplayRule SPP(string id, string clause, string when, string act, string expect, string alternatives = "None", string srs = SrdoTx) =>
        new(id, RuleKind.Policy, "EN 50325-5", "2010", clause, "SRDO producer", when, act, expect, alternatives, srs);

    // What EN 50325-5:2010 asks of the producer of an SRDO: clause 6.2 for the service, 7.1 for
    // the protocol, 8.2.2 for the NMT states. The communication objects it is configured with,
    // clause 6.4, are not this register's: here the tool writes them, and what it writes is
    // valid. The policy rows are what the text leaves open and CiA DSP 304 V1.0, which the
    // library was written from, or the library itself decides.
    internal static readonly ReplayRegister SrdoProducer = new("en50325-5.srdo.producer", 1,
    [
        SP("CYCLIC", "6.2.1, 6.4.1.3, 7.1.2 Figure 7", "Operational, an SRDO valid for transmit", "Let the refresh-time pass, again and again",
            "An SRDO leaves with every refresh-time, counted from the one before"),
        SP("PAIR", "7.1.1, 7.1.3 Figure 9", "Operational, SRDOs valid for transmit", "Let an SRDO become due, and two at the same instant",
            "An SRDO is two data frames: the first on the CAN-ID of sub-index 05h, and right after it the second on the CAN-ID of sub-index 06h, with no other frame of the device between them"),
        SP("PAIR.INVERTED", "7.1.1", "Operational, an SRDO valid for transmit", "Let it be transmitted with different data",
            "The second frame has the length of the first, and its data are those of the first with every bit inverted"),
        SP("PAIR.IDS", "6.4.1.3 Table 5, 7.1.1", "An SRDO with the lowest, the highest and the default CAN-IDs", "Let it be transmitted",
            "The first frame is on the odd CAN-ID and the second on the even one that follows it. The two differ in at least two bit positions"),
        SP("DATA", "6.2.2 Table 2, 6.4.1.3, 6.4.1.4, 7.1.3 Figure 9", "An SRDO with one, with two and with objects of eight bytes mapped", "Let it be transmitted",
            "The first frame carries the mapped SR application objects in the order of the mapping, with as many bytes as they have, 1 to 8, and with their values of that moment"),
        SP("EVENT", "6.2.1 Figure 6", "Operational, an SRDO valid for transmit, between two cyclic transmissions", "Let the application ask for the SRDO",
            "The SRDO leaves at once, in addition to the cyclic ones", "An SRDO producer need not offer a transmission on an event"),
        SP("NO-RTR", "6.2.1, 6.2.3, 7.1.3 NOTE 1", "Operational, an SRDO valid for transmit", "Receive a remote frame on either of its CAN-IDs",
            "Nothing is transmitted for it, and the cycle goes on as it was"),
        SP("NMT", "8.2.2", "An SRDO valid for transmit", "Keep the device in pre-operational; stop it; return it to pre-operational",
            "The SRDO is transmitted in operational only, and not once in any other NMT state"),
        SP("DIRECTION", "6.4.1.3 Table 5", "Operational", "Let time pass with an SRDO that is deleted, and with one valid for receive",
            "Only an SRDO valid for transmit is transmitted"),
        SPP("P-FIRST", "CiA DSP 304 V1.0 9.5 / SrdoEngine.Arm", "An SRDO valid for transmit", "Enter operational",
            "The first cyclic transmission follows 0.5 ms times the node-ID later, 21 ms for node-ID 2Ah, and again after every return to operational",
            "Transmit at once. The text of 2010 has no such delay; it keeps the SRDOs of devices started together apart"),
        SPP("P-EVENT.CYCLE", "6.2.1 / SrdoEngine.Transmit", "Operational, an SRDO valid for transmit", "Let the application ask for the SRDO",
            "The refresh-time counts anew from that transmission, so that it is the longest time between two SRDOs",
            "Keep the instants of the cycle"),
        SPP("P-EVENT.WRITE", "6.2.1 / CanOpenNodeOptions.EnableChangeOfStateSrdo", "Operational, an SRDO valid for transmit",
            "Let the application write a mapped object, with another value and with the value it has, and an object that is not mapped",
            "Every write of the application to a mapped object transmits the SRDO at once, as its request does, also one that leaves the value as it was. A write to another object leaves the cycle alone",
            "Transmit on a change of the value only. The write is the application's event, and the device does not judge it"),
        SPP("P-CONFIG", "6.4.1.6, 8.3.1 / CiA DSP 304 V1.0 8.3.1, SrdoEngine.Arm", "An SRDO for transmit whose configuration is not valid: not finished with A5h, or with another signature than the device calculates",
            "Enter operational", "The SRDO is not transmitted, and the application is told that the configuration is not valid. The NMT state is not changed by it",
            "None", SrdoValid),
        SPP("P-TOLD", "6.2.2, 8.2.2 / ICanOpenSafety.SrdoStateChanged", "An SRDO valid for transmit", "Enter operational, and leave it",
            "The application is told that the SRDO is valid when its transmission begins, and that it is not operational when it ends"),
    ]);

    private static ReplayRule SC(string id, string clause, string when, string act, string expect, string alternatives = "None", string srs = SrdoRx) =>
        new(id, RuleKind.Normative, "EN 50325-5", "2010", clause, "SRDO consumer", when, act, expect, alternatives, srs);

    private static ReplayRule SCP(string id, string clause, string when, string act, string expect, string alternatives = "None", string srs = SrdoRx) =>
        new(id, RuleKind.Policy, "EN 50325-5", "2010", clause, "SRDO consumer", when, act, expect, alternatives, srs);

    // What EN 50325-5:2010 asks of the consumer of an SRDO: clause 6.2 for the service, 7.1 for
    // the protocol and its two times, 8.2.2 for the NMT states. What the SR logical device does
    // with an event, the safe state, is not in the scope of the text and not in this register:
    // the events end at the application.
    internal static readonly ReplayRegister SrdoConsumer = new("en50325-5.srdo.consumer", 1,
    [
        SC("RECEIVE", "6.2.2, 6.4.1.3, 7.1.1, 7.1.3 Figure 9", "Operational, an SRDO valid for receive", "Receive its first frame and then its second, the bitwise inverse",
            "The SR application data go to the mapped objects, and the reception is signalled to the application"),
        SC("MAPPING", "6.4.1.3, 6.4.1.4", "An SRDO valid for receive with two objects, and with objects of eight bytes", "Receive it",
            "Each mapped object gets its bytes, in the order of the mapping"),
        SC("INVERSE", "6.4.1.3, 7.1.1", "Operational, an SRDO valid for receive", "Receive a second frame that is not the bitwise inverse of the first: one bit, every bit, another length",
            "The data are not moved to the mapped objects, and no reception is signalled"),
        SC("SCT", "7.1.2 Figure 7", "Operational, an SRDO valid for receive and received", "Let the SCT pass without the SRDO, to its last millisecond and to its end",
            "An SCT event is signalled to the application when the SCT has elapsed, and not before"),
        SC("SCT.RESTART", "7.1.2 Figure 7", "Operational, an SRDO received", "Receive it again within the SCT, then let time pass",
            "The SCT counts anew from every SRDO received"),
        SC("SRVT", "7.1.2 Figure 8", "Operational, an SRDO valid for receive, its first frame received", "Let the SRVT pass without the second frame, to its last millisecond and to its end",
            "An SRVT event is signalled to the application when the SRVT has elapsed, and not before. A second frame within the SRVT completes the SRDO"),
        SC("LENGTH.LONG", "7.1.3", "An SRDO of n mapped bytes", "Receive it with more data bytes, in both frames", "The first n bytes are moved to the mapped objects"),
        SC("LENGTH.SHORT", "7.1.3", "An SRDO of n mapped bytes and the EMCY in use", "Receive it with fewer data bytes, in both frames",
            "The data are not moved to the mapped objects, and an emergency with error code 8210h is sent"),
        SC("NO-RTR", "6.2.1, 6.2.3, 7.1.3 NOTE 1", "Operational, an SRDO valid for receive", "Let time pass, and receive a remote frame on either of its CAN-IDs",
            "The consumer requests the SRDO with no remote frame, and a remote frame is no frame of the SRDO"),
        SC("NMT", "8.2.2", "An SRDO valid for receive", "Receive it in pre-operational and in stopped, and let its times pass there",
            "The SRDO is received in operational only: in any other NMT state no data are moved, nothing is signalled and no time runs"),
        SC("DIRECTION", "6.4.1.3 Table 5", "Operational", "Receive the frames of an SRDO that is deleted, and of one valid for transmit",
            "Only an SRDO valid for receive is received"),
        SCP("P-START", "7.1.2 / SrdoEngine.ArmConsumer", "An SRDO valid for receive", "Enter operational and let the SCT pass without the SRDO",
            "The application is told that the SRDO is not received yet, and the SCT counts from the entry into operational: without an SRDO an SCT event follows",
            "Let the SCT begin with the first SRDO. A producer that never starts would then never be missed"),
        SCP("P-RECOVER", "7.1.2 / SrdoEngine.OnSecondFrame", "An SCT event, an SRVT event or a second frame that was not the inverse", "Receive the SRDO again, complete and in time",
            "The data are moved, the reception is signalled, and the application is told that the SRDO is valid again. When the SR logical device leaves its safe state is its own matter"),
        SCP("P-INVERSE", "7.1.1 / SrdoEngine.OnSecondFrame", "Operational, an SRDO valid for receive and received", "Receive a second frame that is not the inverse of the first",
            "The application is told that the SRDO is not valid, with that reason. The SCT runs on from the last SRDO received, and its event follows when it has elapsed"),
        SCP("P-ORDER", "CiA DSP 304 V1.0 9.5 / SrdoEngine.OnSecondFrame", "Operational, an SRDO valid for receive", "Receive a second frame with no first frame before it",
            "After an SRDO was received, or an event or a wrong inverse was found, the application is told that the SRDO is out of order. Before any of that the frame belongs to no SRDO this consumer saw begin, and it is left alone",
            "Report every lone second frame. A consumer that enters operational between the two frames of a running producer would then start with a fault"),
        SCP("P-REPLACE", "7.1.2 Figure 8 / SrdoEngine.OnFirstFrame", "Operational, a first frame received", "Receive another first frame, then the second frame of each",
            "The later first frame takes the place of the earlier one, and the SRVT counts from it. Only its inverse completes the SRDO"),
        SCP("P-SRVT.LATE", "7.1.2 / SrdoEngine.OnFirstFrame", "An SRVT event", "Receive the second frame after it",
            "The first frame is gone with the event: the second frame completes nothing, and the data are not moved"),
        SCP("P-SHORT", "7.1.3 / SrdoEngine.OnSecondFrame", "An SRDO of n mapped bytes, received and valid", "Receive it with fewer data bytes, several times, then complete again",
            "The emergency 8210h is sent for the first of them only. An SRDO received complete ends the error, which the emergency without an error tells, and the next short one is reported again. A short SRDO is not received: the SCT does not count anew from it, and the application is not told of it otherwise"),
        SCP("P-CONFIG", "6.4.1.6, 8.3.1 / CiA DSP 304 V1.0 8.3.1, SrdoEngine.Arm", "An SRDO for receive whose configuration is not valid: not finished with A5h, or with another signature than the device calculates",
            "Enter operational and receive the SRDO", "The application is told at once that the configuration is not valid. The SRDO is not received, and no time runs for it",
            "None", SrdoValid),
        SCP("P-TOLD", "8.2.2 / ICanOpenSafety.SrdoStateChanged", "Operational, an SRDO valid for receive", "Leave operational",
            "The application is told that the SRDO is not operational"),
    ]);

    private static ReplayRule GF(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Normative, "EN 50325-5", "2010", clause, "GFC producer and consumer", when, act, expect, alternatives, Gfc);

    private static ReplayRule GFP(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "EN 50325-5", "2010", clause, "GFC producer and consumer", when, act, expect, alternatives, Gfc);

    // The global fail-safe command of EN 50325-5:2010: clause 6.3 for the service, 6.4.2.1 for
    // its parameter 1300h, 7.2 for the protocol.
    internal static readonly ReplayRegister GlobalFailSafeCommand = new("en50325-5.gfc", 1,
    [
        GF("FRAME", "6.3.2, 7.2.1, 7.2.2 Figure 10", "Operational", "Let the application request the GFC", "One data frame with CAN-ID 001h and no data"),
        GF("EVENT", "6.3.1", "Operational, with and without a GFC requested before", "Let time pass", "The GFC is transmitted on a request only, and once for each"),
        GF("INDICATION", "7.2.1, 7.2.2 Figure 10", "Operational", "Receive a data frame with CAN-ID 001h and no data", "The reception is signalled to the application"),
        GF("PARAMETER", "6.4.2.1 Table 15", "Neither requested nor received", "Read 1300h", "00h"),
        GF("PARAMETER.REQUEST", "6.4.2.1", "Operational, 1300h at 00h", "Let the application request the GFC, then read 1300h", "01h"),
        GF("PARAMETER.INDICATION", "6.4.2.1", "1300h at 00h", "Receive the GFC, then read 1300h", "01h"),
        GF("PARAMETER.ACCESS", "6.4.2.1 Table 15, 8.2.2", "Pre-operational and operational", "Write 00h and 01h to 1300h, and a reserved value",
            "The parameter is written in operational as in pre-operational, unlike every other SR communication object. 02h to FFh are refused"),
        GFP("P-NMT.REQUEST", "8.2.2 / SrdoEngine.TrySendGfc", "Pre-operational, stopped", "Let the application request the GFC",
            "The request is refused, nothing is transmitted and 1300h is not set: outside of operational the SR logical devices are in the safe state already",
            "Transmit it in every state. The text names no state for the GFC"),
        GFP("P-NMT.INDICATION", "6.4.2.1, 7.2.1, 8.2.2 / ISrdoEngineHost.GfcReceptionEnabled", "Pre-operational, stopped", "Receive the GFC",
            "It is signalled and recorded in pre-operational as in operational. In stopped, where a device takes node control and error control only, it is not",
            "Signal it in operational only, as an SRDO"),
        GFP("P-FRAME.OTHER", "7.2.1, 7.2.2 Figure 10 / SrdoEngine.TryHandleFrame", "Operational", "Receive a frame on 001h with data, and a remote frame on 001h",
            "Neither is a GFC: nothing is signalled and 1300h is not set"),
        GFP("P-OWN", "6.4.2.1 / decision question 8", "Operational, on a bus that hands back what the device sends", "Let the application request the GFC",
            "The device's own GFC is signalled to its application as one received"),
        GFP("P-KEEP", "6.4.2.1 / SrdoEngine.MarkGfc", "1300h at 01h", "Let time pass, request and receive further GFCs, then write 00h",
            "The value stays 01h until it is written: the text names no event that puts it back. After 00h was written the next GFC sets it again",
            "Put it back by a time or with the NMT state"),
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
