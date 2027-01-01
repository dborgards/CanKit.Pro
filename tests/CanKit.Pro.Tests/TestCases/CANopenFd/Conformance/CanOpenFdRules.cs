using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// The registers of CANopen FD, CiA 1301 v1.1.0, written from the specification: clause numbers,
// own wording, no text of the standard. One register per role of a service.
[ReplayCatalog]
internal static class CanOpenFdRules
{
    private const string NmtSrs = "FR-COFD-001", ManagerSrs = "FR-COFD-002";

    private static ReplayRule S(string id, string clause, string when, string act, string expect, string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 1301", "1.1.0", clause, "NMT server", when, act, expect, "None", NmtSrs, excluded);

    private static ReplayRule SP(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 1301", "1.1.0", clause, "NMT server", when, act, expect, alternatives, NmtSrs);

    // What CiA 1301 asks of every device as NMT server: the NMT state machine of clause 5.4.3, the
    // NMT service and protocol of clause 8.2 as the server sees them, the boot-up message of clause
    // 8.3 as its producer, and the frame format of clause 7.2 for both. Heartbeat, the consumer of
    // boot-up messages, the reaction to a severe error and NMT startup (1F80h) are not part of it.
    internal static readonly ReplayRegister NmtServer = new("cia1301.nmt.server", 1,
    [
        S("FSA.POWER-ON", "5.4.3.1, 5.4.3.2.3, 5.4.3.3 Table 4", "The device is switched on", "Observe it",
            "It passes reset application and reset communication on its own, sends its boot-up message and is then in pre-operational"),
        S("FSA.BOOT-UP.TRANSMITTED", "5.4.3.2.3.3, 5.4.3.3 Table 4", "The boot-up message was requested and its transmission is not confirmed",
            "Observe the device, then let the transmission succeed",
            "It stays in initialization as long as no boot-up message was transmitted, and enters pre-operational when one was"),
        S("FSA.WAIT", "5.4.3.2.3.3, 5.4.3.3 Table 4", "A node-ID outside 01h to 7Fh or a network-ID outside 00h to 7Fh", "Reset communication",
            "The device waits in reset communication until both are in range",
            "A device is opened with both in range and is refused otherwise. One that waits for its node-ID comes with LSS FD (#788)"),
        S("BOOT-UP.FORMAT", "8.3.2 Figure 16 and Table 10", "Any node-ID", "Observe the boot-up message",
            "CAN-ID 700h + node-ID, one data byte with the value 00h"),
        S("FRAME.FORMAT", "7.2", "Any state", "Observe what the device sends",
            "CAN FD frames in base frame format, with or without bit rate switching, the data field as long as the payload. No classical frame and no remote frame"),
        S("FRAME.BRS", "7.2", "A communicating state", "Receive an NMT request with bit rate switching, and one without",
            "Both are carried out alike"),
        S("NMT.START", "8.2.2.2, 8.2.3 Table 8, 5.4.3.3 Table 3", "Pre-operational or stopped", "Receive command specifier 01h for the device's node-ID",
            "Operational"),
        S("NMT.STOP", "8.2.2.3, 8.2.3 Table 8, 5.4.3.3 Table 3", "Pre-operational or operational", "Receive command specifier 02h for the device's node-ID",
            "Stopped"),
        S("NMT.PREOP", "8.2.2.4, 8.2.3 Table 8, 5.4.3.3 Table 3", "Operational or stopped", "Receive command specifier 80h for the device's node-ID",
            "Pre-operational"),
        S("NMT.RESET.NODE", "8.2.2.5, 8.2.3 Table 8, 5.4.3.3 Tables 3 and 4", "Each communicating state", "Receive command specifier 81h for the device's node-ID",
            "Initialization from reset application on: the boot-up message, then pre-operational"),
        S("NMT.RESET.COMM", "8.2.2.6, 8.2.3 Table 8, 5.4.3.3 Tables 3 and 4", "Each communicating state", "Receive command specifier 82h for the device's node-ID",
            "Initialization from reset communication on: the boot-up message, then pre-operational"),
        S("NMT.ALL", "8.2.2.1, 8.2.3 Table 8", "A communicating state", "Receive each command with address 00h",
            "Carried out, as for the device's own node-ID"),
        S("NMT.OTHER", "8.2.3 Table 8", "A communicating state", "Receive each command with the node-ID of another device",
            "Not carried out: the state stays and nothing is sent"),
        S("NMT.SAME", "5.4.3.3", "Each of pre-operational, operational and stopped", "Receive the request for the state the device is in",
            "Ignored: no transition, and nothing is sent"),
        S("NMT.INITIALIZATION", "5.4.5 Table 5", "Reset communication, the boot-up message not yet transmitted", "Receive an NMT request",
            "Not carried out. The device enters pre-operational when its boot-up message was transmitted, whatever was requested"),
        S("NMT.STOPPED", "5.4.3.2.7, 5.4.5 Table 5", "Stopped", "Receive each NMT request",
            "Carried out: the NMT service stays available in stopped"),
        S("NMT.EMPTY", "8.2.3", "A communicating state", "Receive a frame on CAN-ID 000h without a data byte",
            "No transition"),
        S("NMT.EMPTY.EMCY", "8.2.3, Table 47", "A communicating state, the EMCY write service supported", "Receive a frame on CAN-ID 000h without a data byte",
            "The EMCY write service is requested with error code 8241h",
            "The device has no EMCY write service yet. It comes with the error slice of #788, and this rule with it"),

        SP("P-NMT.LONG", "8.2.3 / OnNmt", "A communicating state", "Receive an NMT request followed by further data bytes, up to 64 in all",
            "Carried out by its first two bytes. What follows them is padding",
            "The text lets a server that cannot process a longer protocol report it by EMCY instead"),
        SP("P-NMT.SHORT", "8.2.3 / OnNmt", "A communicating state", "Receive a frame on CAN-ID 000h with one data byte",
            "Ignored: a command specifier without an address is no request to this device",
            "The text defines the case of no data byte only"),
        SP("P-NMT.CS", "8.2.3 Table 8 / Indicate", "A communicating state", "Receive a reserved command specifier for the device's node-ID, and for all devices",
            "Ignored"),
        SP("P-NMT.ADDRESS", "8.2.3 Table 8 / OnNmt", "A communicating state", "Receive a command with a reserved address, 80h to FFh",
            "Ignored"),
        SP("P-NMT.ECHO", "8.2.3 / OnNmt", "A communicating state", "Receive an NMT request in a frame the bus marks as sent by this host, which the device did not send",
            "Carried out: another device on the same bus service sent it"),
        SP("P-FRAME.CLASSIC", "7.2 / IsCommunicationObject", "A communicating state", "Receive an NMT request in a classical frame, and a remote frame on CAN-ID 000h",
            "Ignored: neither is a communication object of CANopen FD"),
        SP("P-FRAME.EXTENDED", "7.2 / IsCommunicationObject", "A communicating state", "Receive an NMT request in a CAN FD frame of the extended format with CAN-ID 0",
            "Ignored: the NMT protocol has the CAN-ID 000h of the base format"),
        SP("P-BOOT-UP.ACCEPTED", "5.4.3.2.3.3 / BootUpEnded", "A bus that confirms a transmission when its driver has accepted the frame, and one that confirms by the echo of the frame",
            "Observe the device coming up", "On both, the confirmation is taken as the transmission of the boot-up message, and the device enters pre-operational",
            "Require an echo. A device would then not come up on an adapter that has none"),
        SP("P-NMT.EARLY", "5.4.3.2.3.3, 5.4.5 Table 5 / BootUpEnded", "The boot-up message is with the bus and its confirmation has not been handled yet",
            "Receive NMT requests, then let the boot-up message be confirmed",
            "Pre-operational, and then what was requested, in the order it arrived: a request the bus took no earlier than it was handed the boot-up message was sent to a device that had announced itself. Nothing of it when the boot-up message is not confirmed, and nothing the bus took earlier, whenever the device handles it",
            "Carry out no request that is handled before the confirmation. A manager that answers the boot-up message at once then finds its request lost"),
        SP("P-BOOT-UP.AGAIN", "5.4.3.2.3.3 / BootUpEnded", "The transmission of the boot-up message was not confirmed", "Let the retry interval pass, more than once",
            "The boot-up message is requested again each time the interval has passed, not before, until one was transmitted",
            "The text keeps the device in the sub-state and leaves open when it asks again"),
    ]);

    private static ReplayRule M(string id, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Normative, "CiA 1301", "1.1.0", clause, "NMT manager", when, act, expect, "None", ManagerSrs);

    private static ReplayRule MP(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 1301", "1.1.0", clause, "NMT manager", when, act, expect, alternatives, ManagerSrs);

    // What CiA 1301 asks of a device that requests the NMT service: clauses 8.2.2 and 8.2.3 as the
    // manager sees them, and the local service by which it controls its own state. The NMT
    // manager state machine of clause 5.4.4 is left to other documents by the text itself, and
    // NMT startup (1F80h) is not part of this register.
    internal static readonly ReplayRegister NmtManager = new("cia1301.nmt.manager", 1,
    [
        M("REQUEST.START", "8.2.2.2, 8.2.3 Figure 15 and Table 8", "A communicating state", "Request start remote node for a node-ID",
            "A frame on CAN-ID 000h with the two data bytes 01h and the node-ID"),
        M("REQUEST.STOP", "8.2.2.3, 8.2.3 Figure 15 and Table 8", "A communicating state", "Request stop remote node for a node-ID",
            "A frame on CAN-ID 000h with the two data bytes 02h and the node-ID"),
        M("REQUEST.PREOP", "8.2.2.4, 8.2.3 Figure 15 and Table 8", "A communicating state", "Request enter pre-operational for a node-ID",
            "A frame on CAN-ID 000h with the two data bytes 80h and the node-ID"),
        M("REQUEST.RESET.NODE", "8.2.2.5, 8.2.3 Figure 15 and Table 8", "A communicating state", "Request reset node for a node-ID",
            "A frame on CAN-ID 000h with the two data bytes 81h and the node-ID"),
        M("REQUEST.RESET.COMM", "8.2.2.6, 8.2.3 Figure 15 and Table 8", "A communicating state", "Request reset communication for a node-ID",
            "A frame on CAN-ID 000h with the two data bytes 82h and the node-ID"),
        M("REQUEST.ALL", "8.2.2.1, 8.2.3 Table 8", "A communicating state", "Request each service for all devices",
            "The frame carries the address 00h"),
        M("REQUEST.FORMAT", "7.2", "A communicating state", "Observe a request, with bit rate switching configured and without",
            "A CAN FD frame in base frame format, two data bytes long, with bit rate switching as configured"),
        M("REQUEST.UNCONFIRMED", "8.2.2.1", "No other device on the bus", "Request several services in a row",
            "Each frame leaves, in the order requested. No response is waited for"),
        M("REQUEST.STATES", "5.4.5 Table 5", "Each of pre-operational, operational and stopped", "Request a service",
            "The frame leaves"),
        M("REQUEST.INITIALIZATION", "5.4.5 Table 5", "Reset communication, the boot-up message not yet transmitted", "Request a service",
            "Nothing is sent, and the application is told so"),

        MP("P-REQUEST.CS", "8.2.3 Table 8 / SendNmtCommandAsync", "A communicating state", "Request a command specifier other than 01h, 02h, 80h, 81h and 82h",
            "Refused, and nothing is sent"),
        MP("P-REQUEST.ADDRESS", "8.2.3 Table 8 / SendNmtCommandAsync", "A communicating state", "Request a service for an address above 7Fh",
            "Refused, and nothing is sent"),
        MP("P-REQUEST.ONLY", "8.2.2.1 / RequestAfterAsync", "A communicating state, on a bus that hands nothing back to the device",
            "Request a service for all devices, for the device's own node-ID, and for another",
            "The frame leaves, and the device's own state stays: the request is the service on the bus and nothing else",
            "Carry a request for all devices or for the own node-ID out on the device as well. Whether its frame also comes back cannot be told from the bus service on every adapter, so a reset would run twice on some"),
        MP("P-REQUEST.BACK", "8.2.2.1 / OnNmt", "A bus that hands back what the device sends, marked as sent by this host or not",
            "Request a service for all devices, or for the device's own node-ID",
            "The device carries the request out when it handles the frame that came back, as it does for the request of any other device: once, and in the order in which the frames reach it",
            "Tell the returned frame by its content and leave it out. Two frames with the same content cannot be told apart"),
        MP("P-REQUEST.FAILED", "8.2.2.1 / RequestAfterAsync", "The bus does not confirm transmissions", "Request a service for all devices",
            "The application is told that the request was not transmitted. Should the frame reach the bus after all and come back, it is carried out like any other"),
        MP("P-LOCAL.SERVICE", "8.2.2.1 / ApplyNmtCommandAsync", "Each communicating state", "Ask for the local service with each command",
            "Carried out as a received request for the device's node-ID would be, a command for the state the device is in not at all. Nothing is sent but the boot-up message of a reset",
            "The text leaves the manager's own state to local services of the implementation"),
        MP("P-LOCAL.INITIALIZATION", "5.4.5 Table 5 / ApplyNmtCommandAsync", "Reset communication, the boot-up message not yet transmitted", "Ask for the local service",
            "Refused, as the NMT service is: nothing changes"),
        MP("P-LOCAL.CS", "8.2.3 Table 8 / ApplyNmtCommandAsync", "A communicating state", "Ask for the local service with a command specifier other than 01h, 02h, 80h, 81h and 82h",
            "Refused, and nothing changes"),
    ]);
}
