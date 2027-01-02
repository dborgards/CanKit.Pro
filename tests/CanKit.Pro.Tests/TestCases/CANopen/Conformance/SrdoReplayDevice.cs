using System.Linq;
using CanKit.Pro.CANopen;
using Step = CanKit.Pro.Tests.Infrastructure.Replay.ReplayStep<CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Input, CanKit.Pro.Tests.TestCases.CANopen.Conformance.NodeReplay.Observation>;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// The device of the en50325-5 vectors: a NodeReplay with node-ID 2Ah, two SRDOs and the
// safety-related application's objects below, with the values they start with.
//   2000h:00 UNSIGNED8  11h        rw, mappable
//   2001h:00 UNSIGNED16 2222h      rw, mappable
//   2003h:00 UNSIGNED8  44h        ro, mappable
//   2004h:00 UNSIGNED32 44332211h  rw, mappable
//   2005h:00 UNSIGNED32 88776655h  rw, mappable
//   2006h:00 UNSIGNED8  66h        wo, mappable
//
// With node-ID 2Ah, SRDO 1 is by default one to receive, on 153h and 154h (Table 5). SDO
// requests arrive on 62Ah and are answered on 5AAh, and the emergency object leaves on 0AAh.
//
// The script is the SR configuration tool, the NMT master, the other SR devices and the
// safety-related application of this one. The tool's safety configuration signatures are
// written out in the vectors. They were calculated apart from the library, from clause
// 6.4.1.5: generator polynomial x^16 + x^12 + x^5 + 1, seed 0000h, the parameters in the order of
// Table 9, each low byte first.
internal static class SrdoReplayDevice
{
    internal const uint U8 = 0x20000008, U16 = 0x20010010, Ro8 = 0x20030008, A32 = 0x20040020, B32 = 0x20050020, Wo8 = 0x20060008;

    internal const byte Deleted = 0, Transmit = 1, Receive = 2;

    internal static NodeReplay Create() => Create(echo: true);

    // echo: whether the bus hands back to the device what it sends.
    internal static NodeReplay Create(bool echo)
    {
        var replay = new NodeReplay(new CanOpenNodeOptions { SrdoCount = 2 }, echo: echo);
        var od = replay.Node.ObjectDictionary;
        od.AddU8(0x2000, 0, 0x11, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU16(0x2001, 0, 0x2222, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2003, 0, 0x44, OdAccess.ReadOnly, pdoMappable: true);
        od.AddU32(0x2004, 0, 0x44332211, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU32(0x2005, 0, 0x88776655, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2006, 0, 0x66, OdAccess.WriteOnly, pdoMappable: true);
        return replay;
    }

    internal static NodeReplay.Observation On(uint id, string data) => new NodeReplay.Wire(id, data);

    internal static string Le(uint value) => $"{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}{value >> 24:X2}";

    internal static string Mux(int index, int sub) => $"{index & 0xFF:X2}{index >> 8:X2}{sub:X2}";

    // SRDO 1 exists by default, as one to receive, and its application is told from the start
    // that nothing is received outside of operational.
    internal static Step PowerOn => new(new NodeReplay.Inspect(), On(0x72A, "00"), Told(1, NodeReplay.SrdoEvent.NotOperational),
        new NodeReplay.State(NodeReplay.State.PreOperational));

    internal static Step Start(params NodeReplay.Observation[] seen) => new(new NodeReplay.Command("012A"), seen);

    internal static Step Stop(params NodeReplay.Observation[] seen) => new(new NodeReplay.Command("022A"), seen);

    internal static Step PreOp(params NodeReplay.Observation[] seen) => new(new NodeReplay.Command("802A"), seen);

    internal static Step Tick(int ms, params NodeReplay.Observation[] seen) => new(new NodeReplay.Advance(ms), seen);

    // A frame of another device.
    internal static Step Frame(int id, string data, params NodeReplay.Observation[] seen) => new(new NodeReplay.Receive(id, data), seen);

    // An expedited download of 1, 2 or 4 bytes. With an abort code the write is refused. What
    // the write makes the device tell its application follows the response.
    internal static Step Wr(int index, int sub, int size, uint value, uint? abort = null, params NodeReplay.Observation[] told) =>
        new(new NodeReplay.Receive(0x62A, $"{(size == 1 ? "2F" : size == 2 ? "2B" : "23")}{Mux(index, sub)}{Le(value)}"),
            [On(0x5AA, abort is { } code ? $"80{Mux(index, sub)}{Le(code)}" : $"60{Mux(index, sub)}00000000"), .. told]);

    // An upload and the value it returns.
    internal static Step Rd(int index, int sub, int size, uint value) =>
        new(new NodeReplay.Receive(0x62A, $"40{Mux(index, sub)}00000000"),
            On(0x5AA, $"{(size == 1 ? "4F" : size == 2 ? "4B" : "43")}{Mux(index, sub)}{Le(value)}"));

    internal static NodeReplay.Observation Told(int srdo, string what) => new NodeReplay.SrdoEvent(srdo, what);

    // The SR configuration tool's part for SRDO n (clause 8.1: by SDO download): the SRDO
    // deleted, its mapping, its communication parameters, the SRDO created with its direction,
    // and its safety configuration signature. Each object is mapped twice, as the plain and as
    // the bitwise inverted data (Table 8).
    internal static Step[] Configure(int srdo, byte direction, ushort cycle, byte srvt, uint id1, uint id2, ushort signature, params uint[] objects)
    {
        int communication = 0x1300 + srdo, mapping = 0x1380 + srdo;
        return
        [
            Wr(communication, 1, 1, Deleted),
            Wr(mapping, 0, 1, 0),
            .. objects.SelectMany((entry, i) => new[] { Wr(mapping, 2 * i + 1, 4, entry), Wr(mapping, 2 * i + 2, 4, entry) }),
            Wr(mapping, 0, 1, (uint)(2 * objects.Length)),
            Wr(communication, 2, 2, cycle),
            Wr(communication, 3, 1, srvt),
            Wr(communication, 5, 4, id1),
            Wr(communication, 6, 4, id2),
            // An SRDO that exists is not operational before the device is.
            Wr(communication, 1, 1, direction, null, Told(srdo, NodeReplay.SrdoEvent.NotOperational)),
            Wr(0x13FF, srdo, 2, signature),
        ];
    }

    // The tool signals that the configuration is finished (clause 6.4.1.6).
    internal static Step Finish => Wr(0x13FE, 0, 1, 0xA5);
}
