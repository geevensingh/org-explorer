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

The registered `ci.yml` also has a default-false, `workflow_dispatch`-only
`admission_diagnostic` bridge. It requires `admission_source_revision` to be the
full frozen dispatch/checkout SHA and rejects combinations with capacity, scale
or release verification. Only this explicit mode excludes the normal lanes,
aggregate and optional workflows. Its two fresh Windows jobs run the COMPLETE
existing filesystem selection at660s/11m and COMPLETE ordinary desktop
`workspace` partition at900s/15m; no repeat, reduced selector or installer is added.
The actual runner's named ownership gate admits its child only after assignment
to the existing kill-on-close Windows job. Setup, adapter, runner and reporting
remain charged to the original inclusive budget.

`eng\Invoke-AdmissionDiagnostic.ps1` generates a unique D-format nonce and
explicitly propagates the [passive flag and binding](workspace-storage-recovery.md#passive-admission-diagnostics)
to the real child. It never rewrites `GITHUB_SHA`. A clean checkout's SHA/tree and
workflow/runner blobs are retained separately from GitHub run/attempt/workflow
ref/SHA and the executing workflow blob. Cold runtime binding records from the
actual test/harness module carry its informational version, MVID and nonce.
The adapter reads the actual PE module MVID, hashes that DLL and all retained
raw TRX/JSON/log/PNG bytes, and checks current source/run/attempt/nonce bindings.
Missing or malformed artifacts, identities, passive completions, original
failed results, reporting refusal and expiry remain explicit and failing.

Raw original results stay unchanged. Separate `admission-*-<run>-attempt-<attempt>`
artifacts carry an envelope that ALWAYS has `diagnosticOnly=true, complete=false`,
including an observed successful lane. `observationComplete` describes evidence
integrity, never candidate acceptance. Raw lane outcome and launcher outcome
remain separate; a failed lane can have complete diagnostic evidence.
No aggregate, release, reference or baseline promotion is authorized.
Focused `AdmissionDiagnostic.Tests.ps1`, called once by the existing
`CiRunner.Tests.ps1` companion, crosses the owned child/real SQLite and executing
module result seam using explicit nonaccepting local fixtures. It never opens
a local desktop or substitutes that fixture for the hosted complete lanes.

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
`CI` validates both pairs of current-attempt artifacts against the exact candidate/run,
complete native selections and successful required companion commands. Missing,
duplicate, unexpected, stale or partial results fail closed even when a matrix
job reports success. Rerun each complete partition pair together; an earlier attempt's
successful artifact cannot fill a missing current-attempt result.
This changes execution capacity, not application performance targets or the
unidentified cause of longer UI observation calls.

## Local contract checks

Each runner isolates build artifacts. They may run in independent processes.
After the complete unfiltered compiled core selection, `eng\CoreContracts.ps1`
runs its22 mandatory companions exactly once, including the newly added Testing
documentation contract. All previous21 companions remain. The ordered manifest
uses at most four separate no-profile PowerShell processes, capped by actual
resolved CPUs on the same worker. Draft-discard retains its named `-Assembly`
argument; the default icon check remains invisible/read-only.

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
Its separate four-CPU overlap and one-CPU serial controls preserve all22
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
.\tests\MixedHealth.Tests.ps1
.\tests\ImplementationBaseline.Tests.ps1
.\tests\TestingDocumentation.Tests.ps1
.\tests\DraftDiscard.Tests.ps1
.\tests\Performance.Tests.ps1
.\tests\DesktopResults.Tests.ps1
.\tests\UiScale.Tests.ps1
dotnet test tests\OrgExplorer.Core.Tests --filter 'FullyQualifiedName~DesktopScenario|FullyQualifiedName~NavigationRejectionTests|FullyQualifiedName~ControlReadinessTests|FullyQualifiedName~UninstallProcessTests'
dotnet build tests\OrgExplorer.Desktop.Smoke -c Release
dotnet build src\OrgExplorer.Desktop -c Release
dotnet run --project tests\OrgExplorer.Desktop.Smoke -c Release --no-build -- `
  src\OrgExplorer.Desktop\bin\Release\net10.0-windows\OrgExplorer.Desktop.exe --verify-xaml
```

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
authority. #133 retains exact-candidate results and the outstanding joint-main
delivery gates. A pre-delivery pilot is always baseline-ineligible.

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
