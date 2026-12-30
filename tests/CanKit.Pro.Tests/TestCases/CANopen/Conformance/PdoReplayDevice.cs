using CanKit.Pro.CANopen;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// The device of the cia301.pdo.producer and cia301.pdo.consumer vectors: a NodeReplay with the
// application's objects below, with the values they start with.
//   2000h:00 UNSIGNED8  11h        rw, mappable
//   2001h:00 UNSIGNED16 2222h      rw, mappable
//   2002h:00 UNSIGNED8  33h        rw, not mappable
//   2003h:00 UNSIGNED8  44h        ro, mappable
//   2004h:00 UNSIGNED32 44332211h  rw, mappable
//   2005h:00 UNSIGNED32 88776655h  rw, mappable
//   2006h:00 UNSIGNED8  66h        wo, mappable
//   2007h:00 BOOLEAN    1          rw, mappable
//   2008h:00 BOOLEAN    0          rw, mappable
internal static class PdoReplayDevice
{
    // writable: whether the device lets its PDO parameters be written by SDO.
    internal static NodeReplay Create(bool writable)
    {
        var replay = new NodeReplay(new CanOpenNodeOptions { WritableCommunicationParameters = writable });
        var od = replay.Node.ObjectDictionary;
        od.AddU8(0x2000, 0, 0x11, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU16(0x2001, 0, 0x2222, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2002, 0, 0x33, OdAccess.ReadWrite, pdoMappable: false);
        od.AddU8(0x2003, 0, 0x44, OdAccess.ReadOnly, pdoMappable: true);
        od.AddU32(0x2004, 0, 0x44332211, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU32(0x2005, 0, 0x88776655, OdAccess.ReadWrite, pdoMappable: true);
        od.AddU8(0x2006, 0, 0x66, OdAccess.WriteOnly, pdoMappable: true);
        od.AddRaw(0x2007, 0, OdDataType.Boolean, [1], OdAccess.ReadWrite, pdoMappable: true);
        od.AddRaw(0x2008, 0, OdDataType.Boolean, [0], OdAccess.ReadWrite, pdoMappable: true);
        return replay;
    }
}
