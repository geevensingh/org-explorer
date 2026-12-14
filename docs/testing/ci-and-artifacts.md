# CI, local checks and artifacts

[Return to Testing](../testing.md).

For required lane/partition gates, non-UI contract checks, product-output isolation or cleanup evidence, use this reference. The [Testing entry](../testing.md#required-prmain-execution) keeps the safe default local commands. Read [desktop harness operation](desktop-harness.md) before native or invisible-control execution, and [scale verification](scale-verification.md) for explicitly selected rich suites.

## Required PR/main execution

Every PR and `main` commit, including docs/test-only changes, retains four
required logical lanes: workflow/view-model, filesystem, ordinary desktop,
and high-resolution desktop. Ordinary desktop uses two parallel, isolated
GitHub-hosted Windows jobs (`people` and `workspace`), approved on 2026-11-16.
High-resolution desktop likewise uses two isolated workers (`reading` and
`context`), with owner approval after the complete serial suite exhausted
its existing fifteen-minute limit.
Each native worker has its own disposable desktop; UI automation never runs
concurrently on one desktop.
The stable aggregate `CI` requires all four lanes, including both ordinary
and both high-resolution desktop workers. Failure, required skip,
cancellation, missing result and timeout cannot pass. Preserve the 8-minute
workflow/view-model watchdog, 11-minute filesystem, 15-minute limit for each ordinary
desktop worker, 35-minute reading watchdog, temporary30-minute high-resolution
context watchdog and2-minute aggregate deadlines:116 minutes summed,
at most37 minutes on the parallel critical path, excluding queues and later CD.
Owner-approved `desktop-reading-safety-v2` retains the newer2000s whole-execution
reading safety limit, including setup/build/fixtures/tests/cleanup.
On2026-11-29 the owner explicitly retained that upstream2000s/35m decision
while reconciling earlier temporary1800s/30m headroom. The context worker uses
temporary1800s/30m; ordinary desktop retains900s/15m.
`high-resolution-headroom-v2` is independently read from the candidate's
`eng/high-resolution-timing-policy.json`; retained `high-resolution-original-v1`
observations keep900s/15m. The independent `eng/desktop-timing-policy.json`
supplies reading2000s/35m, which takes precedence over the earlier1800s allowance.
Sources carrying only either marker retain their own exact policy and limits.
Artifact fields cannot upgrade old failed attempts
or make different policies comparison-compatible.
Both full scenario/size/assertion matrices, including profile-copy and SQLite
save coverage, remain required. Filesystem deadlines, separate scale-suite
budgets and production save-latency targets are unchanged. This is temporary
unblocking, not a root-cause repair or permission to extend other limits.
The small filesystem continuous-typing acceptance changes are documented in
[note writing](note-writing.md); rich tree waits in [scale verification](scale-verification.md).
The five-minute core goal includes setup, restore, build, fixtures, tests and
cleanup. Approved `core-goal-safety-v2` enforces a separate inclusive420-second
safety cutoff and eight-minute watchdog. Complete execution above300s through420s
is yellow/nonblocking for duration alone; failed or unfinished work still blocks.
The independent source manifest preserves `core-original-v1` at its original300s
limit. Configuration, log collection and terminal reporting remain charged;
earlier successful receipts cannot waive terminal expiry.

The default-off `core_capacity_diagnostic` dispatch observes complete core work
and its mandatory companions in three fresh sequential hosted observations.
Its900s observation/16-minute watchdog is nonaccepting: artifacts always retain
`complete=false`, `diagnosticOnly=true` and diagnostic policy/outcome even when
every observed check passes. Normal lanes/aggregate are excluded only for that
explicit dispatch; it cannot establish a reference or change product latency.

`DesktopPartitions.json` assigns every existing ordinary scenario exactly once.
The `people` worker runs profile, draft, Person-note, Team/history and search
journeys. The `workspace` worker runs archival, compatibility, update and external
refresh journeys, followed by every existing compiled profile/note-refresh,
update-yield, release-isolation, release-trust and application-icon check.
Neither partition removes actions, samples, size matrices or assertions.
`HighResolutionPartitions.json` assigns `responsive-workspace` to `reading`
and the complete responsive draft and Team/history journeys to `context`.
Every original scenario, input, check and screen size remains required exactly
once. The original unpartitioned desktop and full high-resolution commands
remain available for an explicitly isolated desktop; explicit scale is unchanged.

Each worker uploads `scenarios.json`, `execution.json`, timing, logs and captures
in an artifact named `desktop-<partition>-attempt-<runAttempt>` or
`high-resolution-<partition>-attempt-<runAttempt>`.
For source-qualified `ci-two-tier-v2` (and retained `ci-retry-v1`) candidates, `CI` validates
both complete pairs against the exact candidate/run and each worker's actual producer attempt.
Failed-job-only, individual-worker, successive partial and gate-only retries can
reuse successful workers in the same run without new uploads. Current dependency
and effective job outcomes must all succeed; a newer failed, cancelled, skipped,
timed-out or unfinished execution always blocks. Missing, duplicate, unexpected,
expired, stale or partial evidence fails closed even when jobs report success.
There is no cross-run reuse or backward search for an older passing artifact.
Older workflow sources retain their original same-attempt pair requirement.
This changes execution capacity, not application performance targets or the
unidentified cause of longer UI observation calls.

Under `ci-two-tier-v2`, lower-tier core excludes **only** the single 10,001-Person
long-reporting-chain no-import-cap test (`Category!=HigherTierGraph`, selection ID
`lower-tier-core-v1`), moving that test intact into unified higher-tier `Main validation`
(`Category=HigherTierGraph`, selection ID `higher-tier-graph-v1`). Every other core,
graph/import, smaller real-file timing, durability, responsiveness, filesystem
(`Category!=Performance`), ordinary desktop smoke, high-resolution desktop smoke, and
mandatory core companion contract checks (`core-contracts-v2`, 25 companions) remain merge-required in lower-tier CI.

### Retry receipts and selection reports

The workflow and non-UI contracts call the same `Invoke-CiGate` interface in
`eng/CiGate.ps1`. The gate authenticates `eng/ci-acceptance-policy.json` and lane
timing policies from the exact candidate's Git objects, not artifact claims.
Current sources declare `{"version":"ci-two-tier-v2"}` (while historical sources carrying
`{"version":"ci-retry-v1"}` keep schema-1 receipt/selection semantics). Missing/unknown
source provenance cannot opt into either contract, regrade historical attempts, or relabel
a `ci-retry-v1` receipt as valid `ci-two-tier-v2` evidence.
Core/filesystem still use successful job outcomes for correctness; their receipts
do not add raw-result acceptance gates. Native evidence uses the existing complete
scenario, companion-command and source-bound deadline validators.

Each worker captures an origin output before setup. Core/filesystem expose
`origin` and `receipt`; desktop exposes `people_origin`, `people_receipt`,
`workspace_origin`, `workspace_receipt`; high-resolution exposes the corresponding
`reading_*` and `context_*` keys. A matrix execution writes only its own keys.
After successful work and upload, `Write-CiReceipt.ps1` publishes its usable JSON
receipt. The independent early origin must match it: a new execution with a missing
or invalid new receipt cannot inherit its older usable contribution. Native uploads
fail on missing files and require a nonempty exact artifact ID.

Receipt schemas 1 (`contractVersion=ci-retry-v1`) and 2 (`contractVersion=ci-two-tier-v2`)
share the exact fields `schemaVersion`, `contractVersion`, `worker`, `repository`,
`revision`, `runId`, `producerAttempt`, `artifactId` and `artifactName`. Schema 2
adds required `tier` (`lower-tier-ci`) and `selection` (the worker's exact lower-tier
selector), and the gate rejects receipts with missing or extra keys for their schema. Run IDs, attempts and supplied artifact IDs are canonical
positive decimal strings. Core/filesystem artifact fields may be null or empty;
only native evidence adds an exact-artifact acceptance requirement. The six
worker names are `core`, `filesystem`, `desktop-people`, `desktop-workspace`,
`high-resolution-reading` and `high-resolution-context`. Native names remain
`<worker>-attempt-<producerAttempt>`. The gate reads metadata and downloads ZIPs by
exact artifact ID using read-only `actions:read` access, validates authenticated
run/repository association and preserves original names and embedded attempts.
For PRs, `revision` is the tested merge candidate; `runHeadRevision` is the
authenticated event's PR head used by GitHub run/artifact API metadata. They
must not be confused.

Every invocation retains `.ci-results/ci-selection/selection.json` and `summary.md`
as `ci-selection-attempt-<consumingAttempt>` for 30 days, including on refusal.
Selection schema 2 binds `contractVersion=ci-two-tier-v2`, `tier=lower-tier-ci`,
`repository`, `revision`, `runHeadRevision`, `runId` and `consumingAttempt`; it reports
`accepted`, `hasReusedWorkers`, authenticated `sourcePolicies` (`acceptance`, `core`,
`desktop`, `highResolution`), disjoint `selections` (`core`, `coreSelectionId`, `filesystem`,
both native pairs, `higherTierGraphExcluded`, `higherTierGraphSelectionId`), `errors` and
six `workers`. Each row retains worker/lane/partition, `selection`, `dependencyResult`,
`effectiveStatus`, `effectiveResult`, `effectiveJobId`, early `originAttempt`, validated
`producerAttempt`, `execution` (`new` or `reused` relative to the gate), original artifact
ID/name, `originAuthenticated`, `accepted` and rejection `reason`. Origin authentication
is separate from acceptance: a failed matrix family still blocks `CI`, but its
successful sibling can retain authenticated reuse. A failed new worker's
current-attempt early origin authenticates execution even though it cannot
publish a successful receipt. An unvalidated origin is diagnostic, not producer proof.
GitHub can relabel reused API job IDs/attempts: `effectiveJobId` is not an
original execution or timing-sample identity.

Evidence refusals identify the worker and expected origin. Rerun that worker
and dependent `CI`, or all jobs; a gate-only retry helps a transient gate/API
failure only when valid producer evidence exists. No automatic retry is added.
A selection record cannot override the final job outcome or authorize release directly:
production publication requires authoritative `Main validation` qualification, which
authenticates the exact `ci-two-tier-v2` lower-tier acceptance record before executing the
higher-tier graph test and fresh cohort samples. Reused lower-tier workers are never timing
samples or cohort samples. Older candidates without the authenticated marker still need
their complete same-attempt native pairs: rerun all required workers and `CI` for those
sources, rather than expecting new receipts to appear on an old workflow revision.

The independent lane-health controller reads the exact consuming selection
artifact by ID and authenticates its source marker, repository/run/head and
worker bindings. Before choosing legacy or retry semantics for a PR, it obtains
the tested merge SHA from the attempt API's same-repository reusable-workflow
references and checks its immutable Git parents against that run's PR base/head
snapshot. The selection must name that exact candidate; artifact declarations
and a current `refs/pull/.../merge` lookup cannot choose source policy. Missing or
conflicting source metadata stays unavailable, not legacy. A legacy feature head
merged with a retry-aware base therefore uses the merge's contract. Neither PR
nor manual/fork observations become qualified main comparison inputs.
Actual new executions retain their existing runner,
source-policy and qualification checks. A newly executed native worker uses the
same complete per-partition validator as `CI`; its reused sibling is not copied,
renamed or measured again to manufacture a same-attempt pair.
Actual failed workers retain available, independently bound runner measurements
and their failing job outcomes; a missing successful receipt does not discard
those observations or make the gate green. Earlier selection records without
the separate authentication field retain their original accepted-row semantics.

Reuse appends `ci-worker-references/<run>/<consumingAttempt>/<worker>.json`, not a
second lane measurement. Each reference names the original
`lanes/<run>/<producerAttempt>/<worker>.json` (or baseline-ineligible
`observations/...`) and retains its clocks, outcome, artifact and original job
identity. The consuming API job ID is diagnostic only. References have no
measurements, comparison authority or cohort eligibility and are excluded from
execution/reliability counts. Missing original observations remain unavailable;
an earlier failed or incomplete observation is retained, never repaired into a
green timing record by a later successful gate. Repeating an observer publication
still refuses an already recorded immutable attempt.

Missing, expired, malformed or mismatched selection/source provenance leaves an
explicit unverified origin and unavailable measurements/API clocks, not zero or
a fresh sample inferred from a green job. Unverified diagnostic records remain
immutable but are excluded from current and historical execution/reliability
totals. Without authenticated execution history, reliability is unavailable.
Legacy records without the execution-origin field retain their existing count
semantics. The summary distinguishes new,
unverified and reused workers and names the original reference. Inspect the
source `ci-selection-attempt-<attempt>` summary for worker-specific recovery:
rerun the affected worker and dependent `CI`, or all jobs, when selected producer
evidence is absent/expired. If only observation history is unavailable, restore
that service and observe an unrecorded attempt; do not overwrite existing history
or rerun unrelated workers merely to backfill old timing data.

Real hosted failed-job-only, individual-matrix-worker and gate-only proof is a
separate authorized integration requirement. Non-UI fixtures do not establish
GitHub's actual preserved matrix outputs or grant hosted execution permission.

## Local contract checks

Each runner isolates build artifacts. They may run in independent processes.
After the lower-tier compiled core selection (`Category!=HigherTierGraph`, excluding only
the single moved 10,001-Person reporting-chain test), `eng\CoreContracts.ps1`
runs its 25 mandatory companions (`core-contracts-v2`, promoting `CoreContracts.Tests.ps1`,
`CoreContracts.Failures.Tests.ps1`, and `HigherTierGraph.Tests.ps1` out of `CiRunner.Tests.ps1`)
exactly once, including the Testing documentation
contract, two-tier acceptance checks, and `MainValidation` / `MainValidationQueue` core
smoke via `Performance.Tests.ps1`. The ordered manifest uses at most four separate
no-profile PowerShell processes, capped by actual resolved CPUs on the same worker.
`DraftDiscard.Tests.ps1` and `HigherTierGraph.Tests.ps1` retain their named `-Assembly`
argument; `CoreContracts.Tests.ps1` runs its primary controls (`-ControlGroup Core`) while
`CoreContracts.Failures.Tests.ps1` runs its failure/terminal controls (`-ControlGroup Failures`),
and standalone `.\tests\CoreContracts.Tests.ps1` runs all controls together; the default icon
check remains invisible/read-only.

Each child is assigned its own Windows job before script admission. Owned
descendants are terminated at the unchanged deadline even after a parent exits;
unrelated processes are never selected by name. Ordered receipts retain actual
overlapping clocks, stdout/stderr, exit codes, failures and unfinished/not-started
work. Each companion has separate retained GitHub summary/output/environment
files, so it cannot mutate or overflow the outer workflow's reporting channels.
Scheduling, resolved parallelism, ownership/reporting and actual fixture-tree
identity participate in timing compatibility. This is execution isolation, not
a product-speed claim or a change to the six-worker/four-lane topology.

`CoreContracts.Tests.ps1` crosses the real runner and public local projection
with compiled test/TRX output, complete serial/overlap receipts, spaced paths,
named assembly arguments, state isolation, failures and owned-descendant expiry.
Its separate four-CPU overlap and one-CPU serial controls preserve all 25
companions. The ownership fixture finishes actual restore/build/test setup
before allocating its original synthetic eight-second queue remainder under
the same300s ceiling/20s watchdog; other controls still reject expired setup.
The actual parent launch PID/native creation time, not a possibly unwritten
child readiness file, identifies ownership. Terminal-overrun controls preserve
passed receipts while requiring timed-out output and a failing exit.
The blocked-report control creates its genuine refusal after actual launch and
requires exact termination without accepting a different timeout failure.
The filesystem runner excludes only `Category=Performance`; ordinary persistence,
delivery, recovery and watcher coverage remains required. The core runner also
checks the CI gate, separate-suite selection/results and named desktop-result
contracts without launching WPF.
It also runs `DocumentationHandoff.Tests.ps1` against isolated local Git
repositories and a bare remote, including a source branch that advances beyond
the approved documentation commit. Local path/file fixtures explicitly opt in.
Credential-route cases disable all transports and check rejection of SSH,
plain HTTP, embedded credentials and applicable Authorization headers, while
allowing harmless/unrelated headers without disclosing credential values.
Ref-preservation checks include local-only and remote-only tags with global and
remote pruning enabled. Mixed Markdown/gitlink commits must still be rejected
when clone settings hide submodules. These checks need no network or desktop.
For a narrow change, use `dotnet test` with combined selectors rather than
rebuilding/rerunning unrelated suites. Contract checks without launching WPF:

```powershell
.\tests\CiGate.Tests.ps1
.\tests\CiRunner.Tests.ps1
.\tests\CoreContracts.Tests.ps1
.\tests\FilesystemHealth.Tests.ps1
.\tests\LaneHealth.Tests.ps1
.\tests\CiHealth.Tests.ps1
.\tests\MixedHealth.Tests.ps1
.\tests\ImplementationBaseline.Tests.ps1
.\tests\TestingDocumentation.Tests.ps1
.\tests\DraftDiscard.Tests.ps1
.\tests\HigherTierGraph.Tests.ps1
.\tests\Performance.Tests.ps1
.\tests\MainValidation.Tests.ps1
.\tests\MainValidationQueue.Tests.ps1
.\tests\DesktopResults.Tests.ps1
.\tests\UiScale.Tests.ps1
dotnet test tests\OrgExplorer.Core.Tests --filter 'FullyQualifiedName~DesktopScenario|FullyQualifiedName~NavigationRejectionTests|FullyQualifiedName~ControlReadinessTests|FullyQualifiedName~UninstallProcessTests'
dotnet build tests\OrgExplorer.Desktop.Smoke -c Release
dotnet build src\OrgExplorer.Desktop -c Release
dotnet run --project tests\OrgExplorer.Desktop.Smoke -c Release --no-build -- `
  src\OrgExplorer.Desktop\bin\Release\net10.0-windows\OrgExplorer.Desktop.exe --verify-xaml
```

The core queue divides the resolved processor budget across its admitted
companion processes using `DOTNET_PROCESSOR_COUNT`; four companions on a
four-CPU runner each receive one runtime CPU, not four copies of the whole
runner budget. Independent fixture pools honor that share, including one-CPU
execution. Controlled runner cases still explicitly exercise their original
one-, three- and four-CPU configurations. `CoreContracts.Tests.ps1` checks the
actual runtime CPU count in every fresh companion while preserving complete
ordered receipts, overlap, isolation, failure and owned-descendant controls.
The allocation is recorded as `configuration.coreContracts.runtimeProcessors`,
and the manifest version (`core-contracts-v2`) changes comparison identity without
rewriting historical `core-contracts-v1` (22-companion) records or source timing policy.
The 420-second including-setup ceiling is unchanged.

`CiGate.Tests.ps1` includes `CiAcceptance.Tests.ps1`, crossing the actual final
gate with real native validators and isolated source Git history. Only GitHub
metadata/download effects are controlled. Each isolated acceptance worker uses
the existing operation-scoped local source-policy cache, keyed by source
repository, exact revision and path. Initial reads still authenticate real Git
bytes, including absent historical markers; repeated selections retain all
policy validation and refusals without relaunching Git for the same immutable
bytes. The same private read context retains the initially resolved Git directory
for that source folder. A forwarding native-Git counter requires each policy
read and source Git-directory resolution exactly once; ordinary gate invocations
without that explicit context still resolve their real source afresh.
No cache survives the worker, and the 180-second partition and 420-second
including-setup lane ceilings are unchanged. It exercises complete and partial
retry selections, current-outcome dominance, origin invalidation, exact artifact
identity, malformed/expired/cross-boundary evidence, source policies and retained
worker-specific refusals. It does not prove GitHub's live matrix-output retention;
that requires separately authorized hosted reruns, never local desktop automation.
`MixedHealth.Tests.ps1` includes `CiHealth.Tests.ps1` without adding another core
companion. Its real gate selections feed public observation and isolated Git
history consumers: relabeled effective API jobs, mixed origins, new native and
filesystem executions, full/gate-only retries, PR merge attribution, explicit
provenance refusals, immutable failures and reference-only history are exercised.
Only external GitHub reads/downloads are controlled. The legacy standalone
`Invoke-FilesystemHealth.ps1` remains available for historical sources; it refuses
retry-aware sources with a pointer to `Invoke-LaneHealth.ps1`, preventing a second
filesystem writer from duplicating composed executions.

`ImplementationBaseline.Tests.ps1` runs in the core lane and invokes the real
preflight in child PowerShell processes against isolated local Git repositories
and bare remotes. It checks fetched versus stale local refs, divergence, failed
fetches, explicit remote/local integration baselines and checkout preservation.
Local remotes require the harness's explicit fixture opt-in. Credential-route
cases reject matching configured Authorization headers without contacting GitHub
or printing header values.
It needs no GitHub credentials, network or desktop.

## Timing health and immutable observations

Correctness/coverage and timing health are separate. Source-specific goal/safety
rules and canonical complete-cohort comparisons are defined by the
[approved timing policy](../ci-timing-policy-proposal.md) and
[scale contracts](scale-verification.md#timing-policy-identity-and-cleanup-contracts).
Legacy observation-only records do not acquire later policy or reference
authority. #133 retained exact-candidate results; the joint-main delivery gates
were satisfied by #169 on 2026-11-28, and #133 closed on 2026-12-10. See the
[historical closure record](../ci-reliability-plan.md).
A pre-delivery pilot is always baseline-ineligible.

The filesystem runner retains exact Git/run/attempt, original
`Category!=Performance` selection, terminal outcomes, complete TRX, command and
whole-execution clocks, source fixture tree, SDK/runtimes and runner configuration.
Its660s safety/300s target and raw verdicts are unchanged. Configuration,
setup and cleanup are not subtracted; unavailable configuration prevents
comparison, never execution of required checks.

The independent `lane-health.yml` controller observes completed source attempts,
not as a dependency of CI, scale or release. Its executable code comes from its
trusted workflow SHA; retrieved candidate artifacts are data, never executed.
Authenticated main observations and separate baseline-ineligible PR/manual/fork
attempts retain all successes, failures, cancellations, skips and partial work.
Run/attempt/artifact identity is independently validated.

`Invoke-FilesystemHealth.ps1` and `Invoke-LaneHealth.ps1` save records/summary
and use the shared immutable `ci-health-data` publisher. Existing namespaces,
duplicate-attempt bytes, pinned history/comparison and simultaneous appends
survive bounded nonforce reconciliation. Schema/read/write failures remain
explicit without rewriting the original CI or release verdict. Trusted code
alone registers namespace/path/validator descriptors; data cannot supply them.
Publication is explicit and source-qualified; a legacy CLI cannot grant
PR/fork authority. Compact numbers/provenance/outcome counts survive raw expiry,
but expired historical records cannot replace fresh release acceptance.

`Open-HealthHistory` verifies authoritative `lanes/` (`lane-health`) source
timing policies on every read, resolving real-repo commits from local Git first
(`fetch-depth: 0` on history-reading workflows) with per-read scoped `git/trees`
and `git/blobs` caching as REST fallback. Already-committed non-authoritative
`observations/` (`lane-observation`) records keep full structural, headroom,
approved-ceiling and baseline/comparison-ineligibility validation on read
without repeating live REST source-policy fetches, avoiding unbounded per-PR
REST growth and PR-merge-commit GC breakage. `Publish-HealthRecords` fully
validates every newly written record—including live source-policy verification
for both `lanes/` and `observations/`—and checks duplicate-attempt collisions
against already-validated `$History.paths` without re-validating existing
history on append or push-conflict retries.

Compatibility includes workload/linked-fixture trees, selector and policy/metric
definition, SDK/runtimes, OS/architecture/CPUs, image/version, PowerShell,
setup and relevant actual display/native identity. Application SHA is provenance,
not an equality key; canonical configuration hashing does not prove identical
physical host load. Missing configuration, clocks or raw evidence stays
unbaselined/inconclusive, never zero or a fabricated green comparison.
Self-reference selects an available compatible predecessor rather than the
candidate's own run. API job clocks include setup/post/upload and remain
separate from worker clocks; nested case/operation times are not additive.

The all-lane adapters retain core/filesystem families, both native partition
pairs, non-UI performance, rich workers/union, installer and release/renewal/
rehearsal phases. Unknown jobs remain job-only observations; optional skips and
planning no-ops do not imply execution. Rich acceptance still requires the real
prefix/tail, ordered phases,20/42/21 note samples, both21-sample profile series
and matching logical/native/product handoff. Safe partial samples before a
handoff are explicitly unverified against that missing handoff; no process is
restarted to obtain them.

CI/scale/rehearsal evidence has30-day retention; installer evidence retains its
separate seven-day contract. Observations and control/reference events occupy
different namespaces and do not count as one another's samples. Only qualified
main data can be a comparison input or an eligible canonical cohort.
`FilesystemHealth.Tests.ps1`, `LaneHealth.Tests.ps1` and `MixedHealth.Tests.ps1`
use real public validators and isolated Git with external GitHub effects
controlled. They cover partial/stale/malformed/expired artifacts, atomic writes,
source eligibility, immutable mixed history and visible refusal. These are
non-UI contracts, not hosted speed, production history or release acceptance.

`Export-LocalCoreHealth -Directory .ci-results\core -WorkingDirectory <folder>
-ObservedExitCode <code>` retains actual local runner outcome, completed checks,
source-policy acceptance and negative headroom through that same public reader.
Local projections are never published or baseline/comparison inputs.

## Product output and native resource contracts

Installer-runner process tests use a separate non-UI .NET fixture, never the
installed app or setup. Its parent exits with application files already removed
while a named-event-gated cleanup child still owns the fixture installation.
Reinstall must remain blocked until that child exits; a held child must consume
the original remaining deadline, fail, and be terminated with its owned job.
These process-boundary regressions do not replace hosted installation/Workspace
preservation verification.

Dependency lock files are authoritative. Restore missing assets with locked mode;
do not install unrelated tooling. A build proves compilation, not a desktop pass.

`tests\ApplicationIcon.Tests.ps1` decodes all ten native ICO frames and checks
transparency and C1 tile/card/Person content. With `-Executable`, it inspects the
real default PE icon group and compares every frame's bytes, without executing
the product. The core lane checks the asset; ordinary desktop product-output
isolation checks the published executable. The invisible compiled-window check
also requires the complete ICO to load through the window's actual `Icon`.
Existing installer-artifact checks inspect setup, full-package app and
`setup.ico`, portable launcher/app resources, and produced product/version
metadata. No installer is launched by these checks.

## Cleanup failures

On build-tree cleanup refusal, `cleanup-failure.json` retains the exact owned
failed path, original error and a bounded read-only Windows owner query through
the existing file-lease helper. The helper is compiled alone, not loaded from
the test binaries being removed. Missing owners and query failures stay unknown;
there is no deletion retry, owner shutdown or passing cleanup fallback.
Observation faults cannot replace the original lane failure. A real held-file
runner contract verifies this evidence and unchanged failing verdict.

## Desktop scenario results

`scenarios.json` is written before execution with all selected names `NotRun`,
then `Running`, then `Passed` or `Failed`. It includes times, fixture locations
and exception diagnostics. Interrupted work remains incomplete, never green.
The required lane validates against the manifest, not just exit code or PASS text.
Failures continue to independent scenarios while budget remains. Each has a fresh
fixture; successful fixtures are removed after workflows/apps stop. Failed small
fixtures stay at their reported path, and `*-ui.log` captures available control
IDs/names before abnormal app termination. Scale fixtures also live at their
reported scenario paths: apps/workflows stop before cleanup, successful fixtures
are removed, and failed fixtures remain for investigation. Hosted artifacts
include result JSON and logs, not the complete fictitious Workspace.

## Testing documentation contract

For Testing navigation or reference changes, run these offline checks:

```powershell
.\tests\TestingDocumentation.Tests.ps1
.\eng\Test-TestingDocumentation.ps1
```

The core lane runs the same fixture and real-graph contract. It checks the
300-physical-line entry budget, local destinations/fragments, old root forwarding
destinations, reference reachability and return links. Inbound discovery is a
targeted tracked-Markdown search for Testing links; only links into the owned
graph are checked there. Supporting destinations are read for anchors, not crawled.
Fenced/inline examples are not navigation; external URLs are not contacted.
The check needs Git and PowerShell, no application, user Workspace or desktop.
