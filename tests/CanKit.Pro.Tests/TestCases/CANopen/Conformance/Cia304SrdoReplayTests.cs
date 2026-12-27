using System;
using System.Collections.Generic;
using CanKit.Pro.CANopen.Pdo;
using CanKit.Pro.CANopen.Safety;
using CanKit.Pro.Tests.Infrastructure;
using Xunit;
using static CanKit.Pro.CANopen.Safety.ForeignSrdoCaptureQuality;
using static CanKit.Pro.CANopen.Safety.ForeignSrdoStatus;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SrdoReplay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-061, #702. See cia304-srdo-replay.md for the observer policy and literal vectors.
public class Cia304SrdoReplayTests : IClassFixture<VirtualAdapterFixture>
{
    private static ForeignSrdoConfiguration Source(ushort index = 0x2000, uint id = 0x101, int cycle = 30)
        => new(5, id == 0x101 ? 1 : 2, id, id + 1, new[] { new PdoMappingEntry(index, 1, 8) },
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(cycle), $"DCF {index:X4}");

    // A valid pair at 2 ms puts SCT at 32 ms. Replace the normal at 20, 22 or 24 ms
    // so the new SRVT falls before, on or after SCT. DD inverts the superseded 22.
    public static TheoryData<int, int, int, bool, int> Races
    {
        get
        {
            var rows = new TheoryData<int, int, int, bool, int>();
            foreach (var (replacement, firstDue) in new[] { (20, 30), (22, 32), (24, 32) })
                foreach (int offset in new[] { -1, 0, 1 })
                    foreach (bool stale in new[] { false, true })
                        foreach (int batch in new[] { 1, 2, 16 })
                            rows.Add(replacement, firstDue, offset, stale, batch);
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(Races))]
    public void Inversion_Races_The_Replacement_Window_And_Cycle(
        int replacement, int firstDue, int offset, bool stale, int batch)
    {
        var a = Source();
        using var r = new SrdoReplay(batch, 8, a);
        r.Frame(Ms, 0x101, 0x11);
        r.Frame(2 * Ms, 0x102, 0xEE);
        r.Expect(3 * Ms, [new(Ms, a, WaitingForInverted, 1), new(2 * Ms, a, Valid, 2, 0x11)],
            [new(a, Valid, 2 * Ms, 0x11)]);

        long due = firstDue * Ms;
        long arrival = due + offset;
        r.Frame(17 * Ms, 0x101, 0x22);
        r.Frame(replacement * Ms, 0x101, 0x33);
        r.Frame(arrival, 0x102, stale ? (byte)0xDD : (byte)0xCC);
        var events = new List<Event>
        {
            new(17 * Ms, a, WaitingForInverted, 3),
            new(replacement * Ms, a, WaitingForInverted, 4)
        };
        if (offset >= 0)
            events.Add(new(due, a, firstDue == 30 ? ValidationTimeExpired : SafeguardCycleExpired));
        var status = offset >= 0 ? OutOfOrder : stale ? Mismatch : Valid;
        byte? value = status == Valid ? (byte)0x33 : null;
        events.Add(new(arrival, a, status, 5, value));
        long last = status == Valid ? arrival : 2 * Ms;
        r.Expect(arrival, events.ToArray(), [new(a, status, last, value)]);

        // Only a valid pair renews SCT. SRVT expiring first leaves SCT armed.
        if (status != Valid && arrival < 32 * Ms)
            r.Expect(33 * Ms, [new(32 * Ms, a, SafeguardCycleExpired)], [new(a, SafeguardCycleExpired, last)]);
        else
            r.Expect(33 * Ms, [], [new(a, status, last, value)]);

        r.Frame(34 * Ms, 0x101, 0x44);
        r.Frame(35 * Ms, 0x102, 0xBB);
        r.Expect(65 * Ms, [new(34 * Ms, a, WaitingForInverted, 6), new(35 * Ms, a, Valid, 7, 0x44),
            new(65 * Ms, a, SafeguardCycleExpired)], [new(a, SafeguardCycleExpired, 35 * Ms)]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public void Delayed_Inversion_Crosses_Both_Deadlines_In_One_Drain(int batch)
    {
        var a = Source();
        using var r = new SrdoReplay(batch, 8, a);
        r.Frame(12 * Ms, 0x101, 0x11);
        r.Frame(18 * Ms, 0x101, 0x22);
        r.Frame(30 * Ms, 0x102, 0xDD);
        r.Expect(40 * Ms, [new(12 * Ms, a, WaitingForInverted, 1), new(18 * Ms, a, WaitingForInverted, 2),
            new(28 * Ms, a, ValidationTimeExpired), new(30 * Ms, a, SafeguardCycleExpired),
            new(30 * Ms, a, OutOfOrder, 3)], [new(a, OutOfOrder)]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void Replacement_Itself_Races_The_Old_Deadline(int offset)
    {
        foreach (int batch in new[] { 1, 2, 16 })
        {
            // B's SCT and A's SRVT both fall at 11 ms. The two pairs are interleaved.
            var a = Source();
            var b = Source(0x2100, 0x103, cycle: 11);
            using var r = new SrdoReplay(batch, 8, a, b);
            long at = 11 * Ms + offset;
            r.Frame(Ms, 0x101, 0x11);
            r.Frame(2 * Ms, 0x103, 0x22);
            r.Frame(at, 0x101, 0x33);
            r.Frame(at, 0x103, 0x44);
            var events = new List<Event> { new(Ms, a, WaitingForInverted, 1), new(2 * Ms, b, WaitingForInverted, 2) };
            if (offset >= 0)
            {
                events.Add(new(11 * Ms, a, ValidationTimeExpired));
                events.Add(new(11 * Ms, b, SafeguardCycleExpired));
            }
            events.Add(new(at, a, WaitingForInverted, 3));
            events.Add(new(at, b, WaitingForInverted, 4));
            r.Expect(at, events.ToArray(), [new(a, WaitingForInverted), new(b, WaitingForInverted)]);

            r.Frame(12 * Ms, 0x104, 0xBB);
            r.Frame(13 * Ms, 0x102, 0xCC);
            if (offset < 0)
                r.Expect(14 * Ms, [new(11 * Ms, b, SafeguardCycleExpired), new(12 * Ms, b, OutOfOrder, 5),
                    new(13 * Ms, a, Valid, 6, 0x33)], [new(a, Valid, 13 * Ms, 0x33), new(b, OutOfOrder)]);
            else
                r.Expect(14 * Ms, [new(12 * Ms, b, Valid, 5, 0x44), new(13 * Ms, a, Valid, 6, 0x33)],
                    [new(a, Valid, 13 * Ms, 0x33), new(b, Valid, 12 * Ms, 0x44)]);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public void Overflow_Invalidates_Current_And_Pending_Data_And_Recovery_Is_Per_Source(int batch)
    {
        var a = Source();
        var b = Source(0x2100, 0x103);
        using var r = new SrdoReplay(batch, 2, a, b);
        r.Frame(Ms, 0x101, 0x11);
        r.Frame(2 * Ms, 0x102, 0xEE);
        r.Expect(2 * Ms, [new(Ms, a, WaitingForInverted, 1), new(2 * Ms, a, Valid, 2, 0x11)],
            [new(a, Valid, 2 * Ms, 0x11), new(b, NotReceived)]);
        r.Frame(3 * Ms, 0x103, 0x22);
        r.Expect(3 * Ms, [new(3 * Ms, b, WaitingForInverted, 3)],
            [new(a, Valid, 2 * Ms, 0x11), new(b, WaitingForInverted)]);

        r.Frame(4 * Ms, 0x103, 0x33); // evicted from the two-entry subscription
        r.Frame(5 * Ms, 0x104, 0xDD);
        r.Frame(6 * Ms, 0x102, 0xEE);
        var gap = new Event(3 * Ms, null, CaptureGap, Quality: Incomplete);
        r.Expect(7 * Ms, [gap, gap, new(5 * Ms, b, StartupInverted, 5, Quality: Incomplete),
            new(6 * Ms, a, StartupInverted, 6, Quality: Incomplete)],
            [new(a, StartupInverted, 2 * Ms, Quality: Incomplete), new(b, StartupInverted, Quality: Incomplete)],
            drops: 1, newPeriod: true);

        r.Frame(8 * Ms, 0x103, 0x44);
        r.Frame(9 * Ms, 0x104, 0xBB);
        r.Expect(34 * Ms, [new(8 * Ms, b, WaitingForInverted, 7, Quality: Incomplete), new(9 * Ms, b, Valid, 8, 0x44)],
            [new(a, StartupInverted, 2 * Ms, Quality: Incomplete), new(b, Valid, 9 * Ms, 0x44)], drops: 1);
        r.Expect(40 * Ms, [new(36 * Ms, a, SafeguardCycleExpired, Quality: Incomplete),
            new(39 * Ms, b, SafeguardCycleExpired)],
            [new(a, SafeguardCycleExpired, 2 * Ms, Quality: Incomplete), new(b, SafeguardCycleExpired, 9 * Ms)], drops: 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public void New_Configuration_Discards_History_Pending_And_Queued_Data(int batch)
    {
        var a = Source();
        var next = Source(0x3000);
        using var r = new SrdoReplay(batch, 8, a);
        r.Frame(Ms, 0x101, 0x11);
        r.Frame(2 * Ms, 0x102, 0xEE);
        r.Frame(3 * Ms, 0x101, 0x22);
        r.Expect(3 * Ms, [new(Ms, a, WaitingForInverted, 1), new(2 * Ms, a, Valid, 2, 0x11),
            new(3 * Ms, a, WaitingForInverted, 3)], [new(a, WaitingForInverted, 2 * Ms)]);

        r.Frame(4 * Ms, 0x102, 0xDD);
        r.Frame(5 * Ms, 0x101, 0x33);
        r.Replace(6 * Ms, next);
        r.Frame(6 * Ms, 0x102, 0xCC);
        r.Expect(14 * Ms, [new(4 * Ms, next, BeforeEvaluationPeriod, 4), new(5 * Ms, next, BeforeEvaluationPeriod, 5),
            new(6 * Ms, next, StartupInverted, 6)], [new(next, StartupInverted)], newPeriod: true);
        r.Frame(15 * Ms, 0x101, 0x44);
        r.Frame(16 * Ms, 0x102, 0xBB);
        r.Expect(37 * Ms, [new(15 * Ms, next, WaitingForInverted, 7), new(16 * Ms, next, Valid, 8, 0x44)],
            [new(next, Valid, 16 * Ms, 0x44)]);
    }
}
