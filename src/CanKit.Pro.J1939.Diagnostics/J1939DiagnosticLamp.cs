namespace CanKit.Pro.J1939.Diagnostics;

/// <summary>Two-bit lamp status in the first byte of a DM1 or DM2.</summary>
public enum J1939LampStatus : byte
{
    /// <summary>Lamp off.</summary>
    Off = 0,
    /// <summary>Lamp on.</summary>
    On = 1,
    /// <summary>Reserved status code.</summary>
    Reserved = 2,
    /// <summary>No status available.</summary>
    NotAvailable = 3,
}

/// <summary>Two-bit flash status in the second byte of a DM1 or DM2.</summary>
public enum J1939LampFlashStatus : byte
{
    /// <summary>Slow flash (1 Hz).</summary>
    Slow = 0,
    /// <summary>Fast flash (2 Hz).</summary>
    Fast = 1,
    /// <summary>Reserved flash code.</summary>
    Reserved = 2,
    /// <summary>Do not flash or flash status unavailable (both encoded as 11).</summary>
    DoNotFlashOrNotAvailable = 3,
}

/// <summary>One lamp's two independent fields, without inferring one from the other.</summary>
public readonly struct J1939DiagnosticLamp
{
    internal J1939DiagnosticLamp(byte status, byte flash, int shift)
    {
        Status = (J1939LampStatus)((status >> shift) & 3);
        FlashStatus = (J1939LampFlashStatus)((flash >> shift) & 3);
    }

    /// <summary>The lamp state reported by the ECU.</summary>
    public J1939LampStatus Status { get; }

    /// <summary>The flash state reported by the ECU, even when the lamp is off.</summary>
    public J1939LampFlashStatus FlashStatus { get; }
}
