# Product releases

*(See [ADR 0006](adr/0006-project-key-update-authentication.md),
[ADR 0009](adr/0009-release-versioning-intents.md), and
[ADR 0010](adr/0010-native-github-actions-ci-and-scale-gates.md).)*

**Product release** (`.github/workflows/release.yml`) runs a single-hop
`plan` -> `scale` -> `publish` pipeline exclusively on `geevensingh/org-explorer`
`refs/heads/main`, serialized by native GitHub Actions concurrency
(`group: org-explorer-production-release`, `cancel-in-progress: false`; ignored
non-qualifying `workflow_run` events isolate into
`org-explorer-production-release-ignored-<run_id>` so they never block real
releases):

1. **Automatic `workflow_run` from `Continuous integration` (`ci.yml`):** fires
   when a `main`-push `ci.yml` run completes with `conclusion == 'success'` on
   `geevensingh/org-explorer`. `plan` (`eng\Invoke-Release.ps1 -Mode Plan`)
   authenticates the triggering `ci.yml` run via `Assert-TrustedCi`, checks
   first-parent mainline ancestry and anti-rollback ordering, calls
   `Resolve-NewestQualifiedMainCandidate` to recover any newer qualified
   first-parent `main` commit coalesced while an earlier release ran, and runs
   deterministic ADR `0009` `Get-ReleasePlan` against the last successfully
   published app release.
2. **Once-daily `schedule` sweep (`17 9 * * *` UTC on `main`):** first runs
   `plan` with `Resolve-NewestQualifiedMainCandidate` to recover any coalesced
   qualified product release ahead of the last published app release; when no
   new product publication occurs (`needs.publish.result != 'success'`),
   `renewal-plan` -> `renew-metadata` evaluates the **14-day** signed manifest
   validity window (renewing at `<= 7` days remaining or after expiry).
3. **Emergency `workflow_dispatch` on `geevensingh/org-explorer` `refs/heads/main`:**
   allows the repository owner to publish a specific passing `main`-push
   `ci.yml` run—optionally bypassing 10,000-Person scale verification for an
   urgent hotfix with explicit `skip_scale: true` and a required single-line
   `hotfix_reason` (<= 500 characters, no control characters):

```powershell
gh workflow run release.yml --repo geevensingh/org-explorer --ref main `
  -f ci_run_id=PASSING_MAIN_PUSH_CI_RUN_ID `
  -f ci_run_attempt=1
# Optional: -f candidate=FULL_40_CHARACTER_MAIN_SHA (blank resolves from CI head_sha; if supplied, must match)
# Emergency hotfix bypass only:
#   -f skip_scale=true -f hotfix_reason="Concise single-line reason"
```

When `plan` emits `publish=true` and `skip_scale != 'true'`, the secret-free
`scale` job invokes reusable `.github/workflows/scale-verification.yml` via
`workflow_call` (`permissions: { contents: read }`, zero signing secrets)
against the exact qualified `candidate` SHA. `publish` (`needs: [plan, scale]`,
`timeout-minutes: 15`, `permissions: { contents: write, actions: read }`) runs
only when `!cancelled() && needs.plan.result == 'success' && needs.plan.outputs.publish == 'true'`
and either `needs.scale.result == 'success'` or
`(needs.plan.outputs.skip_scale == 'true' && needs.scale.result == 'skipped')`
so failed or cancelled scale jobs always fail closed.

Before packaging and again immediately before draft creation and promotion,
`eng\Invoke-Release.ps1` and `eng\ReleaseGates.ps1` authenticate:

- The executing `release.yml` run (`Assert-ReleaseExecutionRun`) on `main` in
  `geevensingh/org-explorer`.
- The exact `main`-push `ci.yml` run/attempt via `Assert-TrustedCi` (single
  current-layout verification requiring all eight required workers plus `CI`:
  `Core and view models`, `Real filesystem persistence`,
  `Release, packaging, and repo contracts`, `Desktop XAML and layout`,
  `Desktop smoke (profile)`, `Desktop smoke (notes-search)`,
  `Desktop smoke (lifecycle-updates)`, `Desktop smoke (responsive)`, and `CI`).
  PR, fork, manual, incomplete, extra/missing-job, or failed CI runs are always
  rejected.
- All four reusable `scale` jobs (`Assert-ReleaseScaleJobs`) completing with
  `success` when `scaleVerified=true`, or all skipped when `skip_scale=true`.
- First-parent mainline ancestry, anti-rollback ordering against the last
  published app release (already-published or superseded candidates exit
  cleanly as a `plan` no-op and fail closed in `publish`), packaging, embedded
  trust verification, owner signing, and uploaded asset SHA-256 verification.
- Honest provenance: `release-provenance.json` records `kind=product-release`,
  `triggerEvent`, exact `ciRunId`/`ciRunAttempt` and
  `verificationRunId`/`verificationRunAttempt`, `scaleVerified` (`true`/`false`),
  and (only when `scaleVerified=false`) `hotfixReason`; the GitHub Release body
  explicitly states either `10,000-Person scale verified` or
  `10,000-Person scale bypassed — scaleVerified: false` with the escaped
  `Hotfix reason`. Metadata renewal (`renewal-plan` / `renew-metadata`) stays
  strictly `schedule`-only and never executes on `workflow_run` or
  `workflow_dispatch`.

Native GitHub Actions **Re-run failed jobs** is permitted on `release.yml`. If
a late `publish` failure on attempt 1 already reserved a `patch` or `minor`
tag pointing at the same candidate SHA, retry attempt `> 1` validates that
reserved tag and advances deterministically to the next unreserved `patch`
version rather than failing on a version mismatch or force-updating the tag.

## What causes a release

The comparison is the exact source SHA in the **last successfully published**
app release's `release-provenance.json`, validated against its immutable
lightweight `v{version}` tag. Failed drafts/prereleases are not comparison
baselines. No releases means an explicit first publication, initially `0.1.0`
from the app project. Subsequent **Release versions** default to incrementing
the last published `patch`, and bump `minor` or `major` when one or more
**Release intent** files are added between the last published source and the
candidate (see [Release versioning and compatibility contracts](#release-versioning-and-compatibility-contracts)).
Already reserved `patch`/`minor` version tags are skipped by incrementing
`patch`, never moved/reused; failed late attempts can therefore leave gaps and
unpublished drafts. An already reserved explicit `targetVersion` tag (such as
`v1.0.0` or `v2.0.0`) fails closed so the owner can inspect the failed milestone
attempt. Component exhaustion (`999999999`) fails for an owner-reviewed policy
change, rather than inventing a fourth component.

Classification (`Test-ProductImpact` in `eng\Release.ps1`) includes `src/`,
`assets/`, `schemas/`, runtime dependencies and locks, SDK/NuGet/MSBuild inputs,
the pinned packager (`eng\Package-Windows.ps1`), production release/renewal
scripts, and `.github/workflows/release.yml`. It also reads linked shipped
resources from `src\*.csproj` at **both** comparison endpoints: Markdown copied
into the app (`docs\INSTALLATION.md`, `docs\update-protocol.md`) counts, as
does a removed shipped resource. Unknown inputs conservatively count as product.
Simple project-property and output-copy resource paths are included; unsupported
dynamic MSBuild resource expressions fail planning instead of silently excluding
their shipped effects. Adding a bump-bearing Release intent (`minor`,
`breaking`, or `major`) under `eng/release-intents/` also authorizes
publication even without other product-file changes, allowing milestone-only
graduations (such as `1.0.0`) or explicitly agreed minor milestones. Adding a
`compatible-contract` intent alone or deleting/pruning already-released intent
files does not trigger a release.
Repository-only docs, tests, skills, and unrelated CI/test tooling do not.
Mixed changes count. A failed product attempt followed by a docs-only commit
still includes that pending product effect and gets a new attempt.

The Actions run's job summary explains the planning decision, with links to the
last published app, candidate source, and authenticated `main`-push CI run,
plus the changed files. **No release published - expected no-op** means trusted
`main` CI succeeded for this candidate while no shipped product inputs changed
(or the candidate is already published/superseded); scale verification, product
packaging, and publication were intentionally skipped.
**Release planned - publication pending** means product changes were detected
and trusted `main` CI is authenticated, but does not claim that scale,
packaging, or publication succeeded; inspect `scale` and `publish` for their
outcomes.

App assembly/package/feed versions are generated together. Import schema,
Workspace format, snapshot/note/favorites interchange, signed-update protocol/
trust/settings, and packaging identity remain independent, deliberate
**Compatibility contracts**; ordinary patch and minor feature releases preserve
them unless explicitly updated under the contract guardrail below. Desktop
updater behavior (`UpdateChecker` / `UpdateInstaller`) remains unchanged: all
strictly newer signed `major.minor.patch` releases follow the same authenticated
update workflow.

### Release versioning and compatibility contracts

*(See [ADR 0009](adr/0009-release-versioning-intents.md) and [agent versioning rubric](agents/versioning.md).)*

The Release version remains a canonical three-part `major.minor.patch` string:

- **Major (`X.0.0`)**: breaking changes to user-owned state or external
  Compatibility contracts once `>= 1.0.0`, or explicit owner-chosen product
  milestones (including `0.x` to `1.0.0` graduation).
- **Minor (`x.Y.0`)**: notable new user-visible capabilities, substantial
  compatible UX/workflow redesigns, explicitly agreed minor milestones, or
  breaking Compatibility contract changes while still on `0.x`.
- **Patch (`x.y.Z`)**: bug fixes, reliability/performance hardening, small UX
  polish, internal refactors, and build/dependency/release-pipeline changes
  affecting shipped bits.

Non-patch bumps and backward-compatible Compatibility contract acknowledgements
are declared through sparse, immutable JSON files added under
`eng/release-intents/<YYYY-MM-DD>-<slug>.json` (`schemaVersion: 1`, ASCII
lowercase kebab-case filenames). Ordinary `patch` PRs add no intent file.
Supported `kind` values:

- `"minor"` — requires `summary` and `rationale`; forbids `targetVersion`.
- `"breaking"` — requires `summary` and `rationale`; bumps `minor` while the
  last published version is `0.x` (forbids `targetVersion`) and bumps `major`
  once `>= 1.0.0` (requires `targetVersion` equal to `nextMajor.0.0`).
- `"major"` — requires `targetVersion` equal to `nextMajor.0.0`, `summary`, and
  `rationale`; always bumps `major` and may also list `contracts`.
- `"compatible-contract"` — requires `contracts` and `rationale`; forbids
  `summary` and `targetVersion`; acknowledges backward-compatible/additive edits
  to tracked Compatibility contracts without bumping or triggering a release.

`Get-ReleasePlan` stays 100% deterministic from Git: it reads only Release
intent files added (`--diff-filter=A`) in `$lastSource..$Candidate`, validates
every intent and contract rule, and applies the highest resolved bump once per
release (`major > minor > patch`, defaulting to `patch`). Merging an approved PR
authorizes automatic publication for `patch`, `minor`, and `major` alike once
qualification passes—there is no post-merge manual release pause. Merged intent
files are immutable (PR CI rejects edits to existing intent files) and may be
pruned in later PRs without triggering a release.

All five Compatibility contract surfaces are recorded in
`eng/compatibility-contracts.json`:

1. Local SQLite Workspace schema (`workspace.sqlite`: `SupportedWorkspaceVersion`,
   SQLite `format_version`).
2. Snapshot, Note, and Favorites interchange formats (`workspace.snapshot`,
   `workspace.note`, `workspace.favorites`).
3. Import batch schema (`import.schema`: `schemaVersion`,
   `schemas/import-v1.schema.json` SHA256 digest).
4. Update protocol, trust root, and local settings (`update.protocol`,
   `update.trust`, `update.settings`, `workspace.settings`).
5. Windows packaging identity (`packaging.identity`: `appId`, `platform`,
   `channel`, `minimumWindowsBuild`).

Release contract tests (`eng\Test-Contracts.ps1` and PR `Assert-ReleasePrGuardrail`)
verify live source and packaging files match `eng/compatibility-contracts.json`.
PR CI and `Get-ReleasePlan` diff the manifest against the comparison baseline
and fail closed if any tracked contract ID changed without an added `breaking`,
`major`, or `compatible-contract` Release intent naming that contract ID in
`contracts`.

## Native application identity

The original C1 Person-reference artwork is `assets\app-icon.xaml`. Regenerate
the committed production ICO with `.\eng\Export-ApplicationIcon.ps1`; optional
`-PreviewDirectory .artifacts\icon-review` exports each frame for inspection.
The 16/20/24-pixel artwork is optically simplified, not a crop of the approved
comparison board. The ICO includes 16, 20, 24, 32, 40, 48, 64, 96, 128 and
256-pixel transparent 32-bit frames.

The app embeds those frames as both its native executable icon and WPF window
resource. `Package-Windows.ps1` gives the same ICO to the pinned Velopack tool
for setup, portable launcher and installed shell identity. The existing artifact
checks decode the ICO, compare real PE resources, inspect packaged `setup.ico`,
and check produced executable product/version metadata. They do not execute setup.
The isolated installed lifecycle additionally checks Desktop/Start shortcuts
and Installed Apps' actual icon targets after install, upgrade and reinstall.
Native icon pixels and existing window captures support hosted review; neither
packaging nor these assertions establishes small-size visual acceptance or
completion of the whole Person workspace refresh.

Branding does not add file associations, change the application ID or grant
publisher/update trust. Preserve the signing warnings and ordinary release gates.

## Publication gates and provenance

One non-cancelling production concurrency group (`org-explorer-production-release`)
covers planning, inline scale verification, product publication
(`plan -> scale -> publish`), and scheduled metadata-only renewal
(`renewal-plan -> renew-metadata`). Every normal product release invokes
single-pass 10,000-Person `scale-verification.yml` inline (secret-free) with
C# hard p95 latency ceilings (`<= 1,000 ms` non-UI SQLite, `<= 1,500 ms` native
WPF; see [scale verification](testing/scale-verification.md#separate-scale-commands-and-results)).
Metadata-only renewal never runs scale suites.

Qualification and publication ordering follow **actual first-parent mainline ancestry**,
never workflow completion timestamps:

- Rapid `main` merges coalesce into the newest qualified first-parent `main`
  commit via `Resolve-NewestQualifiedMainCandidate`, evaluating `Get-ReleasePlan`
  over the accumulated range since the last published app release.
- A passing descendant commit on `main` may qualify and ship without requiring
  an earlier failed ancestor commit to be rerun and pass.
- Publication **always refuses to roll back or replace an already-published newer
  product revision**, even if an older run finishes late.

The publisher checks mainline ancestry, the last successful product baseline,
and live `ci.yml` qualification during `plan`, and rechecks exact inventory,
mainline order, baseline, live `ci.yml`, and `scale` job outcomes immediately
before tag/draft creation and immediately before draft promotion. GitHub does
not offer an atomic compare-main-and-publish API: the last remote check
immediately precedes promotion; the signed payload and tag still pin exact
source and bytes if state changes in that network interval. The serialization
applies to this workflow, not an owner concurrently editing GitHub Releases.
Owners must not manually move tags, replace assets or alter latest during
publication.

For `minor` and `major` releases, app release descriptions open with a concise
**Release highlights** section stating the version transition and resolved bump
level (`minor` or `major`), followed by the `summary` entry from each
contributing bump-bearing Release intent. For `patch` releases (and immediately
below highlights for `minor`/`major` releases), descriptions continue with
**Changes since the last successful release**. They list every first-parent
mainline commit subject, chronologically, from the authenticated last published
app source (exclusive) through the exact authorized candidate (inclusive). Each
entry links to its exact commit; a full comparison link pins both source SHAs.
Failed drafts/prereleases and intervening metadata renewals never replace that
original app baseline. Subjects are not ranked or filtered by keywords or
changed files: an earlier substantial product change remains visible alongside
its follow-up. First-parent history shows squash/merge subjects without
duplicating side-branch WIP commits.

A first product publication explicitly says there is no previous successful app
release and lists the complete mainline history through its candidate, without
inventing a comparison baseline. A separate **Technical provenance** section
retains `Source commit: <subject>` for the exact final candidate, plus the exact
source SHA, trusted `main` CI run/attempt, `Product release` run/attempt with
either `10,000-Person scale verified` or `10,000-Person scale bypassed — scaleVerified: false`
and the escaped `Hotfix reason`, asset-provenance reference, and signing
explanation.
Subjects come from local Git at these exact sources, never the checkout's HEAD,
full commit bodies or fetched PR descriptions. Padded inline code spans keep every
subject's Unicode and Markdown-significant punctuation literal, including embedded
backticks, mentions and emoji syntax. Git's UTF-8 history output is decoded explicitly,
independently of the caller's console code page; console replacement characters or
mojibake are not valid substitutes for the original subject.

Missing or shallow history, a non-ancestor/off-first-parent app baseline, an
empty range, or any empty/control-character subject stops publication explicitly
before any tag or draft is created. The process never manufactures a range or
silently drops an unusable entry. Historical release descriptions and
metadata-renewal descriptions are not changed.

Only a completely uploaded, verified **draft** becomes public/latest. Assets:

- Windows x64 setup, full `.nupkg`, and portable ZIP;
- `releases.win.json`, `assets.win.json`, `RELEASES`;
- unsigned `package-metadata.json` inventory;
- protocol-1 `org-explorer-update.win-x64.json`;
- `release-provenance.json`, recording `kind=product-release`, exact source,
  comparison baseline, `versionDecision` (previous version, resolved version,
  resolved bump level, contributing Release intent records and rationales, and
  accounted Compatibility contract changes), `triggerEvent`, `ciRunId` /
  `ciRunAttempt`, `verificationRunId` / `verificationRunAttempt`,
  `scaleVerified` (and `hotfixReason` when `false`), and actual artifact
  SHA256/lengths.

The three feeds must identify the same full package/version. Legacy SHA1 is
checked for index consistency only; it is never authentication. There is no
unsigned feed fallback or second package selection.

Packaging accepts only normal product inputs. Archive checks reject Workspaces,
exports/configuration JSON, fixture/test assemblies, private-key formats and
debug material; compiled trust must byte-match the committed production public
resource and contain no controlled-effects marker. The private key stays in the
signing process, not a file, build property, artifact, log or package.

Tags and assets are never force-updated. An upload or stale-main failure leaves
an unpublished draft/tag; the next successful main attempt (or a retry attempt
on the same release run) skips reserved `patch`/`minor` tags while still
comparing against the last **published** product. Owners may inspect and remove
obsolete drafts after investigation, but automation does not overwrite or
promote them. A legacy/ambiguous public release without valid provenance blocks
planning and needs owner reconciliation, never an adjacent-commit guess.

## Owner-controlled prerequisites

Before real publication, the owner must:

1. Securely generate and retain the production NIST P-256 key outside repository,
   session and client outputs, using the separately supplied owner-run setup.
   This implementation does not generate/acquire a production key.
2. Set Actions secret **`ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8`** to **base64 DER
   PKCS#8** private-key bytes (not PEM, a certificate or public SPKI).
3. Set public Actions variable **`ORG_EXPLORER_UPDATE_KEY_ID`** to the active,
   case-sensitive embedded public-key ID.
4. Commit the matching **public-only** SPKI configuration in
   `src\OrgExplorer.Desktop\update-trust.json`, reviewed as part of the trusted
   bootstrap. The committed configuration contains the owner's public key; no
   private material is included. The signer derives public
   SPKI from the supplied private key and rejects absent, malformed, wrong-curve,
   unembedded or mismatched configuration before creating public artifacts.
   Adding the owner's public resource needs no signer-code change.
5. Merge the reviewed workflows to main so GitHub registers `workflow_run` and
   the reusable paths; allow Actions read and publication-job contents-write.
   Existing branch protection/required main CI is not bypassed or reconfigured.
6. Enable and monitor the daily metadata-renewal schedule below. Project-key authentication is not
   Windows publisher signing or initial-installer reputation. Never disable
   Windows protections, import a self-signed certificate or acquire a paid
   certificate as a hidden prerequisite.

### Expiry and safe renewal policy

Manifests are valid for **14 days**, within protocol 1's 31-day maximum.
`release.yml` evaluates renewal **once daily at 09:17 UTC** (`17 9 * * *`) on
`main` whenever the scheduled sweep did not just publish a new product release
(`needs.publish.result != 'success'`).
With no published app it does nothing: it cannot invent the first product release.
With more than seven days of authenticated validity remaining it also does
nothing. At seven days or less, including recovery after expiry, it renews
signed metadata without changing the app, Import, Workspace or protocol version.
Repeat evaluation of a successful renewal is a no-op until its next due window.

Renewal creates an immutable `metadata-v{appVersion}-{runId}-{attempt}` release
and lightweight tag pointing at the **original app source**, never current-main
binaries. The new signed payload still says `v{appVersion}` and pins the original
full package's exact versioned URL, filename, length and SHA256. Only issuance,
expiry and a signer already trusted by that original app may change. The original
app tag, package and all published assets remain untouched.

The latest-download bootstrap remains useful: setup, full package, portable ZIP,
all three Velopack indexes and `package-metadata.json` are copied byte-for-byte
from the original `v{appVersion}` release. Only the envelope and
`release-provenance.json` are new. Renewal provenance explicitly links the
original release ID/provenance SHA256, app source/version/tag/CI, current trusted
main controller/CI, preceding publication, renewal run ID, and
`originalQualification` (`source=github-actions-release`).
Product-effect comparisons and generated app versions always use the last actual
app release, not intervening metadata releases.

The same non-cancelling production concurrency group covers product publication
and metadata renewal (`renewal-plan -> renew-metadata`). **Metadata-only renewal
runs zero scale or performance suites.** Instead, `Assert-RenewalOriginalQualification`
in `eng\ReleaseGates.ps1` authenticates the unchanged binaries' original
qualification strictly via the GitHub Actions API using a single current-layout
schema:

- Authenticates the original `main`-push `ci.yml` run/attempt via
  `Assert-TrustedCi` (eight current workers plus `CI`).
- Authenticates the original passing `release.yml` run/attempt (`plan` and
  `publish` succeeded, zero renewal jobs ran, and `Assert-ReleaseScaleJobs`
  confirms all four `scale / ...` jobs succeeded when `scaleVerified=true`, or
  all skipped when `scaleVerified=false` with valid `hotfixReason`).
- Rejects legacy or incomplete provenance (such as retired `upstreamQualification`
  or `manualCiDispatch` schemas) fail-closed, instructing the owner to ship a
  new product release instead of fabricating acceptance or maintaining historical
  renewal branches.
- Any change to shipped application binaries requires a new `main`-push CI +
  `release.yml` product release, never a metadata-only renewal exemption.

When a renewal is due (at seven days or less remaining, or after expiry), the
renewal controller must itself be current `main` with successful required push CI
during both planning and publication; fresh no-op evaluations (> 7 days remaining)
still validate release inventory, GitHub latest, signed manifests, and original
qualification without failing on in-flight or unpassed `main` CI. Original release
tag/provenance, all remote asset lengths/digests, signed original/current metadata,
original qualification, and GitHub latest are revalidated during planning and again
immediately before promotion. Main moving,
a competing product/renewal, unauthenticated qualification, or partial upload
leaves latest unchanged and any draft unpublished. New daily runs/whole-run
attempts allocate distinct metadata tags; no force update, asset replacement or
collision recovery overwrites anything.

The signer is checked against the public resource at the **original app commit**,
not a newer main resource. The downloaded original package's actual embedded
trust must match that source configuration (ignoring JSON formatting/line endings),
with no controlled-effects marker. The selected owner secret must derive a public
SPKI already embedded there. Current-main keys cannot substitute downloaded trust;
an unknown/new active key fails actionably and requires the ordinary bridge/
rebootstrap policy, not automatic rotation.

Monitor schedule failures and signed expiry. GitHub schedules can be delayed or
disabled by repository inactivity/Actions policy; missing keys, unavailable
original provenance/qualification/assets, stale main or failed checks remain visible
failures. If renewal cannot complete before expiry, clients correctly report
unverified availability while local use remains available. Do not extend validity
past 31 days, fabricate a docs-only app version, replace a public manifest in place,
or waive gates to hide that outage.
Old-key bridge/rebootstrap policy remains [unchanged](update-protocol.md#rotation-and-authenticated-automatic-application).

## Safe hosted proof before merge

**Product release rehearsal** (`.github/workflows/release-verification.yml`) is
a standalone, secret-free `workflow_dispatch` workflow that can run on any
pushed branch with zero prerequisite scale run IDs and zero production secrets:

```powershell
gh workflow run release-verification.yml --repo geevensingh/org-explorer --ref YOUR_PUSHED_BRANCH
# Optional: -f candidate=FULL_40_CHARACTER_SHA
```

The workflow runs with `permissions: { contents: read }` (`timeout-minutes: 15`),
executes the seven offline release and trust-lifetime contract suites, and runs
`.\eng\Test-ReleaseCandidate.ps1 -Candidate $candidate`. `Test-ReleaseCandidate.ps1`
fails closed if `ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8` is present in the
environment, packages real runtime-included fixture binaries, signs with an
in-memory ephemeral P-256 key, validates all feeds/manifests, rehearses a
genuine due metadata-only renewal of that exact package (confirming
`-AllowRehearsal` artifacts are rejected by production renewal verification and
that repeat evaluation is an idempotent no-op), rebuilds and verifies production
trust isolation, and verifies complete cleanup of temporary fixture/build
outputs. It never installs, downloads a production update, or publishes. Only
named JSON evidence (`result.json`, `ephemeral-signed-manifest.json`,
`ephemeral-renewal-manifest.json`, `package-metadata.json`) is uploaded for 14
days. This is not owner-key provisioning, public release, Windows publisher
trust, Windows 11 client certification, or installed lifecycle evidence.

Local non-UI contract checks:

```powershell
.\eng\Test-Contracts.ps1
```

Publication-effect tests use controlled fake GitHub responses and bytes, not
real public releases. Actual UI/scale/installer verification remains hosted only.
