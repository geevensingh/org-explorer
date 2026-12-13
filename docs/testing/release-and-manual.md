# Release, nightly and manual verification

[Return to Testing](../testing.md).

For hosted nightly/manual dispatch, workflow registration, exact-candidate pre-publication verification or release contract checks, use this reference. Read [scale selection and results](scale-verification.md) for the complete worker/union contract and [release operations](../releasing.md) for packaging, signing and publication prerequisites.

## Nightly and manual execution

`.github\workflows\main-validation.yml` (**Main validation**) is the single unified
higher-tier workflow for authoritative `main`-push cohorts, the **10:23 UTC nightly**
diagnostic schedule (against current `main` even when unchanged), and direct manual
diagnostic dispatch (`workflow_dispatch`). It executes the moved 10,001-Person
reporting-chain graph test once (`Higher-tier graph correctness`) and the complete
3-5-sample non-UI and isolated rich WPF cohort (`rich-cohort-sample.yml`) with durable
non-superseding queueing on `ci-health-data` (no workflow-level concurrency group).
Nightly and manual runs are strictly diagnostic: they upload verifiable
`diagnostic-validation.json` / `qualification.json` artifacts (`authoritative=false`,
`productionQualified=false`, `referenceEligible=false`) and never gain production
release or canonical main-push reference authority, nor cancel or displace pending
`main` candidates.

Once `main-validation.yml` is registered on the default branch, prefer direct manual
dispatch through `--ref main` so the trusted coordinator enforces atomic CAS queue
admission on `ci-health-data` while candidate worker jobs remain strictly read-only
(`contents: read`):

```powershell
# Diagnostic manual validation for any pushed branch or exact 40-character commit SHA:
gh workflow run main-validation.yml --repo geevensingh/org-explorer --ref main -f mode=diagnostic-manual -f target_ref=YOUR_PUSHED_BRANCH
gh workflow run main-validation.yml --repo geevensingh/org-explorer --ref main -f mode=diagnostic-manual -f revision=FULL_40_CHARACTER_CANDIDATE_SHA

# Inspect durable Main validation queue status (read-only):
gh workflow run main-validation.yml --repo geevensingh/org-explorer --ref main -f mode=queue-status

# Explicitly drain the next queued candidate on main (automatically dispatched on claim release):
gh workflow run main-validation.yml --repo geevensingh/org-explorer --ref main -f mode=queue-drain
```

Do not use GitHub Actions **Re-run failed jobs** after `plan` succeeded on an earlier
attempt: higher-tier cohorts forbid cross-attempt sample composition and require a
same-attempt single-active-cohort plan. Partial reruns skip cohort workers and fail
fast in qualification with `reason=partial-rerun-refused` so original immutable
verdicts stay untouched. For diagnostic runs, use **Re-run all jobs** or dispatch a
fresh `mode=diagnostic-manual` run; for authoritative `main`-push failures, ship a
newer `main` commit (passing descendants publish without forcing a failed ancestor to
pass) or use owner-dispatched manual CI release on `release.yml`.

`.github\workflows\scale-verification.yml` has **no nightly schedule, `workflow_call`,
or automatic trigger**; it remains strictly manual `workflow_dispatch`-only for
explicitly requested specialized diagnostic probes (`cleanup_signing_probe`,
`prefix_only_diagnostic`, and `extended_observation`), failing closed via `probe-guard`
if dispatched with all probe flags false, with duplicated cohort pilots
and `non-ui-cohort-execution.yml` removed.
Before `main-validation.yml` reaches the default branch (or for read-only manual
non-main branch validation), the registered `ci.yml` **manual-only opt-in bridge**
delegates directly to `.github\workflows\main-validation-diagnostic.yml`
(`mode=diagnostic-manual`, `revision=${{ github.sha }}`, strictly read-only with zero
`contents: write` or `actions: write` permissions, serialized on the shared job-level
`org-explorer-diagnostic-bridge` concurrency group, and refusing `refs/heads/main`
dispatches so `main` cannot bypass atomic queue admission):

```powershell
gh workflow run ci.yml --repo geevensingh/org-explorer --ref YOUR_PUSHED_BRANCH -f run_scale_verification=true
gh run list --repo geevensingh/org-explorer --workflow ci.yml --event workflow_dispatch --limit 5
gh run view YOUR_RUN_ID --repo geevensingh/org-explorer --json headSha,status,conclusion,jobs
gh run watch YOUR_RUN_ID --repo geevensingh/org-explorer --exit-status
```

The Boolean defaults to false, requires `workflow_dispatch`, duplicates no suite
commands, emits a verifiable non-publishing `main-validation-qualification-<runId>-<runAttempt>`
artifact consumable by `run_release_verification=true` rehearsal, and never authorizes
production release or canonical `ci-health-data` writes.
The ordinary four lower-tier lanes still run on a bridge dispatch, and their
independent `CI` aggregate attests only to lower-tier CI, never higher-tier cohorts.
Omit the flag for ordinary focused lower-tier CI only.

## Active pre-publication integration

`release.yml` (**Product release**) runs only on `main` inside one
`org-explorer-production-release` concurrency group — never automatically from
lower-tier `ci.yml` alone, never from retired `non-ui-cohorts.yml` or
`scale-verification.yml`, and never from PRs or forks:

1. Direct `workflow_run` completions of `Main validation` on `main` strictly restricted
   to `github.event.workflow_run.event == 'workflow_run'` (so human `diagnostic-manual`
   or `queue-status` dispatches on `main` never trigger `Product release`).
2. A 2-hourly `schedule` pending-qualification sweep and metadata-renewal check
   (`17 1,3,5,7,9,11,13,15,17,19,21,23 * * *`, including 09:17 UTC without duplicate
   cron triggers) on `main` that
   inspects durable `ci-health-data` `main-qualification` records (`authority=trusted-main-push`),
   selects the newest first-parent `main` commit strictly ahead of the last published
   product release (covering queued `main-push` `queue-drain` completions where
   `GITHUB_TOKEN` does not fire `workflow_run`), re-authenticates its live `Main validation`
   and lower-tier CI runs via `Assert-ReleaseUpstreamQualification`, and publishes
   through the exact same `publish` job/gates when product inputs changed.
3. An optional, non-default owner **`workflow_dispatch`** entry restricted to
   `geevensingh/org-explorer` `refs/heads/main` (`ci_run_id`, optional `ci_run_attempt`
   default `'1'`, optional `candidate` SHA matching the CI run `head_sha`) to publish
   directly from an authenticated passing `main`-push `Continuous integration` (`ci.yml`)
   run without waiting on `Main validation`. It authenticates the executing `release.yml`
   run and exact CI run/attempt via `Assert-ManualReleaseDispatchRun`,
   `Assert-ReleaseManualCiQualification`, and `Assert-TrustedCi`, preserves all mainline
   ordering, anti-rollback, product-impact, packaging, trust, signing, SHA256 digest, and
   `BeforePromotion` checks, records explicit `manualCiDispatch` provenance
   (`mainValidationRun=false`) instead of fabricating `main-qualification-v1`, and keeps
   `renewal-plan` / `renew-metadata` `schedule`-only. See [release operations](../releasing.md).

**Product release, scheduled metadata-only renewal, and diagnostic release rehearsal
run zero scale or performance suites themselves.**

Instead of executing scale inside release, `eng\Invoke-Release.ps1` and
`eng\ReleaseGates.ps1` (`Assert-ReleaseUpstreamQualification`) authenticate:

- Live completed passing `Main validation` run/attempt and jobs on `main`.
- Durable authenticated `main-qualification` record on `ci-health-data` (plus durable
  `trusted-main-push` queue claim and original `workflow_run` enqueue for queued
  `queue-drain` completions), matching the candidate's `ci-two-tier-v2` source policies.
- Bound lower-tier `ci-two-tier-v2` CI acceptance (including valid failed-job-only
  retry composition), exact once-per-validation `Higher-tier graph correctness` pass,
  and complete 3-sample (or policy-extended 5-sample) cohort verdict.
- First-parent mainline ancestry and anti-rollback ordering against the last
  successfully published product release.

Deferred non-collecting queued `workflow_run` waiters (`collect=false`) emit
`publish=false` (`authorized=false`) cleanly during `plan` with zero production
authority, while `publish` and `Assert-ReleaseUpstreamQualification` fail closed on
every non-authoritative, missing, forged, stale, mismatched, diagnostic, or currently
failing source.

Scheduled metadata-only renewal (`renewal-plan -> renew-metadata` in `release.yml`,
evaluated on each scheduled main sweep whenever `needs.publish.result != 'success'`,
including after a failed product-release sweep) runs zero scale
suites: `Assert-RenewalOriginalQualification`
validates unchanged product binaries' durable original `main-qualification` offline
from `ci-health-data` (surviving 30-day Actions artifact expiry), authenticates
owner-dispatched manual-CI releases' original `main`-push `ci.yml` and `release.yml`
`workflow_dispatch` runs (`source=manual-ci-dispatch`, `mainValidationRun=false`),
recognizes pre-cutover historical releases' actual original `release.yml` proof without
relabelling them as `Main validation`, and fails closed with an actionable migration
blocker if original proof cannot be authenticated.

Before merge, the registered `ci.yml` default-off `run_release_verification=true`
bridge invokes `release-verification.yml` (`package` job only — zero rehearsal-time
scale execution) and requires `diagnostic_validation_run_id` and
`diagnostic_validation_run_attempt` from a completed passing diagnostic `Main validation`
run for the exact candidate:

```powershell
gh workflow run ci.yml --repo geevensingh/org-explorer --ref YOUR_PUSHED_BRANCH `
  -f run_release_verification=true `
  -f diagnostic_validation_run_id=DIAGNOSTIC_MAIN_VALIDATION_RUN_ID `
  -f diagnostic_validation_run_attempt=1
```

`eng\Test-ReleaseCandidate.ps1` authenticates that diagnostic proof via
`Assert-ReleaseRehearsalQualification` (strictly non-publishing, fresh within 7 days,
exact candidate match, refused by production release), rejects any production signing
secret in the environment, runs genuine ephemeral-key packaging/signing, performs a
genuine metadata-only renewal of that fixture package with `-AllowDiagnosticRehearsal`,
verifies production-trust isolation, and records `scaleExecutedInRehearsal=false`,
`authoritative=false`, `productionQualified=false`. See
[release operations](../releasing.md) for the exact release safeguards and remaining
owner prerequisites.

Standalone higher-tier commands remain available for targeted investigation:

```powershell
.\eng\Run-HigherTierGraph.ps1 -ExpectedRevision FULL_40_CHARACTER_CANDIDATE_SHA -RunId RUN_ID -RunAttempt RUN_ATTEMPT
.\eng\Run-Performance.ps1 -ExpectedRevision FULL_40_CHARACTER_CANDIDATE_SHA
.\eng\Run-UiScale.ps1 -Worker prefix -ExpectedRevision FULL_40_CHARACTER_CANDIDATE_SHA -RunId RUN_ID -RunAttempt RUN_ATTEMPT
.\eng\Run-UiScale.ps1 -Worker tail -PrefixResultsDirectory PREFIX_ARTIFACTS -ExpectedRevision FULL_40_CHARACTER_CANDIDATE_SHA -RunId RUN_ID -RunAttempt RUN_ATTEMPT
.\eng\Assert-UiScaleUnion.ps1 -PrefixDirectory PREFIX_ARTIFACTS -TailDirectory TAIL_ARTIFACTS -ExpectedRevision FULL_40_CHARACTER_CANDIDATE_SHA -RunId RUN_ID -RunAttempt RUN_ATTEMPT
```

The two rich UI invocations belong on separate isolated authorized desktops, not
this shared machine. Expected-revision execution refuses a different SHA, tracked
changes or non-ignored untracked files, and rechecks after assertions.

Core CI runs the non-UI `Release*.Tests.ps1`, `HigherTierGraph.Tests.ps1`,
`MainValidation.Tests.ps1 -CoreSmoke`, and `MainValidationQueue.Tests.ps1 -CoreSmoke`
contracts: real temporary Git history, controlled ephemeral cryptography, durable
`ci-health-data` qualification and queue state, live workflow-graph cutover checks,
archive isolation and fake external GitHub publication effects. They never call a
real publication endpoint, open WPF or run an installer.
Publication descriptions are observed through the real `Publish-Release` draft
body at that fake GitHub boundary. Real Git fixtures cover accumulated mainline
changes, literal Unicode/Markdown subjects, earlier qualified candidates while newer
commits are pending or failed, passing descendants shipping despite failed ancestors,
anti-rollback refusal, and merged work without WIP duplicates. They also cover an
explicit first publication, unchanged technical/renewal descriptions, failed/metadata
publications retaining the original app baseline, and pre-tag refusal of missing,
shallow, non-ancestor, off-first-parent, empty or unusable-subject history.
The core runner-category signer interoperability test invokes the real PowerShell
signer with an ephemeral key and feeds its exact envelope to the real `UpdateChecker`,
checking pinned bytes and mutation rejection without network IO.
Metadata renewal contracts additionally cover due/no-product/no-op evaluation
(requiring passing `main` controller push CI whenever renewal is due while
keeping fresh no-op checks green without skipping integrity or qualification
checks),
offline post-cutover durable `ci-health-data` original qualification reuse, pre-cutover
historical provenance preservation and fail-closed migration blockers, original
source/trust/provenance, copied bootstrap bytes, unchanged app versions, and
stale/failed/concurrent fake GitHub publication.

The trust-verifier lifetime regression compiles a minimal public-resource
assembly, runs both real trust checks, and immediately deletes the fixture tree
in the same PowerShell process. It reproduces the hosted `Assembly.LoadFile`
mapping/cleanup denial without WPF or installation. Byte-based inspection retains
all trust/controlled-effects checks without holding the package DLL mapped.
Cleanup must finish before the hosted release result can report success; there
is no retry or swallowed deletion error.

Scale fixtures still persist an ordinary isolated `checkOnStartup: false` preference
before launching the normal app in scale runs, keeping production updates opt-out
during hosted scale execution without altering product defaults, public keys, or
required update-settings/installed-update scenarios. Because metadata renewal no
longer executes scale tests, historical renewal does not require scale-runner
startup-update opt-out checks on old candidate checkouts.
