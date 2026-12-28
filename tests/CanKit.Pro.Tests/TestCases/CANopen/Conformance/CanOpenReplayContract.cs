using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

internal sealed partial class SdoReplay : IReplayAdapter<SdoReplay.Input, SdoReplay.Observation>
{
    [DataContract, KnownType(typeof(Receive)), KnownType(typeof(Advance)), KnownType(typeof(ReadDomain))]
    internal abstract record Input;
    [DataContract]
    internal sealed record Receive([property: DataMember] int Id, [property: DataMember] string Data) : Input;
    [DataContract]
    internal sealed record Advance([property: DataMember] long Ticks) : Input;
    [DataContract]
    internal sealed record ReadDomain([property: DataMember] ushort Index, [property: DataMember] byte Subindex) : Input;

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(Domain))]
    internal abstract record Observation;
    [DataContract]
    internal sealed record Wire([property: DataMember] uint Id, [property: DataMember] string Data) : Observation
    {
        // Diagnostics of every SDO replay suite read as a trace line, 5AA 60..., as before the contract.
        public override string ToString() => $"{Id:X3} {Data}";
    }
    [DataContract]
    internal sealed record Domain([property: DataMember] string Data) : Observation;

    // Fence every scripted receive, including the ones that turn out to be silent.
    async Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        switch (input)
        {
            case Receive rx:
                await InjectAsync(rx.Id, rx.Data, true, stop);
                break;
            case Advance advance:
                _clock.Advance(TimeSpan.FromTicks(advance.Ticks));
                break;
            case ReadDomain:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(input));
        }
        await CanOpenTransmitBarrier.DrainAsync(Node);
        // A block upload sends its sub-block from a task of its own, which the drain does not
        // see. The step is complete once that task has run out and its last frame has left.
        Task? batch = null;
        await Node.PostToActorAsync(() => batch = Node.SdoBlockUploadBatchForTests);
        if (batch != null)
        {
            await batch.WithTimeoutAsync(Guard);
            await CanOpenTransmitBarrier.DrainAsync(Node);
        }
        var result = new List<Observation>();
        while (_wire.Reader.TryRead(out var frame)) result.Add(frame);
        if (input is ReadDomain read)
            result.Add(new Domain(Hex(Node.ObjectDictionary.ReadRaw(read.Index, read.Subindex))));
        return result.ToArray();
    }
}

internal sealed partial class SrdoReplay : IReplayAdapter<SrdoReplay.Input, SrdoReplay.Observation>
{
    [DataContract, KnownType(typeof(Capture)), KnownType(typeof(PollAt))]
    internal abstract record Input;
    [DataContract]
    internal sealed record Capture([property: DataMember] long At, [property: DataMember] int Id,
        [property: DataMember] byte Data) : Input;
    [DataContract]
    internal sealed record PollAt([property: DataMember] long At) : Input;

    [DataContract, KnownType(typeof(Item)), KnownType(typeof(Snapshot)), KnownType(typeof(Summary))]
    internal abstract record Observation;
    [DataContract]
    internal sealed record Item([property: DataMember] long At, [property: DataMember] int? Source,
        [property: DataMember] ForeignSrdoStatus Status, [property: DataMember] ulong? Sequence,
        [property: DataMember] byte? Value, [property: DataMember] ForeignSrdoCaptureQuality Quality) : Observation;
    [DataContract]
    internal sealed record Snapshot([property: DataMember] long At, [property: DataMember] int Source,
        [property: DataMember] ForeignSrdoStatus Status, [property: DataMember] long? LastValid,
        [property: DataMember] bool Current, [property: DataMember] byte? Value,
        [property: DataMember] ForeignSrdoCaptureQuality Quality) : Observation;
    [DataContract]
    internal sealed record Summary([property: DataMember] long? Drops, [property: DataMember] int Transmits,
        [property: DataMember] ForeignSrdoCaptureQuality Quality) : Observation;

    // Single-byte mappings in this scope. Compare stable source numbers, never per-run GUIDs.
    private static byte? Value(IReadOnlyList<ForeignSrdoSignal> signals) =>
        signals.Count == 0 ? null : signals.Single().Value.Single();

    Task<Observation[]> IReplayAdapter<Input, Observation>.ApplyAsync(Input input, CancellationToken stop)
    {
        if (input is Capture frame)
        {
            Frame(frame.At, frame.Id, frame.Data);
            return Task.FromResult(Array.Empty<Observation>());
        }
        if (input is not PollAt poll) throw new ArgumentOutOfRangeException(nameof(input));
        AdvanceTo(poll.At);
        var result = new List<Observation>();
        ForeignSrdoPollResult batch;
        do
        {
            stop.ThrowIfCancellationRequested();
            batch = _monitor.Poll(_batch);
            foreach (var e in batch.Observations)
                result.Add(new Item(e.HostTimestamp - Epoch, e.Configuration?.Number, e.Status,
                    e.SequenceNumber, Value(e.Signals), e.CaptureQuality));
            if (batch.HasBacklog && batch.States.Any(s => s.IsCurrent || s.Signals.Count != 0))
                throw new InvalidOperationException("Current SRDO data exposed during backlog.");
        }
        while (batch.HasBacklog);
        foreach (var s in batch.States)
            result.Add(new Snapshot(s.AsOfTimestamp - Epoch, s.Configuration.Number, s.Status,
                s.LastValidTimestamp - Epoch, s.IsCurrent, Value(s.Signals), s.CaptureQuality));
        result.Add(new Summary(batch.DroppedFrameCount, _bus.TransmitCount, batch.CaptureQuality));
        return Task.FromResult(result.ToArray());
    }
}
