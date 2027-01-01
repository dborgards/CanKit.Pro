using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopenFd.Conformance;

// The registers of CANopen FD, CiA 1301 v1.1.0, written from the specification: clause numbers,
// own wording, no text of the standard. One register per role of a service.
[ReplayCatalog]
internal static class CanOpenFdRules
{
    private const string NmtSrs = "FR-COFD-001", ManagerSrs = "FR-COFD-002", ProducerSrs = "FR-COFD-003", ConsumerSrs = "FR-COFD-004";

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

    private static ReplayRule P(string id, string clause, string when, string act, string expect) =>
        new(id, RuleKind.Normative, "CiA 1301", "1.1.0", clause, "Heartbeat producer", when, act, expect, "None", ProducerSrs);

    private static ReplayRule PP(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 1301", "1.1.0", clause, "Heartbeat producer", when, act, expect, alternatives, ProducerSrs);

    // The heartbeat as its producer: the heartbeat write protocol of clause 8.4.3 with the
    // producer heartbeat time of clause 9.6.20. The time is an option of the device and a call of
    // the application until the object dictionary is there; the rules name the object all the same.
    internal static readonly ReplayRegister HeartbeatProducer = new("cia1301.heartbeat.producer", 1,
    [
        P("FORMAT", "8.4.3 Figure 17 and Table 12, 7.2", "A producer heartbeat time other than 0", "Observe a heartbeat in each of pre-operational, operational and stopped",
            "A CAN FD frame in base frame format on CAN-ID 700h + node-ID with one data byte: bit 7 zero, and the state 7Fh, 05h or 04h"),
        P("CYCLE", "8.4.3, 9.6.20", "A producer heartbeat time of n milliseconds", "Let that time pass, repeatedly",
            "One heartbeat per producer heartbeat time"),
        P("OFF", "9.6.20", "A producer heartbeat time of 0, at power-on or set later", "Let time pass",
            "No heartbeat"),
        P("START", "8.4.3", "Each of pre-operational, operational and stopped, the producer heartbeat time 0", "Set a producer heartbeat time other than 0",
            "The heartbeat starts from there, with nothing else asked of the device"),
        P("STATES", "5.4.5 Table 5", "A producer heartbeat time other than 0", "Bring the device to operational and to stopped, and let time pass in each",
            "The heartbeat goes on in every communicating state, stopped included"),
        P("INITIALIZATION", "5.4.5 Table 5", "Reset communication, the boot-up message not yet transmitted, a producer heartbeat time other than 0", "Let time pass",
            "No heartbeat: the device sends its boot-up message and nothing else on that CAN-ID"),
        P("RESET", "5.4.3.2.3.3", "A producer heartbeat time set after power-on", "Reset communication, or reset node",
            "The device has the power-on value of the time again, 0 or another"),

        PP("P-FIRST", "8.4.3 / HeartbeatCycle.Begin", "A communicating state", "Set a producer heartbeat time and observe when the first heartbeat leaves",
            "One producer heartbeat time after the time was set, not with it",
            "Send the first heartbeat at once. The text says the protocol starts immediately and not that a message leaves"),
        PP("P-BOOT-UP", "8.4.3 NOTE, 8.3.2 / BootUpEnded", "A device whose producer heartbeat time is other than 0 at power-on", "Power-on, or a reset",
            "The boot-up message stands alone and for the first heartbeat: the cycle counts from the device's entry into pre-operational, and the first heartbeat follows one producer heartbeat time later"),
        PP("P-LATE", "8.4.3 / HeartbeatCycle", "A producer heartbeat time other than 0", "Handle a place of the cycle late, by less than a producer heartbeat time or by several",
            "The cycle keeps its grid: the late heartbeat leaves at once and the next one at its own place. Of several places overdue one heartbeat is sent and the others are left out"),
        PP("P-CHANGE", "8.4.3 / AnnounceState", "A producer heartbeat time other than 0, or 0", "Change the NMT state by an NMT service, on the bus or local",
            "With the producer on a heartbeat with the new state leaves at once and the cycle does not move. With the producer off nothing is sent",
            "Leave the new state to the next heartbeat of the cycle"),
        PP("P-BUSY", "8.4.3 / OnHeartbeatDue", "A heartbeat is with a bus that has not answered yet", "Let places of the cycle fall due, or change the NMT state",
            "One heartbeat is with the bus at a time, across a reset of the device as well. A place of the cycle that falls due meanwhile is left out. A change of state meanwhile is announced when that heartbeat has ended, once, with the state the device has then, unless the device was reset or the producer switched off meanwhile",
            "Hand every heartbeat to the bus as it falls due. Behind a bus that takes its time they pile up and leave together"),
        PP("P-RETIME", "9.6.20 / HeartbeatCycle.Set", "A producer heartbeat time other than 0, its cycle running", "Set the same time again, and another",
            "The same time leaves the cycle where it is. Another starts it anew, the first heartbeat one new producer heartbeat time after the time was set"),
        PP("P-UNCONFIRMED", "8.4.3 / HeartbeatEnded", "The bus does not confirm transmissions", "Let the cycle run",
            "A heartbeat the bus did not confirm is not sent again. The next one follows at its own place"),
        PP("P-RANGE", "9.6.20 / StartHeartbeatProducer", "A communicating state", "Set a producer heartbeat time below 1 ms or above 65535 ms",
            "Refused, and the time the device has stays"),
        PP("P-OFF-DEVICE", "5.4.3.2.3.3 / Configure", "A device that is not switched on", "Set a producer heartbeat time",
            "Refused: power-on sets the time to its power-on value, which is an option of the device"),
        PP("P-WRITE.INITIALIZATION", "5.4.3.2.3.3 / Configure", "Reset communication, the boot-up message not yet transmitted", "Set a producer heartbeat time",
            "Taken: the reset of the parameters lies behind the device. The cycle starts with its entry into pre-operational"),
    ]);

    private static ReplayRule C(string id, string clause, string when, string act, string expect, string? excluded = null) =>
        new(id, RuleKind.Normative, "CiA 1301", "1.1.0", clause, "Heartbeat consumer", when, act, expect, "None", ConsumerSrs, excluded);

    private static ReplayRule CP(string id, string clause, string when, string act, string expect, string alternatives = "None") =>
        new(id, RuleKind.Policy, "CiA 1301", "1.1.0", clause, "Heartbeat consumer", when, act, expect, alternatives, ConsumerSrs);

    // The heartbeat as its consumer: the indication of clause 8.4.2, the heartbeat event of clause
    // 8.4.3 and the consumer heartbeat time of clause 9.6.19. The times are an option of the
    // device and calls of the application until the object dictionary is there.
    internal static readonly ReplayRegister HeartbeatConsumer = new("cia1301.heartbeat.consumer", 1,
    [
        C("INDICATION", "8.4.3 Figure 17 and Table 12", "A communicating state", "Receive a message on 700h + node-ID of another device, with each NMT state, watched or not",
            "The heartbeat is indicated with the node-ID and the state it carries: 04h stopped, 05h operational, 7Fh pre-operational"),
        C("START", "9.6.19", "A consumer heartbeat time for a producer", "Let time pass, then receive the producer's first heartbeat",
            "No heartbeat event before the first heartbeat, however long it takes. Monitoring starts with it"),
        C("EVENT", "8.4.1, 8.4.2 Table 11, 8.4.3", "A producer that has been heard", "Receive no further heartbeat within the consumer heartbeat time",
            "A heartbeat event for that node-ID, occurred, with the reason time out, when the time has elapsed and not before"),
        C("RESTART", "8.4.3 Figure 17", "A producer that has been heard", "Receive its heartbeats closer together than the consumer heartbeat time",
            "No heartbeat event. The time runs from the last heartbeat"),
        C("TIME", "9.6.19 Figure 56 and Table 162", "A consumer heartbeat time of n milliseconds", "Let the producer fall silent",
            "The event comes n milliseconds after the last heartbeat"),
        C("RESOLVED", "8.4.2 Table 11", "A heartbeat event with the reason time out has occurred", "Receive a heartbeat of that producer again",
            "The event is indicated as resolved, and monitoring goes on from that heartbeat"),
        C("UNEXPECTED", "8.4.1, 8.4.2 Table 11, 8.4.3", "A producer that has been heard", "Receive its heartbeat with another NMT state",
            "A heartbeat event for that node-ID, occurred, with the reason state change and the new state"),
        C("EACH", "8.4.3, 9.6.19", "Consumer heartbeat times for two producers, different ones", "Let one fall silent, then the other",
            "Each is monitored by itself, with its own time"),
        C("STATES", "5.4.5 Table 5", "A producer that has been heard", "Bring the device to operational or to stopped, and let the producer fall silent",
            "The heartbeat is indicated and monitored in every communicating state, stopped included"),
        C("INITIALIZATION", "5.4.5 Table 5", "Reset communication, the boot-up message not yet transmitted", "Receive a heartbeat of a producer that is watched at power-on",
            "Not indicated, and it does not start monitoring: the device has no error control in that state"),
        C("RESET", "5.4.3.2.3.3", "Consumer heartbeat times set after power-on, a producer heard", "Reset communication, or reset node",
            "The device watches the producers of its power-on values again and no others, each from its next heartbeat on"),
        C("FRAME", "7.2", "A producer that is watched", "Receive a classical frame, a remote frame or a frame in extended format on its CAN-ID",
            "No heartbeat: not indicated, and the time runs on"),
        C("BRS", "7.2", "A producer that is watched", "Receive its heartbeat with bit rate switching, and without",
            "Both are heartbeats alike"),
        C("EMPTY.EMCY", "8.4.3, Table 47", "The EMCY write service supported", "Receive a message on 700h + node-ID without a data byte",
            "An emergency message with the error code 8244h",
            "The device has no EMCY write service yet. It comes with the emergency slice (#788)"),
        C("EVENT.EMCY", "Table 47", "The EMCY write service supported, a producer that is watched", "Let the producer fall silent",
            "An emergency message with the error code 8F00h + node-ID of the producer",
            "The device has no EMCY write service yet. It comes with the emergency slice (#788)"),
        C("EVENT.BEHAVIOUR", "9.6.33", "Operational, a producer that is watched", "Let the producer fall silent",
            "The device leaves operational as the error behaviour object says, for pre-operational by default",
            "The device's own NMT state does not react to the event yet. That comes with the error behaviour slice (#788)"),
        C("ENTRY.DUPLICATE", "9.6.19", "A consumer heartbeat time for a producer in one entry of 1016h", "Write a time for the same producer into another entry",
            "USDO abort code 40h",
            "There is no object dictionary and no USDO server yet. The application's call names the producer and has one time for each (#788)"),
        C("ENTRY.OWN", "9.6.19", "Any state", "Write a consumer heartbeat time for the device's own node-ID by USDO",
            "USDO abort code 40h",
            "There is no object dictionary and no USDO server yet. The application's call refuses the own node-ID, see P-OWN.WATCH (#788)"),

        CP("P-EXPECTED", "8.4.3 / HeartbeatWatch.Heard", "A producer that has been heard", "Receive heartbeats with the state it indicated last, with another, and with that other one again",
            "Expected is the state the producer indicated last. Another state is indicated once, as occurred with the reason state change, and is the expected one from then on: no event is resolved for it",
            "Let the application name the state it expects of each producer, and indicate a return to it as resolved. The text asks for an event on an unexpected state and does not say which state is expected"),
        CP("P-BOOT-UP", "8.4.3 NOTE, 8.3.2 / OnErrorControl", "A consumer heartbeat time for a producer", "Receive the producer's boot-up message, before any heartbeat and after some",
            "It is indicated as a heartbeat with the state initialization. It starts monitoring and starts the time anew like a heartbeat, and after other states it is a state change: the producer was reset"),
        CP("P-ONCE", "8.4.2 Table 11 / HeartbeatWatch.Expect", "A heartbeat event with the reason time out has occurred", "Let the producer stay silent",
            "Nothing further is indicated until the producer is heard again",
            "Repeat the event every consumer heartbeat time, as the classical node of this library does. Here the event has a state, occurred or resolved, and stands until it is resolved"),
        CP("P-RESERVED", "8.4.3 Table 12 / IsIndicatedState", "A producer that has been heard", "Receive a message on its CAN-ID with a reserved state, or with bit 7 set",
            "Not a heartbeat: not indicated, and the time runs on",
            "Take it as a sign of life without a state, as the classical node of this library does. The event of this protocol carries the state of the producer, and such a message has none"),
        CP("P-LONG", "8.4.3 / OnErrorControl", "A producer that is watched", "Receive its heartbeat with more than one data byte",
            "Taken by its first byte",
            "Report by an emergency message instead, which 8.4.3 allows a consumer that cannot process the message"),
        CP("P-EMPTY", "8.4.3 / OnErrorControl", "A producer that has been heard", "Receive a message on its CAN-ID without a data byte",
            "Not a heartbeat: not indicated, and the time runs on"),
        CP("P-RETIME", "9.6.19 / HeartbeatWatch.Set", "A consumer heartbeat time for a producer", "Set another time for it",
            "For a producer that is being waited for the new time runs from there. For one never heard, and for one silent since its event, nothing runs until its next heartbeat"),
        CP("P-REWRITE", "9.6.19 / HeartbeatWatch.Set", "A producer that has been heard", "End its watch and set a time for it again, or set a time only after a heartbeat",
            "The watch waits for a heartbeat received after the time was set, and the state the producer indicated before is forgotten"),
        CP("P-OWN", "8.4.3 / OnErrorControl", "A bus that hands back what the device sends", "Let the device send its boot-up message and heartbeats",
            "A message on 700h + the device's own node-ID is not indicated: the device takes it for its own"),
        CP("P-OWN.WATCH", "9.6.19 / ValidateProducer", "A communicating state", "Set a consumer heartbeat time for the device's own node-ID, for node-ID 0 and for one above 7Fh",
            "Refused"),
        CP("P-RANGE", "9.6.19 Table 162 / AddHeartbeatConsumer", "A communicating state", "Set a consumer heartbeat time below 1 ms or above 65535 ms",
            "Refused, and the watch stays as it is"),
        CP("P-OFF-DEVICE", "5.4.3.2.3.3 / Configure", "A device that is not switched on", "Set a consumer heartbeat time",
            "Refused: power-on sets the times to their power-on values, which are an option of the device"),
        CP("P-ECHO", "8.4.3 / IsCommunicationObject", "A producer that is watched", "Receive its heartbeat marked as sent by this host",
            "A heartbeat like any other: another device on the same bus service sent it"),
    ]);
}
