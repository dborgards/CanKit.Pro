namespace CanKit.Pro.CANopen;

// Linked into the profile assemblies. Each profile supplies its own masks, states and
// sequencing. For an edge the other masked bits must match on both sides of the write.
// CiA 408 fixes the whole low nibble, CiA 402 fixes only bit 7.
internal readonly record struct ControlWordTransition<TState>(
    int Number, TState From, TState To, uint Mask, uint Value, uint RisingBit = 0)
    where TState : struct, System.Enum
{
    internal bool ResetEdge => RisingBit != 0;

    internal bool Matches(uint previous, uint current)
        => (current & Mask) == Value && (!ResetEdge || (previous & Mask) == (Value & ~RisingBit));
}
