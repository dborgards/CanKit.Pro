using System;
using System.Collections.Generic;
using System.Linq;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// CiA 301 v4.2.0 §§7.2.4.3.2–4 and 7.2.4.3.17. Only the inputs in the pilot
// register are defined here. Reject malformed fixtures instead of modelling
// other SDO services. This file deliberately has no CanKit dependencies.
internal sealed class SegmentedDownloadOracle(byte[] initialValue)
{
    internal sealed record Checkpoint(string Rule, byte[] Response, byte[] Value);

    private readonly List<byte> _staged = new();
    private byte[] _value = initialValue.ToArray();
    private int _length;
    private int _accepted;

    internal Checkpoint Step(byte[] request)
    {
        if (request.Length != 8) throw new ArgumentException("Expected eight bytes.", nameof(request));
        int command = request[0];
        if (command == 0x21)
        {
            if (_length != 0 || request[1] != 0x34 || request[2] != 0x21 || request[3] != 2
                || request[4] <= 7 || request.Skip(5).Any(b => b != 0))
                throw new InvalidOperationException("Outside the pilot's initiate scope.");

            _length = request[4];
            _accepted = 0;
            _staged.Clear();
            return new("DL-INIT", new byte[] { 0x60, 0x34, 0x21, 2, 0, 0, 0, 0 }, _value);
        }

        if (_length == 0 || command >= 0x20)
            throw new InvalidOperationException("Expected a segment of an open download.");

        bool last = (command & 1) != 0;
        int count = 7 - ((command >> 1) & 7);
        int total = _staged.Count + count;
        if (count == 0 || (last ? total != _length : count != 7 || total >= _length))
            throw new InvalidOperationException("The vector must isolate the toggle from length errors.");

        // DL-IGNORE forbids using the repeated data. P-ABORT pins CanKit.Pro's
        // choice to abort. Table 22 defines the code if that error is reported.
        if ((command >> 4) != _accepted % 2)
        {
            _length = 0;
            return new("DL-IGNORE/P-ABORT", new byte[] { 0x80, 0x34, 0x21, 2, 0, 0, 3, 5 }, _value);
        }

        byte ack = _accepted % 2 == 0 ? (byte)0x20 : (byte)0x30;
        _staged.AddRange(request.Skip(1).Take(count));
        _accepted++;
        if (last)
        {
            _value = _staged.ToArray();
            _length = 0;
        }

        return new(last ? "DL-END" : "DL-ACK", new byte[] { ack, 0, 0, 0, 0, 0, 0, 0 }, _value);
    }
}
