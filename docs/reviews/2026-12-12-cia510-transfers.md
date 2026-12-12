# CiA 510 segmented and block SDO review — 2026-12-12

## Scope and protocol mapping

CiA 510 v1.1.1 §§5.2–5.3 map CiA 301 SDO client/server frames to CAM11/CAM21.
This change extends both endpoints from expedited-only service to segmented and
block uploads/downloads. It retains destination-specific eight-byte PGs 0500h/0600h
at priority 7 and the existing CEM mapping. J1939 TP is not used for SDO segments.

The public constructors and existing methods remain available. Additive overloads
accept the existing `SdoTransferMode`; `Cia510Options` controls bounded buffering,
idle timeouts, block negotiation and retry limits. Auto downloads use the configured
block threshold; Auto uploads use classic SDO. Forced block uploads can permit the
CiA 301 protocol switch through their configured switch threshold.

## Design review

- CANopen frame builders/parsers and CRC-16/XMODEM are reused. The shared block sender
  and receiver implement identical sequence and partial-ACK rules in both directions.
- Segmented transfers validate toggle, final-byte count and declared length. Unknown
  lengths remain bounded. Block transfers validate sequence, block size, ACK range,
  final padding, actual length and negotiated CRC. A partial ACK retains the accepted
  prefix and retries the original sequence numbers; a new block size applies only
  after a fully acknowledged sub-block.
- A download reaches the dictionary once, after complete validation. The adapter
  retains CANopen access checks and write callbacks. The optional preflight interface
  rejects inaccessible objects and incompatible declared sizes before receiving data;
  existing application dictionaries need no new interface implementation.
- The client serializes whole transfers, pins both addresses, and bounds its inbox.
  Each server source address owns an independent bounded transfer. Server state is
  serialized, reentrant requests are queued, and sends occur outside the state lock.
  Timeout, cancellation, abort, disposal and local address changes discard incomplete
  state. Peer aborts stop further client block frames; transport failures trigger a
  best-effort abort while preserving the original exception.
- API approval changes were copied from the generated received file and reviewed as
  additive. Neither Codecov thresholds nor coverage exclusions were changed.

## TDD and mutation evidence

The initial segmented round trips and independent raw block conversations failed
against the expedited-only implementation, then passed with the transfer engines.
The raw block test uses the independent ASCII `123456789` CRC vector `31C3h`.

Two additional regression tests were observed failing before their fixes:
`TransportFailureAbortsPartialBlockAndAllowsImmediateRetry` found no abort after a
failed send; `PeerAbortStopsTheRemainingBlockBurst` observed additional segments
after a peer abort. Both passed after the client cleanup and failure checks changed.

Temporary mutations disabled CRC validation and resent a whole sub-block instead
of its missing suffix. The CRC-corruption and partial-ACK tests failed for both
upload and download. The original source was restored before final validation.

Additional coverage exercises empty values, all expedited widths, seven-byte and
sub-block boundaries, 127-segment blocks (including data bytes resembling control
commands), omitted lengths, CRC negotiation, protocol switching, malformed frames,
retry exhaustion, memory bounds, simultaneous source addresses, address changes,
cancellation and timeout recovery. The virtual-bus integration uses real J1939 nodes
for expedited, segmented and block transfers plus emergency delivery.

## Automated review follow-up

The initial Codecov report prompted additional negative protocol and transport
lifecycle tests: malformed upload/download continuations and acknowledgements,
invalid block ends, protocol-switch limits, fixed-width preflight checks, send
timeout despite an already received reply, background transport failure, cancellation
of a blocked server response, emergency disposal and custom dictionaries without
preflight support. These exercise existing behavior without relaxing validation.

CodeQL's misleading-indentation notes were addressed by expanding test callbacks.
Its filtering suggestion retains the channel snapshot before lazy filtering, so
reentrant callbacks cannot invalidate enumeration. General catches remain intentional
at three boundaries: abort-send cleanup preserves the original transfer failure,
background sends report arbitrary adapter exceptions, and failing error observers
cannot suppress other observers. Each note has an answer in its review thread.

## Validation record

- Release solution build with `CI=true` and `CanKitProTestNetFrameworkLeg=true`:
  passed, zero warnings/errors; both shipping targets and the net48 tests compile.
- Full net10.0 suite with XPlat coverage: **6,391 passed**, none failed or skipped;
  **132** test cases belong to the CiA 510 namespace.
- CiA 510 coverage from a single fresh Cobertura report: **99.07% lines, 91.59%
  branches**. Shared transfer helpers and all client transfer routines have no uncovered
  executable lines. Remaining uncovered lines are primarily defensive error paths;
  this measurement is not a claim of exhaustive state-space or hardware conformance.
- `dotnet format --verify-no-changes`: passed after correcting switch-label layout.
- Fresh Release pack with `CI=true` and `eng/verify-packages.py`: **13 packages passed**.

Hardware interoperability and external conformance certification are outside this
software-only validation. GitHub CI, Codecov and automated review results are tracked
on the pull request.
