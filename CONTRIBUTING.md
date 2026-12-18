# Contributing to CanKit.Pro

Thanks for helping. This page covers the three things that are specific to this repository:
how branches and commits work (they decide releases), how to run the tests, and where a change
belongs — here or upstream in CanKit.

## Does your change belong here?

CanKit.Pro sits **on top of** [CanKit](https://github.com/pkuyo/CanKit), which it consumes as a
NuGet package. It does not fork it.

- **Adapters, `ICanBus`, `CanFrame`, timing, the registry** → upstream, at
  [pkuyo/CanKit](https://github.com/pkuyo/CanKit). We cannot fix those here, and a workaround
  layered on top usually makes the eventual upstream fix harder.
- **Demultiplexing, actors and scheduling, deadlines and bus state, CAN-ID arithmetic, and the
  protocol stacks above them** → here.

Moving to a new CanKit version is a single change: bump `CanKitVersion` in
`eng/Dependencies.props` and let CI tell you whether anything broke.

## Getting set up

```bash
git clone https://github.com/dborgards/CanKit.Pro.git
cd CanKit.Pro
dotnet build CanKit.Pro.sln -c Release
dotnet test  CanKit.Pro.sln -c Release
```

That is enough to start; [Before you push](#before-you-push) lists what a pull request is held to.

You need the **.NET 10 SDK or newer** (`global.json` pins `10.0.100` and rolls forward to a later
major if that is what you have installed). No CAN hardware is needed — the whole suite runs on CanKit's `virtual://` loopback
adapter and on in-repo test doubles.

A local build produces version `0.0.0`, deliberately: nothing in the build computes a version, it
only receives one from the pipeline or from semantic-release. To see what GitVersion makes of your
working copy, ask it directly:

```bash
dotnet tool restore
dotnet gitversion
```

## Before you push

The pull-request checks run the same commands, and `format` and `pack (dry run)` are required
checks of the `main` ruleset, so run them first rather than letting CI be the compiler:

```bash
dotnet build  CanKit.Pro.sln -c Release -p:CI=true       # CI=true turns warnings into errors
dotnet test   CanKit.Pro.sln -c Release --no-build --framework net10.0 \
  --logger trx --results-directory artifacts/test-results
dotnet format CanKit.Pro.sln --verify-no-changes         # `dotnet format CanKit.Pro.sln` fixes it
out=$(mktemp -d) && dotnet pack CanKit.Pro.sln -c Release -o "$out" \
  && python3 eng/verify-packages.py "$out"               # fresh dir: a stale one hides a missing package
```

Why each step matters locally:

- `-p:CI=true` — warnings are errors only in CI (`Directory.Build.props`), so a plain build can be
  green and the pull request red.
- `dotnet format` is not optional: it is the single arbiter of code style and a required check.
- Packing runs package validation (ApiCompat, `src/Directory.Build.props`), which a build never
  does; without it the first you hear of an API break is the `pack (dry run)` job.

If xUnit prints `[FATAL ERROR]`, check the exit code of `dotnet test`. A runner error can set it
to 1 even when the console counts every test as passed. Open the TRX file from that run in
`artifacts/test-results`. In CI, download the `test-results-<os>` artifact from the workflow
run and open the TRX for the affected framework. Under `ResultSummary`, `RunInfos` contains the
error header and `Output/StdOut` contains the exception message and stack trace from the runner.

Two more checks run in CI and are quick to run locally: `python3 eng/verify-requirements-traceability.py`
(every `Must` requirement needs a test, and every id you cite must exist) and the SBOM pair in
[docs/supply-chain.md](https://github.com/dborgards/CanKit.Pro/blob/main/docs/supply-chain.md) when you touch packaging.

## Branching

Trunk-based, one long-lived branch:

| Branch | Purpose |
| --- | --- |
| `main` | Always releasable. Releases are cut by hand (the `Release` workflow, `workflow_dispatch`); semantic-release then analyses every commit since the last tag, so a merge alone publishes nothing. |
| `feat/…`, `fix/…`, `docs/…` | Short-lived. Branch from `main`, open a pull request into `main`. |

There is no `develop` and no release branch: the version is computed from the commits, so a
staging branch would only add a place for the two to disagree.

## Commits and pull-request titles decide the release

Pull requests are merged with a merge commit, and **every commit on the branch is retained and
analysed by semantic-release** — not only the pull-request title. `git log --first-parent main`
shows `Merge pull request …` throughout; the merge commit's own subject is not a Conventional
Commit and contributes nothing, so the branch commits are what decide the release.

Write every commit as a [Conventional Commit](https://www.conventionalcommits.org/), and keep the
pull-request title one as well — it is what reviewers read, and it is what would decide the
release if the repository ever switches to squash merging:

```
feat(rawcan): expose per-subscription drop counters      -> minor release
fix(actor): stop Dispose deadlocking on the loop thread  -> patch release
feat(addressing)!: rename ComposePgn parameters          -> major release
docs: explain the deadline rearm semantics               -> no release
```

Scopes match the packages: `rawcan`, `actor`, `addressing`, `reliability`, `isotp`, `j1939`,
`j1939tp`, `uds`, `canopen`, plus `docs`, `ci`, `build`, `deps`.

A breaking change needs both the `!` marker and a footer that says what to do about it:

```
feat(rawcan)!: ISubscription.Frames requires a CancellationToken

BREAKING CHANGE: `Frames` is now `Frames(CancellationToken)`. Callers using
`await foreach (var f in sub.Frames.WithCancellation(token))` become
`await foreach (var f in sub.Frames(token))`.
```

Make `BREAKING CHANGE:` the **last** footer. The changelog generator takes everything after it, to
the end of the message, as the note — so a `Co-Authored-By:` or other trailer placed below it is
printed in the release notes as part of the breaking change (the 1.3.0 entries in `CHANGELOG.md`
show exactly that). Put such trailers above it.

The `commit subjects` job in CI (pull requests only) lists every branch commit whose subject is not
a Conventional Commit. Merge commits (more than one parent) are skipped whatever their subject:
semantic-release reads them but ignores a subject that is not a Conventional Commit. The job is
deliberately not a required check — it reports, the maintainer decides — and `eng/check-commit-subjects.py <base>`
runs the same check locally.

Types that never release on their own: `docs`, `test`, `chore`, `ci`, `style`, `refactor`. Use
them honestly — labelling a behaviour change as `refactor` means it ships with no changelog entry
and no version bump, which is worse than a noisy changelog.

## Tests

Every behavioural change needs a test, and tests here are expected to be deterministic:

- **No hardware, no timing luck.** Use the `virtual://` loopback adapter for anything about real
  bus behaviour, and `ControllableBus` (`tests/CanKit.Pro.Tests/Infrastructure/`) when the test
  needs to control what the bus does — echo frames, bus state, whether a transmit is accepted.
  `ControllableBus.DeferredEchoCapable(...)` parks each TX echo in a `DeferredEchoQueue` instead
  of raising it inside `Transmit`, which is the only way to have two sends pending at once: a
  synchronous echo re-enters `CanBusService`'s pending-send lock on the transmitting thread, so
  the pending list never holds more than that thread's own entry. Reach for it whenever the
  behaviour under test is about how several in-flight sends relate to each other.
- **Do not test through an adapter's internals.** If a test needs reflection into another
  package's private state, it is testing that package, not ours; drive the scenario through the
  double instead.
- **Cite the requirement.** Tests reference `FR-RAW-*` IDs from
  [the SRS](https://github.com/dborgards/CanKit.Pro/blob/main/docs/requirements/SRS-CanKit.Pro.md) so a reader can tell intended behaviour from
  incidental behaviour. Keep that up.

Run a single class while iterating:

```bash
dotnet test CanKit.Pro.sln --filter "FullyQualifiedName~TxConfirmTests"
```

### J1939 on Linux

Run the [SocketCAN interoperability tests](https://github.com/dborgards/CanKit.Pro/blob/main/tools/CanKit.Pro.J1939Interop/README.md)
separately to check address claiming, discovery and transport against the Linux J1939
stack. They use a dedicated `vcan` interface and require no physical adapter.

### The `net48` leg

The libraries ship `netstandard2.0` as well as `net10.0`, so the suite multi-targets
`net10.0;net48` — `net48` consumes the `netstandard2.0` assets, which is the only way that build
is ever executed rather than merely compiled (SRS NFR-004). The extra target framework is added
only when the build runs **on Windows**, because nothing else can host it; on Linux and macOS
`dotnet test` runs `net10.0` alone and the Windows CI job covers the rest.

A test that genuinely cannot run on .NET Framework belongs behind `#if NET`, not outside the
suite. To compile-check the `net48` leg without a Windows machine:

```bash
dotnet build tests/CanKit.Pro.Tests -f net48 -p:CanKitProTestNetFrameworkLeg=true
```

## Public API

These are published libraries, so the public surface is a promise:

- XML documentation on every public type and member. Write them in English.
  Those comments are published verbatim: `eng/build-api-docs.sh` turns them into the
  [API reference](https://www.cankit.pro/api/) on every website build, so what you
  write there is what readers see, and the `FR-…`/`ADR-…` ids you cite become links into the SRS
  and the arc42 document.
- Prefer adding an overload to changing a signature. If a break is genuinely right, mark it `!`
  and write the migration into the footer.
- New public types need a matching section in the package's `README.md`, which ships inside
  the `.nupkg` and is what people actually read on nuget.org.

## Comments: the why, not the history

A comment is read as current, so it goes stale silently when it describes how the code got there.

- Say what the code does and why, in the present tense. Public XML documentation states the
  current contract only: no review-bot names, no review-comment ids, no "the fork" or upstream
  version pins. Consumers read it in IntelliSense and in the API reference, where the history means
  nothing.
- An inline comment may carry one issue or pull-request link (`#123`) as the pointer to its
  history. Do not copy review-comment ids (Bugbot, Codex): the linked pull request already holds
  them, and an id stops resolving when the thread does.
- A decision that spans several files (echo semantics, one clock per component, event delivery) is
  a candidate for an ADR in `docs/decisions/`; the comments then point there.
- Tidy this when you touch a file anyway. It does not justify a sweeping pull request.

## Reporting bugs

Use the issue templates. A reproduction on `virtual://` endpoints is worth a great deal: it can go
into the test suite as-is, which usually means the fix ships in the next release rather than the
one after.

## License

Contributions are accepted under the [MIT License](https://github.com/dborgards/CanKit.Pro/blob/main/LICENSE). There is no CLA — opening a pull
request licenses your contribution under the repository's license. See
[docs/licensing.md](https://github.com/dborgards/CanKit.Pro/blob/main/docs/licensing.md).
