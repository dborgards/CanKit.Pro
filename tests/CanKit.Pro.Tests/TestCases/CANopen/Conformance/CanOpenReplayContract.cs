using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.CANopen.Sdo;
using CanKit.Pro.Tests.Infrastructure.Replay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

internal sealed partial class SdoReplay : IReplayAdapter<SdoReplay.Input, SdoReplay.Observation>
{
    [DataContract, KnownType(typeof(Receive)), KnownType(typeof(Advance)), KnownType(typeof(ReadDomain)),
        KnownType(typeof(Download)), KnownType(typeof(Upload)), KnownType(typeof(Result))]
    internal abstract record Input;
    [DataContract]
    internal sealed record Receive([property: DataMember] int Id, [property: DataMember] string Data) : Input;
    [DataContract]
    internal sealed record Advance([property: DataMember] long Ticks) : Input;
    [DataContract]
    internal sealed record ReadDomain([property: DataMember] ushort Index, [property: DataMember] byte Subindex) : Input;

    // The node as SDO client of node 11h: requests leave on 611h, the script answers on 591h.
    [DataContract]
    internal sealed record Download([property: DataMember] ushort Index, [property: DataMember] byte Subindex,
        [property: DataMember] string Data, [property: DataMember] bool Block = false) : Input;
    [DataContract]
    internal sealed record Upload([property: DataMember] ushort Index, [property: DataMember] byte Subindex,
        [property: DataMember] bool Block = false) : Input;
    [DataContract]
    internal sealed record Result : Input;

    [DataContract, KnownType(typeof(Wire)), KnownType(typeof(Domain)), KnownType(typeof(Outcome))]
    internal abstract record Observation;
    [DataContract]
    internal sealed record Wire([property: DataMember] uint Id, [property: DataMember] string Data) : Observation
    {
        // Diagnostics of every SDO replay suite read as a trace line, 5AA 60..., as before the contract.
        public override string ToString() => $"{Id:X3} {Data}";
    }
    [DataContract]
    internal sealed record Domain([property: DataMember] string Data) : Observation;

    // How the client transfer stands: pending, done with the uploaded bytes, or aborted with the
    // code and whether the client or the server sent it.
    [DataContract]
    internal sealed record Outcome([property: DataMember] string State, [property: DataMember] string? Data = null,
        [property: DataMember] uint? Code = null) : Observation
    {
        internal const string Pending = "pending", Done = "done", AbortedHere = "aborted by the client", AbortedThere = "aborted by the server";

        public override string ToString() => Code is { } code ? $"{State} {code:X8}h" : Data == null ? State : $"{State} {Data}";
    }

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
            case Download download:
                _transfer = Node.SdoDownloadAsync(0x11, download.Index, download.Subindex, Bytes(download.Data),
                    download.Block ? SdoTransferMode.Block : SdoTransferMode.Auto);
                break;
            case Upload upload:
                _transfer = _upload = Node.SdoUploadAsync(0x11, upload.Index, upload.Subindex,
                    upload.Block ? SdoTransferMode.Block : SdoTransferMode.Auto);
                break;
            case Result:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(input));
        }
        await CanOpenTransmitBarrier.DrainAsync(Node);
        // A sub-block is sent by a task of its own, which the drain does not see: the server's in a
        // block upload, the client's in a block download. The step is complete once that task has
        // run out and its last frame has left.
        Task? served = null, sent = null;
        await Node.PostToActorAsync(() =>
        {
            served = Node.SdoBlockUploadBatchForTests;
            sent = Node.SdoBlockDownloadBatchForTests(0x11);
        });
        foreach (var batch in new[] { served, sent }.OfType<Task>())
        {
            await batch.WithTimeoutAsync(Guard);
            await CanOpenTransmitBarrier.DrainAsync(Node);
        }
        var result = new List<Observation>();
        while (_wire.Reader.TryRead(out var frame)) result.Add(frame);
        if (input is ReadDomain read)
            result.Add(new Domain(Hex(Node.ObjectDictionary.ReadRaw(read.Index, read.Subindex))));
        if (input is Result)
            result.Add(await OutcomeAsync());
        return result.ToArray();
    }
}

internal sealed partial class SdoReplay
{
    private Task? _transfer;
    private Task<byte[]>? _upload;

    // The transfer's task is completed on the actor, so after the drain it has settled or it is
    // waiting for the next frame of the script. That takes a drain which waits for a send to
    // report how it ended: a transfer that completes once its last request is on the wire, as a
    // block upload does with its end response, is completed by that report (#762).
    private async Task<Outcome> OutcomeAsync()
    {
        if (_transfer is not { } transfer) throw new InvalidOperationException("No client transfer was started.");
        if (!transfer.IsCompleted) return new Outcome(Outcome.Pending);
        try
        {
            await transfer;
            return new Outcome(Outcome.Done, ReferenceEquals(transfer, _upload) ? Hex(await _upload!) : null);
        }
        catch (SdoAbortException abort)
        {
            return new Outcome(abort.Origin == SdoAbortOrigin.Local ? Outcome.AbortedHere : Outcome.AbortedThere, null, abort.AbortCode);
        }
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
