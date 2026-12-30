using CanKit.Pro.CANopen;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// The device of the cia301.mpdo vectors: a NodeReplay that lets its PDO parameters be written by
// SDO, with the application's objects below and the values they start with.
//   2000h:00 UNSIGNED8  11h        rw, mappable
//   2001h:00 UNSIGNED16 2222h      rw, mappable
//   2002h:00 UNSIGNED8  33h        rw, not mappable
//   2003h:00 UNSIGNED8  44h        ro, mappable
//   2004h:00 UNSIGNED32 44332211h  rw, mappable
//   2006h:00 UNSIGNED8  66h        wo, mappable
//   2100h    ARRAY of four UNSIGNED8, A1h to A4h, rw, mappable
//   2200h    ARRAY of six UNSIGNED8, all 00h, rw, mappable
//   1FA0h    object scanner list with two entries, both 0 unless a vector sets them
//   1FD0h    object dispatching list with two entries, both 0 unless a vector sets them
internal static class MpdoReplayDevice
{
    // scanner and dispatcher: the entries of 1FA0h and 1FD0h, sub-index 01h first.
    internal static NodeReplay Create(uint[]? scanner = null, ulong[]? dispatcher = null)
    {
        var replay = new NodeReplay(new CanOpenNodeOptions { WritableCommunicationParameters = true });
        var od = replay.Node.ObjectDictionary;
        od.AddU8(0x2000, 0, 0x11, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU16(0x2001, 0, 0x2222, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2002, 0, 0x33, OdAccess.ReadWrite, pdoMappable: false);
        od.AddU8(0x2003, 0, 0x44, OdAccess.ReadOnly, pdoMappable: true);
        od.AddU32(0x2004, 0, 0x44332211, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2006, 0, 0x66, OdAccess.WriteOnly, pdoMappable: true);
        od.AddU8(0x2100, 0, 4, OdAccess.ReadOnly, pdoMappable: false);
        for (byte sub = 1; sub <= 4; sub++) od.AddU8(0x2100, sub, (byte)(0xA0 + sub), OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2200, 0, 6, OdAccess.ReadOnly, pdoMappable: false);
        for (byte sub = 1; sub <= 6; sub++) od.AddU8(0x2200, sub, 0, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x1FA0, 0, 2, OdAccess.ReadOnly, pdoMappable: false);
        od.AddU8(0x1FD0, 0, 2, OdAccess.ReadOnly, pdoMappable: false);
        for (byte sub = 1; sub <= 2; sub++)
        {
            uint scan = scanner is not null && scanner.Length >= sub ? scanner[sub - 1] : 0;
            ulong dispatch = dispatcher is not null && dispatcher.Length >= sub ? dispatcher[sub - 1] : 0;
            od.AddU32(0x1FA0, sub, scan, OdAccess.ReadWrite, pdoMappable: false);
            od.AddRaw(0x1FD0, sub, OdDataType.Unsigned64, System.BitConverter.GetBytes(dispatch), OdAccess.ReadWrite, pdoMappable: false);
        }
        return replay;
    }
}
