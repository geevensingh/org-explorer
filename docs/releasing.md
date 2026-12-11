# Product releases

By default, `release.yml` publishes automatically only after an **authoritative passing
`Main validation` run on `main`** in `geevensingh/org-explorer`: either directly via
`workflow_run` strictly filtered to `github.event.workflow_run.event == 'workflow_run'`
on `main` (so human `diagnostic-manual` and `queue-status` dispatches on `main` never
invoke `Product release`), or via the trusted `main` 2-hourly `schedule`
pending-qualification sweep and renewal check
(`17 1,3,5,7,9,11,13,15,17,19,21,23 * * *`) that discovers durable `ci-health-data`
`main-qualification` records strictly ahead of the last published product release
(including queued `main-push` `queue-drain` completions where `GITHUB_TOKEN`-initiated
dispatches do not fire `workflow_run`). **Automatic product release never triggers from
lower-tier `ci.yml` alone, and `release.yml` runs zero scale or performance suites
itself.**

When the repository owner explicitly chooses to publish a `main` commit from a passing
lower-tier `Continuous integration` (`ci.yml`) run without waiting on `Main validation`,
`release.yml` also provides an optional, non-default **`workflow_dispatch`** entry
strictly restricted to `geevensingh/org-explorer` `refs/heads/main`:

```powershell
gh workflow run release.yml --repo geevensingh/org-explorer --ref main `
  -f ci_run_id=PASSING_MAIN_PUSH_CI_RUN_ID `
  -f ci_run_attempt=1
# Optional: -f candidate=FULL_40_CHARACTER_MAIN_SHA (blank resolves to the CI run's head_sha; if supplied, must match)
```

Before planning or publication on `workflow_dispatch`, `eng\Invoke-Release.ps1` and
`eng\ReleaseGates.ps1` (`Assert-ManualReleaseDispatchRun` +
`Assert-ReleaseManualCiQualification`) authenticate:

- The executing `release.yml` run (`GITHUB_RUN_ID`) as a real `workflow_dispatch` run on
  `refs/heads/main` in `geevensingh/org-explorer`.
- The exact `ci_run_id` / `ci_run_attempt` via `Assert-TrustedCi` (`ci.yml`,
  `event == 'push'`, `head_branch == 'main'`, `head_repository == 'geevensingh/org-explorer'`,
  `status == 'completed'`, `conclusion == 'success'`, all six required lower-tier workers
  plus `CI` gate passing, compatible with retry-composed `ci-two-tier-v2` runs), while
  rejecting PR, fork, manual, incomplete, or failed CI runs and any `candidate` mismatch.
- First-parent mainline ancestry and anti-rollback ordering against the last published
  release (already-published/superseded commits are a `plan` no-op and refused in
  `publish`; off-mainline commits and rollbacks are always rejected), product-impact
  classification, packaging, trust checks, owner signing, SHA256 asset verification, and
  `BeforePromotion` live re-authentication of the CI run, baseline, and mainline order.
- Honest provenance: `release-provenance.json` records `kind=product-release` and an
  explicit `manualCiDispatch` block (`source=manual-ci-dispatch`,
  `authority=owner-manual-ci-dispatch`, `mainValidationRun=false`, exact `ciRunId` /
  `ciRunAttempt` and `releaseRunId` / `releaseRunAttempt`) rather than fabricating a
  `main-qualification-v1` record, and the GitHub Release body states owner-dispatched
  trusted `main` CI provenance instead of claiming `Main validation`. Metadata renewal
  (`renewal-plan` / `renew-metadata`) stays strictly `schedule`-only and never executes
  on `workflow_dispatch`.

On the automatic `workflow_run` / `schedule` paths, `eng\ReleaseGates.ps1`
(`Assert-ReleaseUpstreamQualification`) authenticates:

- The live completed passing `Main validation` run/attempt and jobs on `main`
  (`.github/workflows/main-validation.yml`).
- The unique durable `main-qualification` record on `ci-health-data`
  (`qualifications/<revision>/<runId>/<runAttempt>.json`), its pinned `performance-cohort`,
  `timing-plan`, `timing-decision`, `timing-bootstrap`, and (for queued drains) durable
  `main-push` queue claim and original `workflow_run` enqueue.
- The candidate's authenticated `ci-two-tier-v2` lower-tier CI run on `main` (all six
  required workers plus `CI` aggregate, supporting valid failed-job-only retry composition
  while keeping reused lower-tier workers separate from cohort samples).
- The exact once-per-validation `Higher-tier graph correctness` pass and complete
  3-sample (or policy-extended 5-sample) non-UI and isolated rich WPF cohort verdict.

Workflow-level green status alone, candidate-supplied unauthenticated JSON, PRs, forks,
nightly `schedule` runs, diagnostic manual runs, legacy `non-ui-cohorts.yml` /
`scale-verification.yml` runs, and stale/mismatched/currently failing upstream runs cannot
authorize production publication. Deferred queued `workflow_run` waiters on `main`
(`collect=false`) cleanly emit `publish=false` (`authorized=false`) in `plan` without
falsely authorizing release, while `publish` and `Assert-ReleaseUpstreamQualification`
fail closed on every non-authoritative run.
Ordinary lower-tier CI still runs for every PR/`main` commit, and `Main validation` keeps
every `main` commit in scope, including repository documentation and tests.

A source-qualified `ci-two-tier-v2` (and retained historical `ci-retry-v1`) trusted-`main`
CI success may compose workers from different producer attempts of that same run and exact
candidate. Lower-tier eligibility comes from authenticated successful effective jobs and
the bound `ci-selection-attempt-<consumingAttempt>` artifact verified by `Main validation`,
never a standalone selection report or compact timing-history summary. See
[retry selection and recovery](testing/ci-and-artifacts.md#retry-receipts-and-selection-reports).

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

Classification includes `src`, assets/schemas, runtime dependencies and locks,
SDK/NuGet/MSBuild inputs, the pinned packager and production release scripts/
workflow. It also reads linked shipped resources from the source projects at
**both** comparison endpoints: Markdown copied into the app counts, as does a
removed shipped resource. Unknown inputs conservatively count as product.
Simple project-property and output-copy resource paths are included; unsupported
dynamic MSBuild resource expressions fail planning instead of silently excluding
their shipped effects. Adding a bump-bearing Release intent (`minor`,
`breaking`, or `major`) under `eng/release-intents/` also authorizes
publication even without other product-file changes, allowing milestone-only
graduations (such as `1.0.0`) or explicitly agreed minor milestones. Adding a
`compatible-contract` intent alone or deleting/pruning already-released intent
files does not trigger a release.
Repository-only docs, tests, skills and unrelated test tooling normally do not.
Mixed changes count. A failed product attempt followed by a docs-only commit
still includes that pending product effect and gets a new attempt.

The Actions run's job summary explains the planning decision, with links to the
last published app, candidate source, and authenticated upstream `Main validation`
qualification, plus the changed files. **No release published - expected no-op**
means upstream `Main validation` qualification succeeded for this candidate while
the current app release remains unchanged; product packaging and publication were
intentionally skipped (this never implies that validation was skipped). **No release
published - non-publishing Main validation run** means a diagnostic, `queue-status`,
or queued non-collecting `Main validation` run completed without authorizing release.
**Release planned - publication pending** means product changes were detected and
upstream qualification is authenticated, but does not claim that packaging or
publication succeeded; inspect the `publish` job for its outcome.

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

Core contract tests verify live source and packaging files match
`eng/compatibility-contracts.json`. PR CI and `Get-ReleasePlan` diff the
manifest against the comparison baseline and fail closed if any tracked contract
ID changed without an added `breaking`, `major`, or `compatible-contract`
Release intent naming that contract ID in `contracts`.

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
covers planning (`plan -> publish`) and scheduled metadata-only renewal
(`renewal-plan -> renew-metadata`). Neither Product Release nor metadata renewal
invokes scale/performance workflows or runners; all higher-tier graph correctness
and 3-5-sample performance/rich-UI cohort verification is owned upstream by unified
`Main validation` (`main-validation.yml`). See the
[canonical commands and cohort contract](testing/scale-verification.md#separate-scale-commands-and-results)
for source-bound `ci-timing-v5` (and retained v2/v3/v4) budgets, 1,000-ms goal /
1,500-ms inclusive rich ceilings, v4/v5 signed disposable-hosted build-housekeeping
disposition, and serious-relative regression blocking.

The independent `lane-health.yml` observer reports release/renewal controller phases
after the source run completes, and `non-ui-cohort-history.yml` observes `Main validation`
runs (plus a periodic `main` schedule sweep) for nonexecution, incomplete attempts, and
stalled-claim/queue recovery. Neither observer
delays publication or rewrites an authoritative release or qualification verdict.

Qualification and publication ordering follow **actual first-parent mainline ancestry**,
never workflow completion timestamps:

- An earlier qualified `main` commit remains eligible to publish while a newer `main`
  commit is still pending in the `Main validation` queue or has failed validation.
- A passing descendant commit on `main` may qualify and ship without requiring an earlier
  failed ancestor commit to be rerun and pass.
- Publication **always refuses to roll back or replace an already-published newer product
  revision**, even if an older validation finishes late.

The publisher checks mainline ancestry, the last successful product baseline, and live
upstream `Main validation` qualification during `plan`, and rechecks exact inventory,
mainline order, baseline, and live upstream qualification immediately before tag/draft
creation and immediately before draft promotion. GitHub does not offer an atomic
compare-main-and-publish API: the last remote check immediately precedes promotion; the
signed payload and tag still pin exact source and bytes if state changes in that network
interval. The serialization applies to this workflow, not an owner concurrently editing
GitHub Releases. Owners must not manually move tags, replace assets or alter latest
during publication.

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
source SHA, trusted CI run/attempt, either authoritative `Main validation`
qualification run/attempt and cohort ID (for automatic releases) or owner-dispatched
`release.yml` run/attempt with `Main validation not run` (for manual CI dispatches),
asset-provenance reference and signing explanation.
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
- `release-provenance.json`, recording `kind=product-release`, exact source, comparison
  baseline, `versionDecision` (previous version, resolved version, resolved bump
  level, contributing Release intent records and rationales, and accounted
  Compatibility contract changes), CI and verification/release run IDs, either durable `upstreamQualification`
  provenance (for automatic `Main validation`-qualified releases, binding the
  `ci-health-data` qualification path/commit/digest, cohort identity/health,
  higher-tier graph selection/job, and lower-tier CI provenance) or explicit
  `manualCiDispatch` provenance (for owner-dispatched `workflow_dispatch` CI releases,
  recording `source=manual-ci-dispatch`, `authority=owner-manual-ci-dispatch`,
  `mainValidationRun=false`, CI run/attempt, and release run/attempt), and actual
  artifact SHA256/lengths.

The three feeds must identify the same full package/version. Legacy SHA1 is
checked for index consistency only; it is never authentication. There is no
unsigned feed fallback or second package selection.

Packaging accepts only normal product inputs. Archive checks reject Workspaces,
exports/configuration JSON, fixture/test assemblies, private-key formats and
debug material; compiled trust must byte-match the committed production public
resource and contain no controlled-effects marker. The private key stays in the
signing process, not a file, build property, artifact, log or package.

Tags and assets are never force-updated. An upload or stale-main failure leaves
an unpublished draft/tag; the next successful main attempt skips reserved tags
while still comparing against the last **published** product. Owners may inspect
and remove obsolete drafts after investigation, but automation does not overwrite
or promote them. A legacy/ambiguous public release without valid provenance
blocks planning and needs owner reconciliation, never an adjacent-commit guess.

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
`release.yml` evaluates renewal **daily at 09:17 UTC** once registered on main.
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
main controller/CI, preceding publication, renewal run ID, and `originalQualification`
provenance (`main-validation` durable `ci-health-data` record or preserved
`historical-pre-cutover-release` verification source).
Product-effect comparisons and generated app versions always use the last actual
app release, not intervening metadata releases.

The same non-cancelling production concurrency group covers product publication
and metadata renewal (`renewal-plan -> renew-metadata`). **Metadata-only renewal
runs zero scale or performance suites.** Instead, it reuses the unchanged
application binaries' durable original qualification:

- **Post-cutover product releases (`upstreamQualification` present):**
  `Assert-RenewalOriginalQualification` verifies the durable `main-qualification`
  record on `ci-health-data` offline (`-OfflineHistoryOnly`), confirming the
  record's commit ancestry, immutable digest, and exact binding to the published
  `release-provenance.json`. Expiry of raw 30-day GitHub Actions artifacts does
  not break renewal of unchanged binaries.
- **Owner-dispatched manual-CI product releases (`manualCiDispatch` present):**
  `Assert-RenewalOriginalQualification` authenticates the original `main`-push
  `ci.yml` run/attempt via `Assert-TrustedCi` and the original passing `release.yml`
  `workflow_dispatch` run/attempt (`plan` + `publish` passing, zero renewal jobs
  executed, without depending on 30-day Actions artifacts), and records
  `source=manual-ci-dispatch` (`relabeledAsMainValidation=false`,
  `mainValidationRun=false`) without relabelling it as `Main validation`.
- **Pre-cutover historical product releases (neither `upstreamQualification` nor
  `manualCiDispatch`, source predating `ci-two-tier-v2`):** renewal authenticates
  the release's actual original `release.yml` verification run and original `ci.yml`
  layout (pinned in `ReleaseGitHub.ps1`) and records
  `source=historical-pre-cutover-release` without relabelling it as a
  `Main validation` run. If that historic proof cannot be authenticated, renewal
  fails closed with an actionable **Migration blocker** instructing the owner to
  ship a new authoritative `Main validation`-qualified product release rather than
  inventing acceptance or running hidden scale tests.
- **Changed binaries:** any change to shipped application binaries requires a new
  authoritative `main`-push `Main validation` qualification and product release,
  never a metadata-only renewal exemption.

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

**Product release rehearsal** (`release-verification.yml`) is a reusable,
non-publishing workflow (`package` job only — zero rehearsal-time scale execution).
It has no separate **Run workflow** button. First run **Main validation**
(`main-validation.yml`) in `diagnostic-manual` mode for your pushed candidate so
it produces a fresh passing diagnostic qualification artifact. Then in Actions,
open **Continuous integration**, select **Run workflow**, choose the candidate
branch, enable `run_release_verification` ("Rehearse a product release with test
keys using matching diagnostic Main validation; never publish"), and provide
`diagnostic_validation_run_id` and `diagnostic_validation_run_attempt`. The option
is **manual-only and defaults to false**. Its jobs and evidence appear inside that
CI run, not as separate runs on the reusable workflow's page.

The equivalent commands, on a pushed candidate branch with the
repository-authorized account, are:

```powershell
# 1. Produce matching diagnostic higher-tier validation proof for the exact candidate:
gh workflow run main-validation.yml --repo geevensingh/org-explorer --ref main -f mode=diagnostic-manual -f target_ref=YOUR_PUSHED_BRANCH

# 2. Rehearse packaging, ephemeral signing, and metadata renewal consuming that diagnostic run:
gh workflow run ci.yml --repo geevensingh/org-explorer --ref YOUR_PUSHED_BRANCH `
  -f run_release_verification=true `
  -f diagnostic_validation_run_id=DIAGNOSTIC_MAIN_VALIDATION_RUN_ID `
  -f diagnostic_validation_run_attempt=1
```

Do not also set `run_scale_verification`: rehearsal consumes the matching
diagnostic `Main validation` run and executes zero scale suites inside
`release-verification.yml`. Check `headSha`, all four required lower-tier CI lanes,
and the `package` rehearsal job. `CI` alone still attests only its four lower-tier
lanes.
The bridge uses no production secrets (`Test-ReleaseCandidate.ps1` fails closed if
`ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8` is present) and has no `contents: write`
permission. It verifies the diagnostic `Main validation` proof via
`Assert-ReleaseRehearsalQualification`, packages real runtime-included fixture
binaries, signs with an in-memory ephemeral key, validates all feeds/manifests and
performs a genuine metadata-only renewal of that exact package with identical
bootstrap bytes and unchanged app version (`-AllowDiagnosticRehearsal`). It verifies
repeat evaluation is a no-op, records `scaleExecutedInRehearsal=false`,
`authoritative=false`, `productionQualified=false`, then rebuilds and checks
production trust isolation. It never installs, downloads a production update, or
publishes. Only named JSON evidence is uploaded; test packages/private material
are not. This is not owner-key provisioning, public release, Windows publisher
trust, Windows 11 client certification or installed lifecycle evidence.

Local non-UI contract checks:

```powershell
.\tests\Release.Tests.ps1
.\tests\Release.Gates.Tests.ps1
.\tests\Release.Publication.Tests.ps1
.\tests\Release.Renewal.Tests.ps1
.\tests\Release.Payload.Tests.ps1
.\tests\Release.Workflow.Tests.ps1
.\tests\Update.TrustLifetime.Tests.ps1
```

Publication-effect tests use controlled fake GitHub responses and bytes, not
real public releases. Actual UI/scale/installer verification remains hosted only.
