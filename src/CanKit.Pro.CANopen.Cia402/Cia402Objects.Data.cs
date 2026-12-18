using System;
using System.Collections.Generic;
using System.Linq;
using static CanKit.Pro.CANopen.Cia402.Cia402PdoAccess;
using static CanKit.Pro.CANopen.OdAccess;
using static CanKit.Pro.CANopen.OdDataType;

namespace CanKit.Pro.CANopen.Cia402;

public static partial class Cia402Objects
{
    // CiA 402-2 v5.0.0, clauses 7-31. The detailed entries take precedence over
    // informative Annex A. Mapping follows 402-3 Annex A and TPDO 8 (Table 71).
    // For arrays the last column is the highest defined sub-index. Record fields
    // with different types or access are resolved in Cia402ObjectDefinition.Entry.
    private static readonly Cia402ObjectDefinition[] Definitions =
    {
        new(0x6007, "Abort connection option code", Integer16, ReadWrite, None),
        new(0x603F, "Error code", Unsigned16, ReadOnly, Tpdo),
        new(0x6040, "Controlword", Unsigned16, ReadWrite, Rpdo),
        new(0x6041, "Statusword", Unsigned16, ReadOnly, Tpdo),
        new(0x6042, "vl target velocity", Integer16, ReadWrite, Rpdo),
        new(0x6043, "vl velocity demand", Integer16, ReadOnly, Tpdo),
        new(0x6044, "vl velocity actual value", Integer16, ReadOnly, Tpdo),
        new(0x6046, "vl velocity min max amount", Unsigned32, ReadWrite, Rpdo, 2),
        new(0x6048, "vl velocity acceleration", Unsigned8, ReadWrite, Rpdo, 2),
        new(0x6049, "vl velocity deceleration", Unsigned8, ReadWrite, Rpdo, 2),
        new(0x604A, "vl velocity quick stop", Unsigned8, ReadWrite, Rpdo, 2),
        new(0x604B, "vl set-point factor", Integer16, ReadWrite, Rpdo, 2),
        new(0x604C, "vl dimension factor", Integer32, ReadWrite, Rpdo, 2),
        new(0x605A, "Quick stop option code", Integer16, ReadWrite, None),
        new(0x605B, "Shutdown option code", Integer16, ReadWrite, None),
        new(0x605C, "Disable operation option code", Integer16, ReadWrite, None),
        new(0x605D, "Halt option code", Integer16, ReadWrite, None),
        new(0x605E, "Fault reaction option code", Integer16, ReadWrite, None),
        new(0x6060, "Modes of operation", Integer8, ReadWrite, Rpdo),
        new(0x6061, "Modes of operation display", Integer8, ReadOnly, Tpdo),
        new(0x6062, "Position demand value", Integer32, ReadOnly, Tpdo),
        new(0x6063, "Position actual internal value", Integer32, ReadOnly, Tpdo),
        new(0x6064, "Position actual value", Integer32, ReadOnly, Tpdo),
        new(0x6065, "Following error window", Unsigned32, ReadWrite, Rpdo),
        new(0x6066, "Following error time out", Unsigned16, ReadWrite, Rpdo),
        new(0x6067, "Position window", Unsigned32, ReadWrite, Rpdo),
        new(0x6068, "Position window time", Unsigned16, ReadWrite, Rpdo),
        new(0x6069, "Velocity sensor actual value", Integer32, ReadOnly, Tpdo),
        new(0x606A, "Sensor selection code", Integer16, ReadWrite, Rpdo),
        new(0x606B, "Velocity demand value", Integer32, ReadOnly, Tpdo),
        new(0x606C, "Velocity actual value", Integer32, ReadOnly, Tpdo),
        new(0x606D, "Velocity window", Unsigned16, ReadWrite, Rpdo),
        new(0x606E, "Velocity window time", Unsigned16, ReadWrite, Rpdo),
        new(0x606F, "Velocity threshold", Unsigned16, ReadWrite, Rpdo),
        new(0x6070, "Velocity threshold time", Unsigned16, ReadWrite, Rpdo),
        new(0x6071, "Target torque", Integer16, ReadWrite, Rpdo),
        new(0x6072, "Max torque", Unsigned16, ReadWrite, Rpdo),
        new(0x6073, "Max current", Unsigned16, ReadWrite, Rpdo),
        new(0x6074, "Torque demand", Integer16, ReadOnly, Tpdo),
        new(0x6075, "Motor rated current", Unsigned32, ReadWrite, None),
        new(0x6076, "Motor rated torque", Unsigned32, ReadWrite, None),
        new(0x6077, "Torque actual value", Integer16, ReadOnly, Tpdo),
        new(0x6078, "Current actual value", Integer16, ReadOnly, Tpdo),
        new(0x6079, "DC link circuit voltage", Unsigned32, ReadOnly, Tpdo),
        new(0x607A, "Target position", Integer32, ReadWrite, Rpdo),
        new(0x607B, "Position range limit", Integer32, ReadWrite, Rpdo, 2),
        new(0x607C, "Home offset", Integer32, ReadWrite, Rpdo),
        new(0x607D, "Software position limit", Integer32, ReadWrite, Rpdo, 2),
        new(0x607E, "Polarity", Unsigned8, ReadWrite, Rpdo),
        new(0x607F, "Max profile velocity", Unsigned32, ReadWrite, Rpdo),
        new(0x6080, "Max motor speed", Unsigned32, ReadWrite, Rpdo),
        new(0x6081, "Profile velocity", Unsigned32, ReadWrite, Rpdo),
        new(0x6082, "End velocity", Unsigned32, ReadWrite, Rpdo),
        new(0x6083, "Profile acceleration", Unsigned32, ReadWrite, Rpdo),
        new(0x6084, "Profile deceleration", Unsigned32, ReadWrite, Rpdo),
        new(0x6085, "Quick stop deceleration", Unsigned32, ReadWrite, Rpdo),
        new(0x6086, "Motion profile type", Integer16, ReadWrite, Rpdo),
        new(0x6087, "Torque slope", Unsigned32, ReadWrite, Rpdo),
        new(0x6088, "Torque profile type", Integer16, ReadWrite, Rpdo),
        new(0x608F, "Position encoder resolution", Unsigned32, ReadWrite, Rpdo, 2),
        new(0x6090, "Velocity encoder resolution", Unsigned32, ReadWrite, Rpdo, 2),
        new(0x6091, "Gear ratio", Unsigned32, ReadWrite, Rpdo, 2),
        new(0x6092, "Feed constant", Unsigned32, ReadWrite, Rpdo, 2),
        new(0x6096, "Velocity factor", Unsigned32, ReadWrite, None, 2),
        new(0x6097, "Acceleration factor", Unsigned32, ReadWrite, None, 2),
        new(0x6098, "Homing method", Integer8, ReadWrite, Rpdo),
        new(0x6099, "Homing speeds", Unsigned32, ReadWrite, Rpdo, 2),
        new(0x609A, "Homing acceleration", Unsigned32, ReadWrite, Rpdo),
        new(0x60A2, "Jerk factor", Unsigned32, ReadWrite, None, 2),
        new(0x60A3, "Profile jerk use", Unsigned8, ReadWrite, None),
        new(0x60A4, "Profile jerk", Unsigned32, ReadWrite, None, 6),
        new(0x60A8, "SI unit position", Unsigned32, ReadWrite, None),
        new(0x60A9, "SI unit velocity", Unsigned32, ReadWrite, None),
        new(0x60AA, "SI unit acceleration", Unsigned32, ReadWrite, None),
        new(0x60AB, "SI unit jerk", Unsigned32, ReadWrite, None),
        new(0x60B0, "Position offset", Integer32, ReadWrite, Rpdo),
        new(0x60B1, "Velocity offset", Integer32, ReadWrite, Rpdo),
        new(0x60B2, "Torque offset", Integer16, ReadWrite, Rpdo),
        new(0x60B3, "Additional home offset", Integer32, ReadWrite, None, 254),
        new(0x60B8, "Touch probe function", Unsigned16, ReadWrite, Rpdo),
        new(0x60B9, "Touch probe status", Unsigned16, ReadOnly, Tpdo),
        new(0x60BA, "Touch probe 1 positive edge", Integer32, ReadOnly, Tpdo),
        new(0x60BB, "Touch probe 1 negative edge", Integer32, ReadOnly, Tpdo),
        new(0x60BC, "Touch probe 2 positive edge", Integer32, ReadOnly, Tpdo),
        new(0x60BD, "Touch probe 2 negative edge", Integer32, ReadOnly, Tpdo),
        new(0x60C0, "Interpolation sub mode select", Integer16, ReadWrite, Rpdo),
        new(0x60C1, "Interpolation data record", Integer32, ReadWrite, Rpdo, 254),
        new(0x60C2, "Interpolation time period", Unsigned8, ReadWrite, Rpdo, 2),
        new(0x60C4, "Interpolation data configuration", Unsigned8, ReadOnly, Rpdo, 6),
        new(0x60C5, "Max acceleration", Unsigned32, ReadWrite, Rpdo),
        new(0x60C6, "Max deceleration", Unsigned32, ReadWrite, Rpdo),
        new(0x60C8, "Low velocity limit value", Integer32, ReadWrite, None),
        new(0x60C9, "High velocity limit value", Integer32, ReadWrite, None),
        new(0x60CA, "Torque limitation option code", Integer8, ReadWrite, None),
        new(0x60CB, "Acceleration actual value", Integer32, ReadOnly, None),
        new(0x60CC, "Torque limitation mode status", Unsigned8, ReadWrite, None),
        new(0x60D0, "Touch probe source", Integer16, ReadOnly, None, 254),
        new(0x60D1, "Touch probe time stamp 1 positive value", Unsigned32, ReadOnly, Tpdo),
        new(0x60D2, "Touch probe time stamp 1 negative value", Unsigned32, ReadOnly, Tpdo),
        new(0x60D3, "Touch probe time stamp 2 positive value", Unsigned32, ReadOnly, Tpdo),
        new(0x60D4, "Touch probe time stamp 2 negative value", Unsigned32, ReadOnly, Tpdo),
        new(0x60D5, "Touch probe 1 positive edge counter", Unsigned16, ReadOnly, Tpdo),
        new(0x60D6, "Touch probe 1 negative edge counter", Unsigned16, ReadOnly, Tpdo),
        new(0x60D7, "Touch probe 2 positive edge counter", Unsigned16, ReadOnly, Tpdo),
        new(0x60D8, "Touch probe 2 negative edge counter", Unsigned16, ReadOnly, Tpdo),
        new(0x60E0, "Positive torque limit value", Unsigned16, ReadWrite, Rpdo),
        new(0x60E1, "Negative torque limit value", Unsigned16, ReadWrite, Rpdo),
        new(0x60E3, "Supported homing methods", Integer8, ReadWrite, None, 254),
        new(0x60E4, "Additional position actual value", Integer32, ReadOnly, Tpdo, 254),
        new(0x60E5, "Additional velocity actual value", Integer32, ReadOnly, Tpdo, 254),
        new(0x60E6, "Additional position encoder resolution, encoder increments", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60E7, "Additional velocity encoder resolution, encoder increments", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60E8, "Additional gear ratio, motor shaft revolutions", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60E9, "Additional feed constant, feed", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60EA, "Commutation angle", Unsigned16, ReadWrite, Rpdo),
        new(0x60EB, "Additional position encoder resolution, motor revolutions", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60EC, "Additional velocity encoder resolution, motor revolutions", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60ED, "Additional gear ratio, driving shaft revolutions", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60EE, "Additional feed constant, driving shaft revolutions", Unsigned32, ReadWrite, Rpdo, 254),
        new(0x60EF, "Additional sensor selection", Integer32, ReadWrite, None, 2),
        new(0x60F0, "Encoder inversion", Unsigned8, ReadWrite, None),
        new(0x60F1, "Additional encoder inversion", Unsigned8, ReadWrite, None, 254),
        new(0x60F2, "Positioning option code", Unsigned16, ReadWrite, Rpdo),
        new(0x60F4, "Following error actual value", Integer32, ReadOnly, Tpdo),
        new(0x60F8, "Max slippage", Integer32, ReadWrite, Rpdo),
        new(0x60FA, "Control effort", Integer32, ReadOnly, Tpdo),
        new(0x60FC, "Position demand internal value", Integer32, ReadOnly, Tpdo),
        new(0x60FD, "Digital inputs", Unsigned32, ReadOnly, Tpdo),
        new(0x60FE, "Digital outputs", Unsigned32, ReadWrite, Rpdo, 2),
        new(0x60FF, "Target velocity", Integer32, ReadWrite, Rpdo),
        new(0x6112, "Position actual value 64-bit", Integer64, ReadOnly, Tpdo),
        new(0x6131, "Additional position actual value 64-bit", Integer64, ReadOnly, None, 254),
        new(0x6180, "CAM state register", Unsigned8, ReadOnly, None),
        new(0x6181, "CAM enable register", Unsigned8, ReadWrite, None),
        new(0x6182, "CAM polarity register", Unsigned8, ReadWrite, None),
        new(0x6191, "CAM 1 low limit", Integer32, ReadWrite, None, 254),
        new(0x6192, "CAM 2 low limit", Integer32, ReadWrite, None, 254),
        new(0x6193, "CAM 3 low limit", Integer32, ReadWrite, None, 254),
        new(0x6194, "CAM 4 low limit", Integer32, ReadWrite, None, 254),
        new(0x61A1, "CAM 1 high limit", Integer32, ReadWrite, None, 254),
        new(0x61A2, "CAM 2 high limit", Integer32, ReadWrite, None, 254),
        new(0x61A3, "CAM 3 high limit", Integer32, ReadWrite, None, 254),
        new(0x61A4, "CAM 4 high limit", Integer32, ReadWrite, None, 254),
        new(0x61B1, "CAM 1 hysteresis", Unsigned16, ReadWrite, None, 254),
        new(0x61B2, "CAM 2 hysteresis", Unsigned16, ReadWrite, None, 254),
        new(0x61B3, "CAM 3 hysteresis", Unsigned16, ReadWrite, None, 254),
        new(0x61B4, "CAM 4 hysteresis", Unsigned16, ReadWrite, None, 254),
        new(0x61C1, "CAM 1 position source selection", Integer16, ReadWrite, None),
        new(0x61C2, "CAM 2 position source selection", Integer16, ReadWrite, None),
        new(0x61C3, "CAM 3 position source selection", Integer16, ReadWrite, None),
        new(0x61C4, "CAM 4 position source selection", Integer16, ReadWrite, None),
        new(0x61D1, "CAM 1 duration", Unsigned16, ReadWrite, None, 254),
        new(0x61D2, "CAM 2 duration", Unsigned16, ReadWrite, None, 254),
        new(0x61D3, "CAM 3 duration", Unsigned16, ReadWrite, None, 254),
        new(0x61D4, "CAM 4 duration", Unsigned16, ReadWrite, None, 254),
        new(0x61E1, "CAM 1 switch point configuration", Unsigned16, ReadWrite, None, 254),
        new(0x61E2, "CAM 2 switch point configuration", Unsigned16, ReadWrite, None, 254),
        new(0x61E3, "CAM 3 switch point configuration", Unsigned16, ReadWrite, None, 254),
        new(0x61E4, "CAM 4 switch point configuration", Unsigned16, ReadWrite, None, 254),
        new(0x6402, "Motor type", Unsigned16, ReadWrite, None),
        new(0x6403, "Motor catalogue number", VisibleString, ReadWrite, None),
        new(0x6404, "Motor manufacturer", VisibleString, ReadWrite, None),
        new(0x6405, "http motor catalogue address", VisibleString, ReadWrite, None),
        new(0x6406, "Motor calibration date", Unsigned48, ReadWrite, None),
        new(0x6407, "Motor service period", Unsigned32, ReadWrite, None),
        new(0x6502, "Supported drive modes", Unsigned32, ReadOnly, Tpdo),
        new(0x6503, "Drive catalogue number", VisibleString, ReadWrite, None),
        new(0x6505, "http drive catalogue address", VisibleString, ReadWrite, None),
        new(0x67FE, "Version number", Unsigned32, ReadOnly, None),
        new(0x67FF, "Single device type", Unsigned32, ReadOnly, None),
    };

    private static readonly Dictionary<ushort, Cia402ObjectDefinition> ByIndex = Definitions.ToDictionary(d => d.Index);

    /// <summary>Objects in ascending index order, including optional and conditional objects.</summary>
    public static IReadOnlyList<Cia402ObjectDefinition> All { get; } = Array.AsReadOnly(Definitions);

    /// <summary>Abort connection option code (6007h).</summary>
    public static Cia402ObjectDefinition AbortConnectionOption => Get(0x6007);
    /// <summary>Error code (603Fh).</summary>
    public static Cia402ObjectDefinition ErrorCode => Get(0x603F);
    /// <summary>Controlword (6040h).</summary>
    public static Cia402ObjectDefinition ControlWord => Get(0x6040);
    /// <summary>Statusword (6041h).</summary>
    public static Cia402ObjectDefinition StatusWord => Get(0x6041);
    /// <summary>vl target velocity (6042h).</summary>
    public static Cia402ObjectDefinition VlTargetVelocity => Get(0x6042);
    /// <summary>vl velocity demand (6043h).</summary>
    public static Cia402ObjectDefinition VlVelocityDemand => Get(0x6043);
    /// <summary>vl velocity actual value (6044h).</summary>
    public static Cia402ObjectDefinition VlVelocityActual => Get(0x6044);
    /// <summary>vl velocity min max amount (6046h).</summary>
    public static Cia402ObjectDefinition VlVelocityLimits => Get(0x6046);
    /// <summary>vl velocity acceleration (6048h).</summary>
    public static Cia402ObjectDefinition VlAcceleration => Get(0x6048);
    /// <summary>Quick stop option code (605Ah).</summary>
    public static Cia402ObjectDefinition QuickStopOption => Get(0x605A);
    /// <summary>Modes of operation (6060h).</summary>
    public static Cia402ObjectDefinition Mode => Get(0x6060);
    /// <summary>Modes of operation display (6061h).</summary>
    public static Cia402ObjectDefinition ModeDisplay => Get(0x6061);
    /// <summary>Position actual value (6064h).</summary>
    public static Cia402ObjectDefinition PositionActual => Get(0x6064);
    /// <summary>Velocity actual value (606Ch).</summary>
    public static Cia402ObjectDefinition VelocityActual => Get(0x606C);
    /// <summary>Target torque (6071h).</summary>
    public static Cia402ObjectDefinition TargetTorque => Get(0x6071);
    /// <summary>Torque actual value (6077h).</summary>
    public static Cia402ObjectDefinition TorqueActual => Get(0x6077);
    /// <summary>Target position (607Ah).</summary>
    public static Cia402ObjectDefinition TargetPosition => Get(0x607A);
    /// <summary>Home offset (607Ch).</summary>
    public static Cia402ObjectDefinition HomeOffset => Get(0x607C);
    /// <summary>Profile velocity (6081h).</summary>
    public static Cia402ObjectDefinition ProfileVelocity => Get(0x6081);
    /// <summary>Profile acceleration (6083h).</summary>
    public static Cia402ObjectDefinition ProfileAcceleration => Get(0x6083);
    /// <summary>Profile deceleration (6084h).</summary>
    public static Cia402ObjectDefinition ProfileDeceleration => Get(0x6084);
    /// <summary>Quick stop deceleration (6085h).</summary>
    public static Cia402ObjectDefinition QuickStopDeceleration => Get(0x6085);
    /// <summary>Torque slope (6087h).</summary>
    public static Cia402ObjectDefinition TorqueSlope => Get(0x6087);
    /// <summary>Homing method (6098h).</summary>
    public static Cia402ObjectDefinition HomingMethod => Get(0x6098);
    /// <summary>Homing speeds (6099h).</summary>
    public static Cia402ObjectDefinition HomingSpeeds => Get(0x6099);
    /// <summary>Homing acceleration (609Ah).</summary>
    public static Cia402ObjectDefinition HomingAcceleration => Get(0x609A);
    /// <summary>Position offset (60B0h).</summary>
    public static Cia402ObjectDefinition PositionOffset => Get(0x60B0);
    /// <summary>Velocity offset (60B1h).</summary>
    public static Cia402ObjectDefinition VelocityOffset => Get(0x60B1);
    /// <summary>Torque offset (60B2h).</summary>
    public static Cia402ObjectDefinition TorqueOffset => Get(0x60B2);
    /// <summary>Interpolation time period (60C2h).</summary>
    public static Cia402ObjectDefinition InterpolationPeriod => Get(0x60C2);
    /// <summary>Digital inputs (60FDh).</summary>
    public static Cia402ObjectDefinition DigitalInputs => Get(0x60FD);
    /// <summary>Digital outputs (60FEh).</summary>
    public static Cia402ObjectDefinition DigitalOutputs => Get(0x60FE);
    /// <summary>Target velocity (60FFh).</summary>
    public static Cia402ObjectDefinition TargetVelocity => Get(0x60FF);
    /// <summary>Position actual value 64-bit (6112h).</summary>
    public static Cia402ObjectDefinition PositionActual64 => Get(0x6112);
    /// <summary>Supported drive modes (6502h).</summary>
    public static Cia402ObjectDefinition SupportedDriveModes => Get(0x6502);
    /// <summary>Version number (67FEh).</summary>
    public static Cia402ObjectDefinition Version => Get(0x67FE);
}
