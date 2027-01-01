namespace CanKit.Pro.CANopenFd;

/// <summary>
/// Why a USDO transfer was aborted (CiA 1301 v1.1.0 §8.5.3.3.10, Table 31). One byte on the bus.
/// Values the table does not list are reserved.
/// </summary>
public enum UsdoAbortCode : byte
{
    /// <summary>10h. A reason none of the other codes names.</summary>
    Unknown = 0x10,

    /// <summary>11h. An error in the protocol that none of the other codes names.</summary>
    ProtocolError = 0x11,

    /// <summary>12h. No response within the time-out.</summary>
    TimeOut = 0x12,

    /// <summary>13h. The command specifier is wrong, not expected here, or not supported.</summary>
    UnknownCommandSpecifier = 0x13,

    /// <summary>14h. The counter byte of a segment is not the expected one.</summary>
    InvalidCounter = 0x14,

    /// <summary>15h. The size field does not agree with the data transferred.</summary>
    IncorrectDataSize = 0x15,

    /// <summary>16h. The transfer needs more memory than there is.</summary>
    OutOfMemory = 0x16,

    /// <summary>19h. A routing error none of the other codes names.</summary>
    RoutingError = 0x19,

    /// <summary>1Ah. The destination network is not known.</summary>
    DestinationNetworkUnknown = 0x1A,

    /// <summary>1Bh. The destination node-ID is not known.</summary>
    DestinationNodeUnknown = 0x1B,

    /// <summary>1Ch. The source network is not known.</summary>
    SourceNetworkUnknown = 0x1C,

    /// <summary>1Dh. The source node-ID is not known.</summary>
    SourceNodeUnknown = 0x1D,

    /// <summary>1Eh. The data field of the frame does not have the length the protocol needs.</summary>
    UnexpectedLength = 0x1E,

    /// <summary>1Fh. The response names another index and sub-index than the request.</summary>
    UnexpectedMultiplexer = 0x1F,

    /// <summary>20h. Another transfer is accessing the same sub-index.</summary>
    ParallelAccess = 0x20,

    /// <summary>21h. The session-ID is wrong or not known in this transfer.</summary>
    SessionUnknown = 0x21,

    /// <summary>31h. Read of a data element that can only be written.</summary>
    ReadOfWriteOnly = 0x31,

    /// <summary>32h. Write of a data element that can only be read.</summary>
    WriteOfReadOnly = 0x32,

    /// <summary>33h. No data object at this index.</summary>
    ObjectDoesNotExist = 0x33,

    /// <summary>34h. No data element at this sub-index.</summary>
    SubIndexDoesNotExist = 0x34,

    /// <summary>35h. The access failed because of a hardware error.</summary>
    HardwareError = 0x35,

    /// <summary>36h. The data type or the length given does not match the data element.</summary>
    DataTypeMismatch = 0x36,

    /// <summary>37h. The data type does not match: more bytes than the data element has.</summary>
    DataTypeTooLong = 0x37,

    /// <summary>38h. The data type does not match: fewer bytes than the data element has.</summary>
    DataTypeTooShort = 0x38,

    /// <summary>40h. The value written is outside the valid range.</summary>
    InvalidValue = 0x40,

    /// <summary>41h. The value written is above the valid range.</summary>
    ValueTooHigh = 0x41,

    /// <summary>42h. The value written is below the valid range.</summary>
    ValueTooLow = 0x42,

    /// <summary>43h. A high limit written below the low limit.</summary>
    MaximumBelowMinimum = 0x43,

    /// <summary>44h. A low limit written above the high limit.</summary>
    MinimumAboveMaximum = 0x44,

    /// <summary>45h. CAN-ID and frame format of this COB-ID cannot be changed.</summary>
    CanIdReadOnly = 0x45,

    /// <summary>50h. The data element cannot be mapped to the PDO.</summary>
    CannotBeMapped = 0x50,

    /// <summary>51h. The mapped data elements would be longer than the PDO.</summary>
    PdoLengthExceeded = 0x51,

    /// <summary>52h. The data element cannot be mapped to any PDO.</summary>
    NotMappable = 0x52,

    /// <summary>53h. A data element for RPDOs mapped to a TPDO.</summary>
    ReceiveOnlyMappedToTpdo = 0x53,

    /// <summary>54h. A data element for TPDOs mapped to an RPDO.</summary>
    TransmitOnlyMappedToRpdo = 0x54,

    /// <summary>55h. A PDO parameter written while the PDO is valid.</summary>
    PdoIsValid = 0x55,

    /// <summary>56h. A PDO mapping parameter written while the mapping is valid.</summary>
    PdoMappingIsValid = 0x56,

    /// <summary>60h. The data cannot be transferred to or from the application.</summary>
    NoTransferToApplication = 0x60,

    /// <summary>61h. As 60h, because the device is under local control.</summary>
    LocalControl = 0x61,

    /// <summary>62h. As 60h, because of the state the device is in.</summary>
    DeviceState = 0x62,

    /// <summary>63h. The object dictionary could not be generated, or there is none.</summary>
    NoObjectDictionary = 0x63,

    /// <summary>64h. The data element exists and has no data yet.</summary>
    NoDataAvailable = 0x64,

    /// <summary>70h. The USDO server has no resources for a further transfer at the moment.</summary>
    ServerBusy = 0x70,
}
