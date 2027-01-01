# Release process

One version for every package the repository publishes, computed from the commit history. Nobody edits a version
number, and nobody decides by hand what the next one is.

```
 conventional commits on main
            │
            ▼
   the `verify` job ──── asks the commit analyser for X.Y.Z
   (no credentials)  └── builds, tests and packs at that version ──┐
            │                                                      │
            ▼                                                  .nupkg
   semantic-release ─── writes CHANGELOG.md, commits it to main    │
   (.releaserc.json)  ── tags vX.Y.Z                               │
   (the only job with ── pushes the packages it was handed ◄───────┘
    publishing rights)   and opens the GitHub Release ─► nuget.org

 every other build
            │
            ▼
      GitVersion ─── derives an ordered prerelease version from tags + branch
   (GitVersion.yml)   e.g. 1.4.0-pr.17.3, so CI artifacts are identifiable
```

## The two tools, and why both

They answer different questions, and neither can answer the other's.

**semantic-release** answers *"what should the next release be, and what changed?"* It reads the
Conventional Commits since the last tag: a `fix` bumps the patch, a `feat` the minor, a `!` or
`BREAKING CHANGE:` footer the major. It then writes the changelog, creates the tag, publishes the
GitHub Release and pushes the packages. It only runs on `main`.

!!! note "Since 1.3.0, a breaking change bumps the major"

    `.releaserc.json` maps `breaking` to **major** again. Until 1.3.0 it mapped to minor, so that the API
    corrections before that release could not publish 2.0.0 by accident; how that came about is in
    [Versioning](decisions/0001-versioning-and-api-stability.md).
    `eng/verify-release-config.mjs` fails the build if the mapping is anything but major now that
    1.3.0 is in the changelog.

**GitVersion** answers *"what version is this commit?"* — for builds that are not releases. A
pull-request build or a CI artifact from `main` between releases gets a real, ordered SemVer
derived from the tags semantic-release already wrote, instead of `0.0.0` or a hand-maintained
placeholder.

They meet at the tag: semantic-release writes `vX.Y.Z`, GitVersion reads it back.

### GitVersion runs in the pipeline, not in the build

The obvious wiring — `GitVersion.MsBuild` as a `GlobalPackageReference`, so every project is
versioned automatically — was tried first and removed. It runs the tool once per project *and*
target framework, it makes `dotnet build` depend on git history it has no reason to need, and,
decisively, it turns "I cannot determine a version" into a failed compile. This repository hit
exactly that on its first CI run: with a single branch, no `main` and no tags, GitVersion
classified the branch as orphaned and aborted every project with
`No base versions determined on the current branch`. Neither `next-version` nor the `Fallback`
strategy changes that.

So the `version` job runs GitVersion once, and every other job is handed the result:

```yaml
- run: dotnet build CanKit.Pro.sln -c Release -p:Version=${{ needs.version.outputs.semver }}
```

That job is allowed to fail. If GitVersion cannot name the build, CI logs a warning and falls back
to `0.0.0-unversioned.<run number>` — an unnameable build is still worth compiling and testing.
Release versions never travel this path: semantic-release computes those itself.

Nothing in the build computes a version. `Directory.Build.props` only sets `VersionPrefix` as the
last-resort fallback for a plain `dotnet build` with no `-p:Version=`.

To see what GitVersion makes of your working copy:

```bash
dotnet tool restore
dotnet gitversion
```

## Which packages the release publishes

The shipping projects live under `src/`. Each has a tracked public API and is included in package, symbol and SBOM verification.

| Package | Layer | Ships |
| --- | --- | --- |
| `CanKit.Pro.Actor` | L2 — single-threaded protocol actor | yes |
| `CanKit.Pro.Addressing` | L2 — CAN-ID addressing and filters | yes |
| `CanKit.Pro.RawCan` | L2 — raw-CAN demultiplex and TX confirmation | yes |
| `CanKit.Pro.Reliability` | L2 — deadlines, retries, bus-state monitoring | yes |
| `CanKit.Pro.IsoTp` | L3 — ISO 15765-2 | yes |
| `CanKit.Pro.J1939Tp` | L3 — SAE J1939-21 transport | yes |
| `CanKit.Pro.CANopen` | L4 — CiA 301 | yes |
| `CanKit.Pro.CANopen.Generator` | Compiler — CANopen EDS/DCF source generator | yes |
| `CanKit.Pro.CANopen.Cia401` | L4 — Generic digital and analog I/O | yes |
| `CanKit.Pro.CANopen.Cia402` | L4 — Drives and motion control | yes |
| `CanKit.Pro.CANopen.Cia404` | L4 — Measuring devices and closed-loop controllers | yes |
| `CanKit.Pro.CANopen.Cia406` | L4 — Encoders | yes |
| `CanKit.Pro.CANopen.Cia408` | L4 — Proportional valves and hydrostatic transmissions | yes |
| `CanKit.Pro.J1939` | L4 — J1939 node and address claim | yes |
| `CanKit.Pro.J1939.Diagnostics` | L4 — J1939-73 diagnostic reports | yes |
| `CanKit.Pro.J1939.Generator` | Compiler — J1939 DBC source generator | yes |
| `CanKit.Pro.Uds` | L4 — ISO 14229-1 | yes |

`dotnet pack CanKit.Pro.sln` packs whichever projects don't set `IsPackable=false`, without
needing a list of project names anywhere, which means the CI pack job and the release
workflow's `verify` job cannot drift apart — they run the same command over the same
solution. The CI `pack` job prints `ls -l artifacts/nuget`, so a project that silently
becomes packable shows up as a new file in that listing on the pull request that did it.

`CanKit.Pro.Vendor`, the generic extension framework for a customer's confidential private
protocol, used to be the tenth project and stayed unpublished for a different reason: not
API-immaturity but confidentiality. It has since moved out of this public repository entirely
into a separate, internal-only one.

## What a release run does

`.github/workflows/release.yml` is **started by hand**, from the Actions tab: *Release → Run
workflow*. It has no push trigger. The *dry run* input defaults to **checked**, so the safe thing
is also the default — an accidental run analyses the commits and prints what it would do without
tagging or publishing anything. Uncheck it to release for real.

1. Checkout with `fetch-depth: 0` — semantic-release needs the full history to find the last
   tag and the commits since it. No credential is persisted into `.git/config`; see
   [Credentials](#credentials).
2. Resolve the next version, then **build, test and pack** in `verify`. That job has no OIDC
   grant and none of the publishing secrets: a bare `dotnet pack` restores and builds, so it
   cannot run in the job that holds `id-token: write`. This is the gate — nothing is tagged
   or published if the tests fail on this exact commit.
   The same job generates and verifies one CycloneDX SBOM per package from the packages it just packed
   ([Supply chain](supply-chain.md)); they travel to `release` as an artifact next to the packages.
3. `NuGet/login` exchanges the run's OIDC token for a NuGet API key valid for one hour.
4. `npx semantic-release`, which runs the steps below in this order. Its GitHub Release carries the
   SBOMs next to the `.nupkg` files.
5. A separate `attest` job — after the release, with no publishing credential — signs a build-provenance
   attestation and an SBOM attestation for each package. If it fails, re-run the failed job; it needs
   nothing but the retained artifacts.

### The order the steps actually run in, and why it matters

Each plugin runs in the order it appears in `.releaserc.json`, within each lifecycle step:

```
analyze        →  nothing to release? stop here
verifyRelease  →  re-check the release configuration for the version about to go out  (exec)
prepare        →  CHANGELOG.md regenerated                     (@semantic-release/changelog)
               →  verify the packages `verify` packed     (@semantic-release/exec, prepareCmd)
               →  verify their SBOMs against the packages (same prepareCmd)
               →  changelog committed and PUSHED to main       (@semantic-release/git)
   ↓
  TAG          →  vX.Y.Z created and pushed                    (semantic-release core)
   ↓
publish        →  dotnet nuget push … --skip-duplicate         (@semantic-release/exec, publishCmd)
               →  GitHub Release with the .nupkg and SBOMs attached  (@semantic-release/github)
   ↓
baseline job   →  wait for every released package to be listed and downloadable on nuget.org
               →  package-validation baseline set to X.Y.Z, committed and pushed [skip ci]
```

Two boundaries matter here.

**Packing happens in `verify`, before any credential exists.** A packing failure therefore
aborts the run having changed nothing on the remote: no tag, no commit, nothing published.

What `prepare` does instead is re-check the artifact it was handed: `eng/verify-packages.py` runs
against the downloaded `.nupkg` files with the version about to be tagged, and fails unless all
expected packages are there, each carries a README, a license expression and a `.snupkg`, and every one of
them is stamped at exactly that version. It is the same script the CI pack job runs, so a package
that would be rejected on a pull request is rejected here too — this time with a version to check
against.

**The package-validation baseline moves only after all released packages are restorable.**
The separate `advance package validation baseline` job waits up to five minutes for every
`.nupkg` in the release batch to be listed and downloadable from nuget.org. A successful
`dotnet nuget push` alone does not establish that (#642). After the check passes,
`eng/set-package-validation-baseline.py` updates `PackageValidationBaselineVersion` in
`src/Directory.Build.props` and pushes a `chore(release): point package validation at X.Y.Z
[skip ci]` commit using the release token. It checks the current `main` value, so rerunning an
older release job cannot move the baseline backwards. The push is not forced; if `main`
changes between checkout and push, rerun the job from a fresh checkout.

If this non-blocking job times out or fails, inspect its logs and rerun **only that job**
from the original Release run while its artifacts are retained. The GitHub Release and
attestations do not depend on it. Keeping the last known baseline also lets Docs and other
consumers of `main` restore while the new packages are still being indexed. If the GitHub
Release itself fails after the NuGet push, this job does not run; use Option A below.

**The tag is created after `prepare` and before `publish`.** So a failed `dotnet nuget push`
leaves behind:

- the `chore(release): X.Y.Z [skip ci]` commit on `main`,
- the `vX.Y.Z` tag,
- **possibly some packages on nuget.org**, and no GitHub Release.

That third point is the awkward one: `dotnet nuget push` walks the `.nupkg` files one at a time
and is not atomic, so a failure part-way through can leave a subset of the packages
published at that version. Check which package IDs actually landed before choosing a recovery
route.

And because the next run computes the version from the newest tag, it moves on to the version
after that one. The failed release is skipped rather than retried. [Recovering a half-finished
release](#recovering-a-half-finished-release) is the way out.

The `[skip ci]` marker on the changelog commit suppresses every push-triggered workflow, so the
website (`.github/workflows/docs.yml`) additionally listens for the Release workflow's completion
and rebuilds right after a successful release. Without that, the changelog page would lag until
the next unrelated documentation change.

## Package validation

Every `dotnet pack` compares the public surface of each existing package, per target
framework, with the last release on nuget.org — `PackageValidationBaselineVersion` in
`src/Directory.Build.props`, set by the release that published it, after the publish (above). The
API approval tests
show *that* the surface changed; this says whether the change is additive or breaking, and fails
the pack on the pull request that introduces a break rather than after the release that shipped
it (#257).

A new profile package has no earlier release to compare with. It runs cross-target validation on its first pack and joins the common baseline after publication.

A pack at version 0.0.0 — a plain `dotnet pack` on a developer machine, or CI's
`0.0.0-unversioned.<run>` fallback for a ref GitVersion could not name — has the assembly-version
comparison (CP0003) switched off, since it would fail on the number rather than on the API; the
API comparison is not. Every real version is at or above the baseline, so there both run.

A breaking change is a major release (`!` and a `BREAKING CHANGE:` footer in the commit, see
`CONTRIBUTING.md`), and until that release is out the comparison with the previous one will keep
failing on it. The way through is ApiCompat's own: rebuild once with
`-p:ApiCompatGenerateSuppressionFile=true`, which writes a `CompatibilitySuppressions.xml` next to
the project naming each break, and commit it with the change so the review sees the list. Once
the major is published the baseline moves past the break and the suppression file is deleted.

## Recovering a half-finished release

There is no manual *versioning* — the version always comes from the commit history, and a
hand-picked number is one nothing in the history explains. But a release that stopped between the
tag and nuget.org has to be finished or undone by hand, because no rerun will do it.

First establish what actually landed: does the `vX.Y.Z` tag exist, is the `chore(release)` commit
on `main`, are the packages on nuget.org, is there a GitHub Release?

**Option A — finish the release from the artifact the failed run already built.** Right when the
packages are the only thing missing and the version is sound.

Take the `nuget-packages` artifact from the failed run (Actions → the run → Artifacts). Those are
the exact files the `verify` job packed and `prepareCmd` checked; pushing them is finishing the
release that stopped, not assembling a new one.

```bash
# download and unzip nuget-packages from the failed run into artifacts/nuget, then:
dotnet nuget push "artifacts/nuget/*.nupkg" \
  --source https://api.nuget.org/v3/index.json --api-key "$KEY" --skip-duplicate
```

`--skip-duplicate` makes this safe to repeat when some packages made it and others did not. The
API key comes from a fresh `NuGet/login` run or a temporary key from nuget.org. Afterwards, create
the GitHub Release for the tag by hand and attach the `.nupkg` files, and move the package-validation
baseline to the version that is now published, which the failed run did not get to:

```bash
python3 eng/wait-for-nuget-packages.py X.Y.Z artifacts/nuget && \
  python3 eng/set-package-validation-baseline.py X.Y.Z   # edits src/Directory.Build.props
# commit as "chore(release): point package validation at X.Y.Z [skip ci]" and get it onto main
```

Until that commit is on `main`, every pack compares against the release before this one, which
is a weaker check, not a broken one.

**Repacking from the tag is the fallback, and it is not equivalent.** Use it only if the artifact
has expired or is otherwise gone:

```bash
git fetch --tags && git checkout vX.Y.Z
dotnet pack CanKit.Pro.sln --configuration Release -p:Version=X.Y.Z --output artifacts/nuget
```

The tag points at semantic-release's changelog commit, which is *not* the commit `verify` built
from — and `PublishRepositoryUrl` embeds the repository revision in the package. So a repack
produces packages that differ from the ones that were checked, and if part of the batch already
reached nuget.org, the published version ends up assembled from two different builds. Prefer the
artifact; if you repack anyway, say so in the GitHub Release.

**Option B — undo it and release again.** Right when the version is wrong, or the packages that
landed have to be abandoned. Delete the tag, then revert the release commit through a pull
request:

```bash
git push origin :refs/tags/vX.Y.Z          # remote tag
git tag -d vX.Y.Z                          # local tag

git switch -c revert/release-X.Y.Z origin/main
git revert <sha of the chore(release) commit>
git push -u origin revert/release-X.Y.Z    # then open and merge the pull request
```

The revert has to reach `origin/main` before the next run: the workflow builds from the remote
branch, so a revert sitting in a local clone changes nothing. And it goes through a pull request
because `main` is protected — the same ruleset that made `RELEASE_TOKEN` necessary in the first
place. Revert rather than force-push: rewriting `main` costs more than a commit that says what
happened.

semantic-release will then compute the same version again from the same commits — the changelog
entry it regenerates supersedes the reverted one. Packages already pushed at that version stay
published; `--skip-duplicate` lets the rerun past them, but they will not be rebuilt, so use
Option A instead if their content matters. The baseline commit, if the failed run got that far,
can stay: the rerun finds the baseline already at that version and commits nothing.

Note what Option B is *not* for: a failure in the build or the test step. Those run before
semantic-release is invoked, so nothing has been tagged, committed or published. Fix the failure
and start the workflow again — there is nothing to undo.

Do **not** delete a version from nuget.org to "try again": nuget.org does not allow it, and
unlisting leaves the version number consumed either way.

## Credentials

Two, and they do different jobs.

**nuget.org — no stored key.** The release job requests an OIDC token from GitHub and exchanges
it through `NuGet/login` for an API key that is valid for one hour (Trusted Publishing). Nothing
long-lived is stored in the repository. This needs `id-token: write` on the workflow, and the
nuget.org account name in the `NUGET_USER` secret. The trust relationship itself is configured on
nuget.org, under the account's *Trusted Publishing* settings, and names this repository and
workflow.

**`main` — `RELEASE_TOKEN`.** A fine-grained PAT (Contents: read and write, scoped to this
repository) from an account covered by the active `main` ruleset's bypass. The committed
`.github/rulesets/main.json` export configures `RepositoryRole` id `2` (Maintain), not an
owner-specific bypass. Check the token identity against the active ruleset before a release;
the default `GITHUB_TOKEN` is not covered and cannot push through the pull-request requirement.
`@semantic-release/git` needs the push for the changelog commit, and `@semantic-release/github`
uses the same token to create the Release.

The PAT is passed **only** in the `env:` of the release step. The checkout runs with
`persist-credentials: false`, so it never reaches `.git/config` while `npm ci` executes
third-party code. Restore, build, test and pack run in `verify`, which has neither the PAT
nor `id-token: write`. The release job's own `GITHUB_TOKEN` is restricted to `contents: read`
plus `id-token: write`.

Both secrets live in the `release` environment, not at repository level. The environment's
deployment branch policy allows `main` only, so a workflow run on any other branch, including
a pull request, cannot read them. `release` and `attest` are the only jobs that use the
environment, and the only ones with `id-token: write`.

A PAT expires. When a release run fails at the push or the Release step with a 403, check that
first.

### Setup, once

- **The `release` environment** (Settings → Environments), deployment branches limited to
  `main`, with **`NUGET_USER`** and **`RELEASE_TOKEN`** as environment secrets.
- **Trusted Publishing** configured on nuget.org for this repository and `release.yml`. The
  policy's optional *Environment* field can be set to `release`; set it only after the workflow
  uses the environment, never before.
- **The ruleset on `main`** must let the `RELEASE_TOKEN` identity push. The exported ruleset
  uses the Maintain-role bypass (`RepositoryRole` id `2`); this is not an owner-specific or
  `github-actions[bot]` bypass. The PAT identity is what pushes.

Historical note: the first release landed on `1.0.0` because semantic-release starts there when
it finds no tag, and the `v0.1.0` seed tag this document used to recommend was never pushed. See
[Versioning](decisions/0001-versioning-and-api-stability.md) for what was decided about that.

## Dry runs

From the Actions tab: **Release → Run workflow**, leaving *dry run* checked. It resolves the
version, builds, tests and packs, and prints the release notes it would write — without tagging,
publishing, or requesting a NuGet credential.

!!! note "A dry run has something to say only when a release is pending"

    The version is resolved from the commits since the last tag. If none of them releases (`docs:`,
    `test:`, `chore:`, `ci:`, `refactor:`, `style:`), a dry run resolves no version and reports that there
    is nothing to release. Build and test still run, but the Pack and Upload steps are skipped, because
    they need a version: such a dry run does not exercise package creation. It resolves a version once a
    commit of a releasing type has landed: `feat`, `fix`, `perf`, `revert`, `build(deps)`, or any breaking
    commit.

Locally, the same analysis without a token, and without the workflow's gates. The release tooling
needs Node 26.13 or later: semantic-release 26 refuses an older one and says so, and the workflows
run Node 26.

```bash
npm ci
npx semantic-release --dry-run --no-ci
```

`eng/next-release-version.mjs` is the narrower version of that, and the one the workflow uses: it
loads only the commit analyser, so it needs no token and touches no remote. Run it to see the
version a release would pick, on any branch:

```bash
node eng/next-release-version.mjs   # prints nothing when there is no release to make
```

CI also runs `node eng/verify-release-config.mjs` on every pull request. It resolves every plugin
and preset, checks the dependency commit release rules, and invokes the configured notes
generator on synthetic commits. Visible types, hidden types and breaking changes (both `!` and
the footer, including on a hidden type) must actually render correctly. Thus a preset that
resolves but cannot run with the installed writer fails before merge; the preset-10/writer-8
combination from #14 is one such case. The release tooling now uses semantic-release 26 with
conventional-changelog-conventionalcommits 10, and the preset types use `effect` instead of `hidden`.

This is not a full dry run. The check needs no token and invokes no authenticated API, push,
tag, prepare, publish or success hooks. The full release dry run above remains necessary to
exercise the authenticated integration.

## Changing the CanKit version

`eng/Dependencies.props` holds the single knob:

```xml
<CanKitVersion>0.5.6</CanKitVersion>
```

It sets the `PackageReference` version for `CanKit.Abstractions` (what the libraries build
against, and what ends up as the dependency floor in the `.nupkg`) and for `CanKit.Core` /
`CanKit.Adapter.Virtual` (tests and samples). Bump it, let CI run, and commit as
`build(deps): move to CanKit 0.5.7` — a `patch` release, so consumers get a package whose
dependency metadata matches what was actually tested.

## Manual release

There is no manual *versioning*, on purpose. The version comes from the commit history; a
hand-picked one is a number nothing explains, and the next automated run will disagree with it.
If a release will not start, fix the workflow rather than packing from a laptop.

That is not the same as having no way out of a release that stopped half-way. A tag that exists
with no packages behind it cannot be fixed by rerunning anything —
[Recovering a half-finished release](#recovering-a-half-finished-release) is the documented path,
and the version there is read from the tag rather than chosen.
