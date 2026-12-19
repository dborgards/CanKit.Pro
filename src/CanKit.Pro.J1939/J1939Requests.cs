using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Pro.Addressing;

namespace CanKit.Pro.J1939;

/// <summary>Requests application PGNs on nodes opened by <see cref="J1939Node"/>.</summary>
/// <remarks>
/// A reply must come from another ECU, carry the normalized PGN (or acknowledge it for
/// our claimed address) and be addressed to us or global. Single frames and complete
/// BAM and RTS/CTS transfers still reach <see cref="IJ1939Node.MessageReceived"/>.
/// Registration precedes transmission. Replies are eligible from the start of the driver
/// call when the service supplies a handoff timestamp, otherwise from request issuance.
/// Send failures propagate even if a reply has already arrived. Cancellation, node disposal
/// and address loss end collection without returning partial results.
/// J1939 has no transaction ID. Periodic data or a late reply to an earlier identical
/// request can satisfy a new request within its window.
/// </remarks>
public static class J1939Requests
{
    private const uint Acknowledgement = 0xE800;

    // Data names its PGN directly. Acknowledgements name it in bytes 6–8 and
    // identify the recipient in byte 5 even when sent globally.
    internal static bool TryClassify(J1939Message message, byte? address, out uint pgn, out J1939ResponseKind kind)
    {
        pgn = default;
        kind = J1939ResponseKind.Data;
        if (address is not byte local || message.SourceAddress == local || message.SourceAddress >= J1939Pgn.NullAddress
            || (message.DestinationAddress != local && message.DestinationAddress != J1939Pgn.GlobalAddress)
            || message.Pgn > J1939Pgn.MaxValue)
            return false;

        pgn = J1939Pgn.Normalize(message.Pgn);
        if (pgn != Acknowledgement) return true;

        var bytes = message.Payload.Span;
        if (bytes.Length != 8 || bytes[4] != local || bytes[0] > 3 || bytes[7] > 3) return false;
        pgn = J1939Pgn.Normalize((uint)(bytes[5] | bytes[6] << 8 | bytes[7] << 16));
        kind = bytes[0] switch
        {
            0 => J1939ResponseKind.Ack,
            1 => J1939ResponseKind.Nack,
            2 => J1939ResponseKind.AccessDenied,
            _ => J1939ResponseKind.CannotRespond
        };
        return true;
    }

    /// <summary>
    /// Sends PGN 59904 to one ECU (0x00–0xFD) and returns its first matching data message
    /// or acknowledgement. The positive <paramref name="timeout"/> includes transmission.
    /// </summary>
    /// <remarks>
    /// The PGN is normalized before sending and matching. Broadcast data from the specified
    /// ECU also qualifies. See <see cref="J1939Requests"/> for the limits of correlation.
    /// Requests for different PGNs or different ECUs may run concurrently.
    /// </remarks>
    /// <exception cref="J1939RequestTimeoutException">The deadline passed without both
    /// transmission confirmation and a matching reply.</exception>
    /// <exception cref="J1939NoAddressException">The node lacks or loses its claim.</exception>
    /// <exception cref="InvalidOperationException">An outstanding request could match the same reply.</exception>
    /// <exception cref="NotSupportedException">The node was not opened by <see cref="J1939Node"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Invalid application PGN, local or reserved
    /// destination address, or nonpositive timeout.</exception>
    public static async Task<J1939Response> RequestAsync(this IJ1939Node node, uint pgn,
        byte destinationAddress, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (destinationAddress >= J1939Pgn.NullAddress)
            throw new ArgumentOutOfRangeException(nameof(destinationAddress));
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        var responses = await Local(node).CollectResponsesAsync(ApplicationPgn(pgn), destinationAddress,
            timeout, cancellationToken).ConfigureAwait(false);
        return responses[0];
    }

    /// <summary>
    /// Sends a global Request (PGN 59904, destination 0xFF). Returns the first matching
    /// data message or acknowledgement per source, in arrival order, when the positive
    /// <paramref name="responseWindow"/> ends. Silence yields an empty list.
    /// </summary>
    /// <remarks>
    /// The window includes transmission. A negative acknowledgement counts only for its
    /// sender. See <see cref="J1939Requests"/> for matching and the limits of correlation.
    /// </remarks>
    /// <exception cref="J1939RequestTimeoutException">Transmission was still unconfirmed at expiry.</exception>
    /// <exception cref="J1939NoAddressException">The node lacks or loses its claim.</exception>
    /// <exception cref="InvalidOperationException">A request for the same normalized PGN is pending.</exception>
    /// <exception cref="NotSupportedException">The node was not opened by <see cref="J1939Node"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Invalid application PGN or nonpositive window.</exception>
    public static Task<IReadOnlyList<J1939Response>> RequestAllAsync(this IJ1939Node node, uint pgn,
        TimeSpan responseWindow, CancellationToken cancellationToken = default)
    {
        if (responseWindow <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(responseWindow));
        return Local(node).CollectResponsesAsync(ApplicationPgn(pgn), J1939Pgn.GlobalAddress,
            responseWindow, cancellationToken);
    }

    private static J1939NodeImpl Local(IJ1939Node node)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        return node as J1939NodeImpl
            ?? throw new NotSupportedException("PGN response collection requires a node opened by J1939Node.Open.");
    }

    private static uint ApplicationPgn(uint pgn)
    {
        uint normalized = J1939Pgn.Normalize(pgn);
        if (normalized is Acknowledgement or J1939Pgn.TpCm or J1939Pgn.TpDt or J1939Pgn.AddressClaimed or J1939Pgn.Request)
            throw new ArgumentOutOfRangeException(nameof(pgn), pgn, "Expected an application PGN.");
        return normalized;
    }
}

/// <summary>How an ECU answered a Request for a PGN.</summary>
public enum J1939ResponseKind
{
    /// <summary>The requested data, including any reassembled transport payload.</summary>
    Data,
    /// <summary>Positive acknowledgement (control byte 0).</summary>
    Ack,
    /// <summary>Negative acknowledgement (control byte 1).</summary>
    Nack,
    /// <summary>Access denied (control byte 2).</summary>
    AccessDenied,
    /// <summary>The ECU cannot respond (control byte 3).</summary>
    CannotRespond
}

/// <summary>One ECU's first reply to a PGN request.</summary>
public sealed class J1939Response
{
    internal J1939Response(J1939ResponseKind kind, J1939Message message)
    {
        Kind = kind;
        Message = message;
    }

    /// <summary>Data or the specific acknowledgement sent by the ECU.</summary>
    public J1939ResponseKind Kind { get; }

    /// <summary>The source address of the responding ECU.</summary>
    public byte SourceAddress => Message.SourceAddress;

    /// <summary>The original data message or PGN 59392 acknowledgement. Check <see cref="Kind"/>
    /// before decoding the payload as application data.</summary>
    public J1939Message Message { get; }
}
