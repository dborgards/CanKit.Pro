namespace CanKit.Pro.CANopen.Application;

/// <summary>A claimed entry and the kinds of write coalesced for it in one notification round.</summary>
public readonly record struct CanOpenWrittenEntry(CanOpenObjectAddress Address, CanOpenWriteOrigins Origins);

/// <summary>The set of services that committed a reported change. Its default value is the empty set.</summary>
public readonly struct CanOpenWriteOrigins
{
    private readonly int _bits;

    private CanOpenWriteOrigins(int bits) => _bits = bits;

    /// <summary>Whether the batch includes a write by the given service.</summary>
    public bool Contains(CanOpenWriteKind kind)
        => (uint)kind < sizeof(int) * 8 && (_bits & (1 << (int)kind)) != 0;

    internal CanOpenWriteOrigins Including(CanOpenWriteKind kind) => new(_bits | (1 << (int)kind));
}
