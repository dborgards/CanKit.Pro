using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.RawCan;
using CanKit.Pro.Tests.Infrastructure;
using static CanKit.Pro.CANopen.Safety.ForeignSrdoCaptureQuality;
using static CanKit.Pro.CANopen.Safety.ForeignSrdoStatus;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-061. The bus stamps real subscription entries on the same manual clock as the
// passive monitor. All script times are ticks relative to a nonzero host epoch.
internal sealed partial class SrdoReplay : IDisposable
{
    internal const long Ms = TimeSpan.TicksPerMillisecond;
    private const long Epoch = TimeSpan.TicksPerSecond;
    private readonly ManualTimeSource _clock = new();
    private readonly ControllableBus _bus = ControllableBus.Plain(VirtualAdapterFixture.NewSession("cia304"));
    private readonly CanBusService _service;
    private readonly ForeignSrdoMonitor _monitor;
    private readonly int _batch;
    private Guid _period;

    internal sealed record Event(long At, ForeignSrdoConfiguration? Source, ForeignSrdoStatus Status,
        ulong? Sequence = null, byte? Value = null, ForeignSrdoCaptureQuality Quality = Contiguous);

    internal sealed record State(ForeignSrdoConfiguration Source, ForeignSrdoStatus Status,
        long? LastValid = null, byte? Value = null, ForeignSrdoCaptureQuality Quality = Contiguous);

    internal SrdoReplay(int batch, int capacity, params ForeignSrdoConfiguration[] sources)
    {
        _batch = batch;
        AdvanceTo(0);
        _service = new CanBusService(_bus, _clock.GetTimestamp);
        _monitor = new ForeignSrdoMonitor(_service.Subscribe(bufferCapacity: capacity), "CAN-A",
            sources, ownsSubscription: true, clock: _clock);
        var initial = _monitor.Poll();
        initial.Observations.Should().BeEmpty();
        _period = initial.States.First().EvaluationPeriodId;
    }

    private void AdvanceTo(long at) =>
        _clock.Advance(TimeSpan.FromTicks(Epoch + at - _clock.GetTimestamp()));

    internal void Frame(long at, int id, byte data)
    {
        AdvanceTo(at);
        using var frame = CanFrame.Classic(id, new[] { data });
        _bus.RaiseObserved(frame, isEcho: false, receiveTimestamp: TimeSpan.FromTicks(2 * at));
    }

    internal void Replace(long at, ForeignSrdoConfiguration source)
    {
        AdvanceTo(at);
        _monitor.ReplaceConfigurations(new[] { source });
    }

    internal void Expect(long at, Event[] events, State[] states, long drops = 0, bool newPeriod = false)
    {
        AdvanceTo(at);
        string step = $"Poll({_batch}) through tick {at}";
        var trace = new List<ForeignSrdoObservation>();
        ForeignSrdoPollResult result;
        var frames = events.Where(e => e.Sequence.HasValue).ToArray();
        int read = 0;
        do
        {
            result = _monitor.Poll(_batch);
            int count = Math.Min(_batch, frames.Length - read);
            result.HasBacklog.Should().Be(count == _batch, step);
            result.Observations.Count(e => e.SequenceNumber.HasValue).Should().Be(count, step);
            read += count;
            result.DroppedFrameCount.Should().Be(drops, step);
            result.CaptureQuality.Should().Be(drops == 0 ? Contiguous : Incomplete, step);
            trace.AddRange(result.Observations);
            if (result.HasBacklog)
            {
                result.States.Should().HaveCount(states.Length, step);
                result.States.Should().OnlyContain(s => !s.IsCurrent && s.Signals.Count == 0, step);
                var lastFrame = frames[read - 1];
                if (lastFrame.Status != BeforeEvaluationPeriod)
                {
                    long watermark = Epoch + lastFrame.At;
                    result.States.Should().OnlyContain(s => s.AsOfTimestamp == watermark, step);
                    result.Observations.Should().NotContain(e => e.HostTimestamp > watermark, step);
                }
            }
        }
        while (result.HasBacklog);

        trace.Should().HaveCount(events.Length, step);
        for (int i = 0; i < events.Length; i++)
        {
            var e = events[i];
            var actual = trace[i];
            string where = $"{step}, event {i + 1}";
            actual.Status.Should().Be(e.Status, where);
            actual.BusIdentity.Should().Be("CAN-A", where);
            actual.Configuration.Should().BeSameAs(e.Source, where);
            actual.HostTimestamp.Should().Be(Epoch + e.At, where);
            actual.SequenceNumber.Should().Be(e.Sequence, where);
            actual.ReceiveTimestamp.Should().Be(e.Sequence.HasValue ? TimeSpan.FromTicks(2 * e.At) : null, where);
            actual.TimingAvailable.Should().Be(e.Status is not (CaptureGap or BeforeEvaluationPeriod), where);
            actual.CaptureQuality.Should().Be(e.Quality, where);
            CheckSignals(actual.Signals, e.Source, e.Value, where);
        }

        result.States.Should().HaveCount(states.Length, step);
        var period = result.States[0].EvaluationPeriodId;
        (period != _period).Should().Be(newPeriod, step);
        _period = period;
        trace.Should().NotContain(e => e.Status != CaptureGap && e.EvaluationPeriodId != period, step);
        for (int i = 0; i < states.Length; i++)
        {
            var expected = states[i];
            var actual = result.States[i];
            string where = $"{step}, state {i + 1}";
            actual.Configuration.Should().BeSameAs(expected.Source, where);
            actual.EvaluationPeriodId.Should().Be(period, where);
            actual.Status.Should().Be(expected.Status, where);
            actual.CaptureQuality.Should().Be(expected.Quality, where);
            actual.AsOfTimestamp.Should().Be(Epoch + at, where);
            actual.LastValidTimestamp.Should().Be(Epoch + expected.LastValid, where);
            actual.Age.Should().Be(expected.LastValid is long last ? TimeSpan.FromTicks(at - last) : null, where);
            actual.IsCurrent.Should().Be(expected.Value.HasValue, where);
            CheckSignals(actual.Signals, expected.Source, expected.Value, where);
        }
        _bus.TransmitCount.Should().Be(0, step);
    }

    private static void CheckSignals(IReadOnlyList<ForeignSrdoSignal> signals,
        ForeignSrdoConfiguration? source, byte? value, string where)
    {
        if (value is not byte data)
        {
            signals.Should().BeEmpty(where);
            return;
        }
        var signal = signals.Should().ContainSingle(where).Which;
        var mapping = source!.Mapping.Single();
        signal.Index.Should().Be(mapping.Index, where);
        signal.Subindex.Should().Be(mapping.Subindex, where);
        signal.Value.Should().Equal(new[] { data }, where);
    }

    public void Dispose()
    {
        _monitor.Dispose();
        _service.Dispose();
        _bus.Dispose();
        _bus.TransmitCount.Should().Be(0);
    }
}
