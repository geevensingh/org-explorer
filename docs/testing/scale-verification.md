# Explicit scale verification

[Return to Testing](../testing.md).

For full-rich non-UI performance or isolated rich WPF workers, logical handoff, latency policy, deadlines and union results, use this reference. These suites are distinct from [required PR/main smoke](ci-and-artifacts.md#required-prmain-execution). Read [release and manual execution](release-and-manual.md) for hosted dispatch and exact-candidate publication. For standalone causal and cancellation regressions, read [note acknowledgment](note-writing.md#commit-acknowledgment-and-cancellation).

Current source-bound `ci-timing-v5` and retained v2/v3/v4/original policies are
defined by the [approved policy](../ci-timing-policy-proposal.md). Current prefix
safety is900s with a30-minute watchdog; tail/non-UI retain660s. Rich notes use a
1000ms goal/1500ms inclusive ceiling under v2/v3/v4/v5; native rich-profile saves in
both phases use that split only under v3/v4/v5. Ordinary/small-fixture and non-UI
profile/note1000ms requirements remain. Historical1050ms/660s results below keep
their original verdicts and cannot acquire a newer policy from artifact fields.
Exact-source results and joint-main delivery are recorded on #133. Manual and
pre-delivery pilots are read-only, never canonical-main authority.

Owner-approved `rich-note-continuous-v2` extends each predetermined rich typing
burst from6 to12 updates at the original250ms spacing. It does not extend typing
conditionally on a save, skip samples or change1000ms goals/1500ms ceilings.
All21 acknowledgments must still precede the actual final native input, and
every exact final writing/owner independently reopens. The separate
`eng\note-typing-policy.json` source marker binds the workload; historical sources
retain their original six-update proof and verdicts.

The rich tail observes applied Import through disabled Apply and re-enabled
Preview controls from one fresh snapshot, followed by a fresh
independent SQLite reopen showing the exact expected Manager change. It then
retains the original rendered Manager assertion and complete downstream delivery
checks. An ephemeral global status message is not the completion witness.

On 2026-11-29 the owner approved temporary rich tree readiness/subtree-expansion
observation headroom from180s to360s, including distant-row realization.
`AwaitScaleTree` scopes this to `UI-tree` and `AssertScaleSubtreeExpansion`;
other `AwaitScale` observations remain180s. Prefix900s, tail/non-UI660s and
rich1500ms acceptance remain unchanged. This is not a responsiveness repair,
and historical180s refusals remain failed and comparison eligibility unchanged.
The separate small filesystem first durable read now has temporary2s acceptance
against its original1s goal; see [note writing](note-writing.md).

## Separate scale commands and results

The complete workloads are outside required PR smoke, not removed:

| Command | Required selection | Evidence |
|---|---|---|
| `.\eng\Run-HigherTierGraph.ps1` | Moved 10,001-Person reporting-chain no-import-cap test (`Category=HigherTierGraph`, selection `higher-tier-graph-v1`), run once per `Main validation` outside statistical samples | `.ci-results\higher-tier-graph\result.json`, unique run directory, complete named TRX and logs |
| `.\eng\Run-Performance.ps1` | Complete `Category=Performance` filesystem workload | `.ci-results\performance\result.json`, unique run directory, complete named TRX and logs |
| `.\eng\Run-UiScale.ps1 -Worker prefix` | `scale-mutation-save-prefix` | Candidate/run/attempt-bound worker result, original rich latency/lifecycle artifacts and complete logical handoff |
| `.\eng\Run-UiScale.ps1 -Worker tail -PrefixResultsDirectory <prefix-artifacts>` | `scale-mutation-delivery-tail`, then `scale-navigation-rendering` | Separate worker result, public Join receipt, ordinary profile samples and complete tail/navigation evidence |
| `.\eng\Assert-UiScaleUnion.ps1` | Both workers; every scenario in `tests\UiScaleScenarios.json` and phase in `tests\UiScalePhases.json` | `.ci-results\ui-scale-union\result.json` and unique run directory containing both complete worker artifacts |

### Unified Main validation and complete performance/scale cohorts

`.github\workflows\main-validation.yml` (**Main validation**) is the single unified
higher-tier orchestration workflow. The legacy standalone automatic post-CI cohort
workflow (`non-ui-cohorts.yml`) and the duplicate nightly schedule in
`scale-verification.yml` are retired so only `Main validation` runs automatic
main-push cohorts and the 10:23 UTC nightly schedule.

`Main validation` serves three explicit modes on the same higher-tier workload
(`Higher-tier graph correctness` once via `Run-HigherTierGraph.ps1`, followed by three
sequential complete samples via `rich-cohort-sample.yml`, a preserved three-sample
decision, conditional samples 4 and 5 only when policy requests extension, and
terminal `Main validation qualification`):

1. **Authoritative main-push (`workflow_run` on `Continuous integration` for `main`, plus queued `queue-drain` `workflow_dispatch` on `main` backed by a durable `trusted-main-push` queue claim):** authenticates exact `ci-two-tier-v2` lower-tier CI acceptance (including valid failed-job-only retry composition, without counting reused lower-tier workers as cohort samples), runs the moved 10,001-Person graph test once and the complete 3-5-sample cohort, persists immutable cohort/decision records, and emits a durable `main-qualification` record (`qualifications/<revision>/<runId>/<runAttempt>.json`, `qualificationVersion=main-qualification-v1`) on `ci-health-data` only when every correctness, coverage, hard-limit and serious-relative policy check passes.
2. **Diagnostic nightly (`schedule: '23 10 * * *'` against current `main`, even when unchanged):** executes the same moved graph test and complete cohort strictly read-only on `ci-health-data` (emits only a non-publishing `diagnostic-validation` artifact with `authoritative=false`, `productionQualified=false`, `referenceEligible=false`).
3. **Diagnostic manual (`workflow_dispatch` with `mode=diagnostic-manual`, optional `target_ref` / exact 40-character `revision`, plus `queue-status` and `queue-drain`):** validates any pushed branch or exact commit through the same unified higher-tier path without production release or canonical reference authority.

`main-validation.yml` intentionally declares **no workflow-level `concurrency:` group**,
because GitHub Actions concurrency groups retain at most one active and one pending run
and silently drop intermediate commits. Instead, `eng/MainValidationQueue.ps1` enforces
durable append-only non-superseding queueing and atomic single-active-cohort slot claims
on `ci-health-data` (`validation-queue/{enqueues,claims,releases,incidents}`): every
eligible `main` commit (including docs/test-only changes) is retained in first-parent
mainline order, at most one cohort executes at a time (keeping permitted intra-sample
non-UI + prefix overlap on separate runners), capacity limits and admission/stall
incidents remain visibly recorded, diagnostic nightly/manual runs occupy a separate
lane and never cancel or preempt pending `main` commits, and claim release dispatches
`mode=queue-drain` for the next queued candidate.

Trusted automation explicitly selects approved `ci-timing-v5`, retaining earlier
policies. `PublishPlan` pins the verified main bootstrap once per policy before
work; `InitializeBootstrap` is explicit, never a failed-fetch fallback. Queued
candidates must remain in freshly fetched main ancestry. Otherwise-eligible
three-sample uncertainty may request exactly samples 4/5, stopping at five.
Failed, missing, skipped, cancelled, diagnostic or substituted work never
requests replacement greens, and cleanup warnings alone never add samples.
The original reference/history snapshot remains pinned through extension.

Comparison precedes immutable reference publication. Per-series selection
follows actual main order, not completion time; older cohorts cannot replace
newer eligibility. Candidate self-reference uses its recorded predecessor.
New compatible series begin unbaselined without routine approval.
Application SHA is provenance, not a comparison equality key. Missing actual
display/DPI or native configuration makes comparison inconclusive (visible and
nonblocking, never displayed as healthy or promoted as a canonical reference)
without discarding successful workload verification.

Compact complete records under `rich-scale-cohorts` retain every attempt,
worker identity, numeric/raw series, handoff/receipt, outcome and artifact
expiry; authoritative qualification proofs live separately under `qualifications/`
(never substituted by compact trend summaries). Legacy `performance-cohorts` are
non-UI-only, not complete rich acceptance. Plans, decisions, bootstrap, queue and
reference events are not metric samples. Strict event versions and
source/run/attempt/namespace validators reject malformed data before replay or
publication. Bounded nonforce writes preserve immutable duplicates, pinned
comparisons and concurrent attempts; read/write/provenance failures stay visible.

Only trusted `main` `Main validation` controller jobs (`plan`, `decision`, `qualify`
in `main-validation.yml`, restricted to `workflow_run`, `schedule`, and `refs/heads/main`
`workflow_dispatch`) and `non-ui-cohort-history.yml` receive write credentials. Non-main
`workflow_dispatch` runs and the `ci.yml` manual scale bridge execute the strictly
read-only reusable workflow `.github\workflows\main-validation-diagnostic.yml`
(`plan-diagnostic`, `decision-diagnostic`, `qualify-diagnostic` with only `contents: read`
and `actions: read`). Read-only non-main diagnostic runs fail explicitly with a visible
queue summary whenever `main` has an active claim or pending candidates, and `main`
controllers inspect live in-progress `Main validation` diagnostic runs so a `main`
candidate stays durably enqueued without overlapping an active diagnostic cohort.
If `Higher-tier graph correctness` (or another pre-cohort gate) fails while cohort
measurements are recorded, raw cohort history is preserved immutably without promoting
the failed candidate as a canonical timing reference (`-SuppressReferencePromotion`).
Original failed attempts and raw 30-day evidence remain; no retry, diagnostic
observation or canonical event rewrites those verdicts.

`non-ui-cohort-history.yml` observes completed `Main validation` runs via
`Invoke-NonUiCohortObservation.ps1` / `Invoke-MainValidation.ps1 -Stage Observe -DispatchNext`
and also runs a periodic `schedule` sweep (`*/30 * * * *`) on `main` calling
`Invoke-MainValidation.ps1 -Stage Observe -TriggerEvent schedule ... -DispatchNext` so
stalled or abandoned `queue-drain` claims are reaped and remaining queued entries drain
even when `GITHUB_TOKEN`-initiated `workflow_dispatch` does not trigger `workflow_run`.
It distinguishes an entirely skipped `Main validation` workflow (for example after a
lower-tier CI failure) from an attempted collection: the plan and every job must be
completed/skipped with zero executed steps, consistent paginated `total_count`, and
positive integer job IDs. Entirely skipped runs emit only a visible nonexecution
summary—zero measurements, no qualification record, and no reference baseline.
Healthy queued `workflow_run` arrivals (`collect=false`), already-observed skips, and
refused failed-job-only partial reruns whose original attempt already has durable
history are recognized cleanly without writing spurious unavailable records, while
cancelled or interrupted attempts reap abandoned active queue claims, dispatch
`queue-drain` for the next queued candidate, and retain baseline-ineligible
unavailable history.

**Failed-job-only reruns are refused fail-closed:** `Main validation` requires every
cohort worker (`higher-tier-graph`, `rich-sample-1..5`, `decision`, and `qualify`) to
execute on the same attempt as `plan` (`plan_run_attempt == github.run_attempt`). When
GitHub Actions "Re-run failed jobs" skips a passing `plan` from an earlier attempt,
all measurement workers and stale `Release` steps are skipped immediately (preserving
single-active-cohort mutual exclusion and preventing cross-attempt sample stitching or
wasted runner execution), while `Main validation qualification` (or
`Main validation diagnostic qualification`) runs and fails fast with a structured
`qualification-status.json` (`reason=partial-rerun-refused`) and remediation summary.

`scale-verification.yml` remains strictly manual `workflow_dispatch`-only (no
`workflow_call`, no nightly schedule, push, PR or `workflow_run` trigger, no un-gated
default full workload, and no duplicated cohort pilots — `non-ui-cohort-execution.yml`
is retired) for explicitly requested specialized diagnostic probes
(`cleanup_signing_probe`, `prefix_only_diagnostic`, `extended_observation`).
Dispatching it with all probe flags false fails closed via `probe-guard` and directs
callers to `main-validation.yml`. All remaining UI jobs run strictly nonaccepting
diagnostic-only under explicit probe flags (`diagnostic-ui-scale-*` artifacts), and it
has zero `ci-health-data` or production release authority.

Both rich worker commands require `-ExpectedRevision`, `-RunId` and
`-RunAttempt` (the last two default to the current GitHub Actions environment).
These selectors are not standalone complete-suite commands. The hosted workflow
owns isolated execution, current-attempt artifact transfer and union verification.

Non-UI performance proves genuine 10,000-Person load/reopen, current/historical
search, durable mutations, reviewed 10,000-record imports, original/latest batch
replay, external delivery/recovery and complete retained-data comparisons.
The single 10,001-Person long-reporting-chain no-import-cap correctness test runs
once per `Main validation` (`Run-HigherTierGraph.ps1`, `Category=HigherTierGraph`);
all other graph/import cases remain in merge-required lower-tier core coverage.

UI scale builds and drives the **normal WPF executable** on two isolated
interactive Windows workers. The original mutation scenario splits only at its
existing process-reopen boundary, after the combined held-export host has
returned from normal process death:

- `scale-navigation-rendering`: the Opening workspace view excludes Explorer
  and Settings controls, shows the attempted location and progress, and
  visibly expands `OpeningDetails` to render pending `OpeningDiagnostics` while
  real opening is pending before transitioning to Explorer; expand/collapse,
  scroll and select a distant realized tree row; current/frozen/deep-chain/final-archived-Person
  search and Manager navigation; actual photo pixels and rendered current/frozen
  Markdown.
  The existing `UI-tree` phase also invokes the real Expand subtree menu at
  the complete rich population, observes useful progress and unrelated focus
  interaction while expansion is unfinished, enters an actual nonempty query
  and observes rendered search results while the same expansion remains running,
  cancels through its still-visible control in search, checks retained partial
  state through search-clear, then resumes to all 9,900 current People and
  150 manager rows, including the deep chain and later realization. Profile and
  target retention are checked at every browsing/action boundary before deliberate
  distant-row observation. Search-time progress, controls, focus, owner and panel
  observations share one fresh cached-UIA batch per boundary; no frame is reused
  across input. These non-atomic caches are not native acceptance by themselves.
  This coverage remains in the same explicit scale worker/phase and deadlines;
  local public/compiled checks cannot establish its native responsiveness.
- `scale-mutation-save-prefix`: repeated normal-executable usable Team editors,
  Person selection and ordinary durable saves while typing continues, followed
  by actual compiled WPF at the same complete rich population during a held real
  profile Commit and a held complete-snapshot export. Settings and Person
  browsing must finish while those same operations remain admitted, without
  losing the original owner's writing. Both complete 20/42/21 phases, real held
  profile proof, all 21 background profile saves and latest publication stay together.
- `scale-mutation-delivery-tail`: **public FileBacked Join of the first worker's
  actual published complete `.oesnapshot`**, not an equivalent newly seeded
  fixture. It resumes all 21 ordinary normal-EXE profile Save samples, favorite mutation, complete
  reviewed Import, two-local-store public note edits/snapshot delivery/rendering,
  latest publication and durable profile/Manager/favorite/photo reopening.
  Valid incoming adoption cannot require a Settings recovery retry.

The source handoff is captured only after the original held-export flow returns.
Its envelope/payload hashes, exact Workspace identity/head, source/test/runner
trees, workflow blob, candidate/run/attempt/first-worker invocation, full runtime component inventories
and loaded native SQLite version/source/hash are bound to the receiving worker.
Normal product and harness builds map their unique build/checkouts to fixed
debug-source paths so separately built executable/runtime hashes must agree.
The artifact contains only the actual immutable logical snapshot, recorded
preferences and metadata; never a raw database, WAL, SHM, or reseeded note/history
identities. Preferences retain the actual exact selection, ongoing notes and
pane proportions, relocating only the original Workspace path to the receiver's
fresh physical folder. Public Join validates the complete snapshot. Independent
public reopen compares all People, exact notes/owners/GUIDs, profiles/timelines,
current/inherited/frozen contexts and decoded photo bytes/dimensions before the
tail launches the normal executable. The receipt truthfully identifies a new
worker/store/process, not continuation of the first physical process.

`tests\UiScaleWorkers.json` selects every scenario once. Both terminal worker
results, exact ordered original phase begins and successful ends, all required
raw note/profile/lifecycle artifacts and the matching validated handoff receipt
are required by the union. A missing/failed/skipped/duplicate/substituted worker,
stage or payload cannot pass. The tail never calls `ScaleFixture.Build`; only
the separate original navigation scenario retains its own fresh fixture.
The reusable cohort sample workflow (`.github/workflows/rich-cohort-sample.yml`) uploads
each sample's worker and union evidence (including on failure) under
`rich-cohort-<revision>-<runId>-<attempt>-sample-<N>-{prefix,tail,union}`, while
specialized single-worker prefix probes in `scale-verification.yml` upload
`diagnostic-ui-scale-prefix-...`. Unified `Main validation` validates every sample's non-UI worker, isolated rich
workers, exact handoff, and union before issuing durable `main-qualification`; Product
Release authenticates that upstream qualification rather than re-running scale suites.

`--verify-ui-scale-handoff` runs a full-rich public-filesystem contract without
showing WPF or using desktop automation. It deletes the original physical
fixture after capture, then verifies actual Join/reopen with the complete rich
population, resources/history and recorded selection/preferences. Its retained
`.ci-results\ui-split-validation\logical-handoff-*\handoff` is contract evidence,
not hosted native acceptance. Focused `UiScaleHandoffTests` cover mismatched
candidate/attempt/native/product hashes, corrupted bytes, different selection
and forbidden raw-file bundles. PowerShell union contracts cover complete and
missing/failed/mismatched/over-budget selections.

The same shared `ScaleFixture` preserves 9,900 active/100 Archived people, the
complete 42-edge chain, 2,500 photo references, 1,000 Person notes, 111 Team notes,
200 frozen contexts and retained Profile evidence. No population/chain truncation,
import cap or non-UI proxy replaces either WPF scenario. The old combined scale
runner is retired; it is not also invoked by smoke or the explicit command.

The rich mutation scenario retains twenty Team-editor, forty-two Person-navigation
and twenty-one ordinary save samples per phase. Healthy samples drive the normal
product EXE. The background-export phase drives the actual product MainWindow in
an owned hosted WPF process, controlling only the public 60-second clock and real
external snapshot publication. The actual held profile transaction separately
proves pending-work usability; its deliberate hold is not a healthy-save latency
sample. The snapshot must remain held through the same complete continued-typing/
browsing workload and independently reopened local writing. Its older publication
cannot acknowledge the later local revision; subsequent Sync now must publish
that exact latest revision.

The controlled host and following normal-EXE reopen inherit the fixture's saved
view, not an empty profile. Their exact expected Person comes from an independent
prelaunch preference snapshot. Missing or unreadable preferences cannot become a
blank-view fallback. `--verify-rich-host-restoration`, also in the full compiled
selection, replays the actual controlled-host construction and Loaded handlers,
exact saved Person/Team-note reading, subsequent Person restoration, grouped
search and normal Closed without creating a native window. It does not replace
the hosted rich lifecycle, change its 180-second readiness observation or extend
the source-bound worker safety limit.

Rich ordinary typing uses six predetermined inputs at nominal 250-ms spacing,
not a new 60-ms stress deadline. Raw native request/observation arrays, nearest-rank
`ceil(0.95 * count)` p95, sample counts, exact candidate/run/attempt, product EXE/
assembly and host hashes, environment and monotonic clock boundaries are retained
in the two `*-sqlite-note-latency-rich-*.json` artifacts and the
`*-sqlite-rich-export-lifecycle.json` artifact. On 2026-11-20 the owner approved
informational editor/navigation timings so functional validation can finish
without further performance work. Their historical 100-ms `budgetMs` references
remain, with `budgetEnforced: false` and `timingUse: informational`; every sample,
percentile and functional usable-state assertion is retained. Ordinary
durable-save p95 retains its 1,000-ms goal. On 2026-11-24 the owner approved a
temporary 1,050-ms **enforced** ceiling only for these rich ordinary note saves.
That original source policy remains historical. Approved v2/v3/v4 source rules
use the1500ms inclusive ceiling in both `normal-executable` and
`background-export`, with explicit goal/ceiling/policy metadata.
`goalMet` is computed from the original nearest-rank p95 against 1,000 ms; an
accepted p95 above the goal must report `goalMet: false`, not claim one-second
success. The union recomputes p95 from all 21 raw samples and requires this exact
source policy metadata in both phases: current1500ms is inclusive, while older
1050ms verdicts are not reinterpreted. All commits must still be observed during
continued typing. Ordinary/non-UI profile saves,
small-fixture native note one-second checks, queue-inclusive three-second
stall and held-adoption capture proof remain unchanged. Prefix900s and
tail/non-UI660s safety limits are source-bound. This is approved acceptance, not
informational-only durability or authority to increase another limit. Historical
failed runs retain their original measurements and verdicts.
Missing/incorrect UI, owner, writing or durability remains a failure within the
original observations.

The native note journey scopes its title, Markdown, identity and mode lookups
to the same actual Person/Team note surface already used by its editor
observation, instead of repeatedly searching the entire rich People window.
Each lookup still reads the current provider and requests the same pattern;
no property snapshot survives a later action. Creation, report/Manager
navigation, continued typing, all 20/42/21 samples, independent full-store
reopens and the original observation and worker budgets remain unchanged.
Only isolated hosted execution can establish the resulting native runtime;
compiled or in-memory checks cannot prove that it fits the source-bound
900-second prefix or 660-second tail gate.

Retained v4 observations use the following original contract. The rich save
clock starts before native input and runs through actual WPF
post-Commit acknowledgment for the exact current owner/note/title/request.
The shared observation lifecycle owns request, body and cleanup so an observer
fault cannot replace an initiating input/assertion exception. Secondary faults
remain attached/reported, and an otherwise successful body still fails when its
observer faults or never confirms durability. Request clocks, continued typing
and the original observation window are unchanged.
Pending observation is diagnostic, not mandatory: a fast Commit may finish
before the first observer call. The exact Person/Team saved-success (or Team
saved-and-confirmed) acknowledgment and truthful complete-publication/local-only
success projections can acknowledge the exact request, never generic Ready/Saved
combined with optimistic editor text. The scoped accessible ItemStatus is set
by `OwnedNotePresentation` from VM status. Retained generations
override every core status with Pending; the worker removes a generation only
after accepted `SaveNoteDraft` and only when it is still the latest generation.
That core acknowledgment is returned after actual SQLite Commit.

Current v5 instead observes a request-scoped native accepted-writing receipt.
The immutable `NoteDraft.AcceptedWritingFingerprint` covers scope, exact note
identity, owner, title and complete submitted Markdown; an unsaved creation has
no fingerprint. The shared owned-note presentation exposes the accepted retained
Basis (or an existing committed base) in the existing surface HelpText. It never
uses optimistic editor text, a pending creation, failed/paused work or the mere
disappearance of Pending. Surface ItemStatus and visible feedback are unchanged.
A genuinely accepted first Basis remains observable independently of a newer
Pending generation. No public repository, receipt bus, RPC or storage observation
side channel is added.

The same fresh five-control native cache reads that metadata. After actual input
returns, the consumer requires exact captured scope/owner/note/title, current
covering editor writing, usable Edit controls and the fingerprint of one known
submitted covering payload. It rejects the pre-request receipt, unsubmitted or
wrong-identity writing, missing/malformed metadata and failure feedback. An
accepted model base or physical Commit alone cannot replace native delivery.
The first observation timestamp/fingerprint is retained, never redated by later
typing or final verification. `localDurability.receiptContract` is
`native-request-scoped-note-v1`; both phases require all21 scoped receipt records.
The source manifest selects v5, with separate comparison/reference identity.
Artifact-only upgrades cannot turn v4 observations into v5 evidence; original
raw records, contracts and failed verdicts remain unchanged. All input schedules,
20/42/21 matrices, during-typing checks,1000ms goal/1500ms ceiling and execution
budgets are unchanged.
Receipt v5 and the independent typing-workload marker compose: current source
requires all21 accepted-writing receipts and12 continued inputs per note in
both phases. The public union reader resolves both markers from the exact source;
neither receipt metadata nor a typing artifact can upgrade the other contract.
Historical six-input v5 observations keep their original source-bound verdicts.

## Independent reopen and latency boundaries

Request-to-postcommit-acknowledgment latency is a conservative upper bound on
Commit latency, not direct storage-only time. Every rich sample independently reopens real local storage
to verify its request is durably covered under the original owner, never the
selected report. Full-population reopen verification duration is reported
separately: load/validation cost is not substituted for application Commit latency.
Reopen proves data correctness; it is not used to retroactively date Commit.
Under v5, the upper bound ends at native delivery of the first accepted covering
writing, not at latest-draft clean feedback. It is neither physical Commit tracing
nor a harness-only independent-read substitute. The final reopen below remains
mandatory regardless of an early receipt.
The two former after-typing reads (prefix backing and final exact-writing
readiness) now share one genuinely fresh public ExistingOnly reopen per check at
the original final UI-readiness point. No harness mutation intervenes; late saves
can settle, so an earlier/in-memory reader is never reused. That one coherent
read checks the original request prefix, exact final title/body, exact owner and
wrong-owner absence, inside the unchanged final observation. Original Ready and
current-owner checks are also retained after the reopen. An earlier durable
prefix with a legitimately later final title/body still pending, or changed UI
readiness, returns false to the same original20-second Await; each later check
reopens freshly, never reuses the earlier reader or submits another save.
Missing/corrupt storage, wrong owner or an uncovered original request prefix
remains an explicit refusal. All 21 successful independent verification
durations remain in
`independentFullReopenVerificationMs`, with
`independentVerificationScope: fresh-final-prefix-owner-and-exact-writing`.
The shared numeric sample validator rejects JSON booleans, including these 21
verification durations in both note phases. Finite nonnegative numeric values,
including zero and fractions, remain valid; counts and p95/policy checks are
unchanged.
They measure the successful final reopen/validation/disposal, never replace the
ACK sample or deduct any pending-check work from the observation. The actual
compiled regression enters this same final predicate when a completed real
work operation exposes Ready/latest editable UI while a later real Commit is
held. It stays pending without success/exception, then proves fresh final owner
data after release with one success record and the original ACK timestamp.
Separate cold pre-Commit negatives and
post-Commit positives still require their distinct real states/readers.
Focused two-Person
20/42/21 samples keep their existing independent-reopen timer, original 20-second
observation, 60-ms continued-input workload and p95 contracts unchanged.
No per-worker budget, functional observation or sample-count change is permitted.

## Execution deadlines

For investigation on an authorized interactive desktop, use the worker selectors
or one scale name with the explicit candidate/run/attempt handoff. Use both
`Run-UiScale.ps1` workers and `Assert-UiScaleUnion.ps1` for complete bounded
candidate-bound acceptance. A one-scenario or one-worker pass is not suite success.
Missing/locked interactive desktops and unavailable pixels are visible failures;
never skip rendering, change shared-machine settings or launch local automation
without separate permission.

Current source policies give the **rich prefix a 900-second whole-execution
pass/fail budget** and **tail/non-UI workers separate 660-second budgets**.
The hosted watchdog allows thirty minutes for the prefix and thirteen minutes
for tail/non-UI so termination, failure reporting and artifact upload can finish
after a failed budget; the extra time cannot make the run pass.
Original sources retain their 660-second prefix budget and thirteen-minute watchdog.
`SCALE_STARTED_AT` begins before checkout/SDK setup;
restore, builds, fixture generation, assertions and cleanup all count. These
are execution bounds, not new latency thresholds or a baseline collection scheme.
Both standalone commands use `eng\ScaleRunner.ps1` for the budget, owned command
lifecycle, fresh reports, exact-candidate checks and cleanup. Workload selection
and complete named-result assertions remain in their separate entry points.
See [performance validation](../performance-validation.md) for fixture detail and
historical measurements, not current command authority.

## Held fixture deadlines

The owner-approved rich export fixture hold is bounded by the remaining
source-bound whole-worker deadline, not a separate 180-second publisher timeout.
The runner passes that exact deadline to owned commands through process-only
`SCALE_DEADLINE_AT` and immediately restores its caller's environment. The rich
host rejects a missing/invalid deadline and an expired hold; no new full-duration
clock starts at publication. Ordinary automatic holds remain 30 seconds, and
all workloads, samples, observation limits and the whole-suite ceiling remain
unchanged. Every held assertion still requires the same unreleased publisher.
The invisible rich-host restoration contract exercises that actual deadline
consumer: released within-budget publication succeeds, an expired deadline
still rejects release, and missing/malformed deadline input fails explicitly.
Its ordinary automatic publisher remains independent of the rich deadline.

## Profile samples and controlled synchronization

Non-UI rich performance also measures twenty-one actual explicit profile Save
requests through the real VM queue and SQLite acceptance, not quick
`EditPersonText` as a proxy for the shipping explicit Save path. Its nearest-rank
p95 retains the one-second target. Same-revision saves still read the real head;
changed/failed heads, stale bases, photos, eligibility, newer generations and
unknown receipt recovery remain covered in focused real-storage suites.
Native rich profile samples repeat that explicit Save path in both normal-EXE
and actual held-export WPF phases, with exact whole-Person and decoded-photo/hash
reopen checks. `*-sqlite-rich-profile-latency-*.json` separates native
request-to-postcommit-acknowledgment from full-reopen verification.
These observations use the real Directory-name editor's automation provider:
visible in Edit and offscreen after Save, alongside the exact owner/value,
enabled Edit action and Ready state. The layout-only `ProfileForm` StackPanel
has no WPF automation peer and cannot be a native UI Automation target.
Pending native profile observations first read the requested reading value.
Until that exact value is onscreen, they do not fetch unrelated owner/Edit
properties. Acceptance still requires fresh exact owner, enabled visible Edit,
the original editor being offscreen and Ready; the value alone cannot pass.
Every sample retains the original request clock, source-bound p95 gate and
independent whole-profile/photo reopen without deducting observation cost.

Only the fixture's synchronization cadence is controlled through its independent
TimeProvider. Actual save-request/latency/three-second clocks remain real for
performance acceptance. The clock-independence real-store regression advances
the synchronization clock during an actually admitted blocked save without
advancing its deadline, then advances the separate save clock by three seconds
and requires Stalled/unknown with browsing available. Non-UI ordinary measurements
admit exports explicitly, without accidental timer exports contaminating the
healthy editing phase. Cleanup stops fixture-owned future scheduling and waits
for already admitted export I/O before deleting its data. Production timer/
Dispose/forced-exit semantics are not changed to make cleanup pass.

## Reports, progress and diagnostics

Each invocation marks a fresh root report `running` before execution and writes
revision, expected revision, dirty/untracked state, selected tests/scenarios,
outcome, timestamps and timings. Successful suite status requires all named work;
missing/duplicate/partial results, failed assertions, skipped/cancelled/timed-out
work, changed candidates, unauthenticated cleanup errors and exhausted budgets fail closed.
Interrupted reports remain incomplete, never an old passing result.
While an owned command is running, atomically replaced reports publish a heartbeat
every five seconds, its active command, and the most recent unmatched phase begin.
Non-UI progress comes from `scale-measurements.log` in the current unique run
directory, not buffered passing-test stdout. The reader ignores unrelated inherited
`SCALE_TIMING_FILE` paths and falls back to command stdout until the current run's
file exists, using the same source for the final progress capture.
Reports distinguish command execution, termination and cleanup, and become terminal
only after cleanup and the unchanged budget check.
Owned-command termination does not depend on successfully publishing its report;
report-write failures still reject verification.

Scale logs retain `SCALE BEGIN`/`SCALE END` markers even when an operation fails.
Fixture generation, current files/indexes, open/validation and independent recovery
are separate phases. The real workflow observer reports capture, validation,
recovery preparation/publication, object writes, reclamation and fresh rechecks,
with completed writes/bytes, durable flushes, publications and deletes.
Storage phases also record process CPU time; reports retain processor/runtime/image
metadata for host comparisons. Nested counters, wall time and process CPU time are
inclusive, so do not sum overlapping phases.
Actual WPF logs also separate Import navigation, preview, apply, return, close and
cleanup. No file contents or Person writing are added to storage-phase diagnostics.
Scale fixture observers retain diagnostic-write/output failures without throwing
through storage callbacks. Fixture disposal reports them as verification failures
after closing clients and cleaning owned fixtures, preserving real save outcomes
and original storage errors rather than silently accepting missing diagnostics.

## Diagnostic-only and tree investigations

The direct scale workflow's `extended_observation` input is explicitly diagnostic.
It requests observation for up to900s while retaining source-bound acceptance.
The supervisor records separate observation/acceptance deadlines and waits for
the observation deadline. Extended-tail work can finish after660s within900s,
but its failed exit and diagnostic result cannot become accepting completion.
Normal tail remains660s; expired observation still terminates owned work.
The earlier #130 prefix-only capture retained its original660s verdict under
a900s observation/17-minute watchdog; it was not policy activation.
Reports set `diagnosticOnly`, distinguish observed completion from the verdict,
and never report candidate-verification success in this mode, even if observed
completion is under 660 seconds. Its artifact name starts with
`diagnostic-ui-scale-`, not the normal verification prefix. A diagnostic prefix
is never an accepting handoff; diagnostic reports cannot pass the union. Normal release
verification and non-UI execution do not opt into it.
For repeated measurements, freeze one full revision and retain each run's
separate artifacts. Invocations remain independent; no concurrency group
replaces a pending trial.

The scale tree locates its distant row through the reporting branch's UI
Automation item provider, requests realization/scrolling once, then observes
visible geometry and real viewport movement before selecting and checking the
destination Person. Realized-descendant enumeration alone cannot find a
virtualized row. A timeout identifies the target and last observed geometry,
viewport offset and selected email; it now uses the temporary360s tree bound
instead of the original180s.

## Pending-work rejection

The scale mutation scenario retains actual in-progress-work rejection while
Settings renders. A rejection check invokes once, then observes the actual rejection
message within the existing deadline while requiring the original Person to
remain selected. A generic pending message or a completed save is not rejection
evidence. The runner's non-UI ordering regression covers pending → rejected
observations and refuses missing feedback, wrong feedback or changed destination;
hosted WPF still supplies the real UI evidence.

## Rich navigation diagnostics

The explicit `--diagnose-rich-navigation` command is a separate, nonaccepting
actual-BAML investigation at the complete rich population: 42 action-to-layout
observations during 21 notes with six nominal 250-ms inputs apiece, raw managed
allocations and picker work, followed by full independent owner/writing/resource
verification. It never replaces native action-to-usable observations, subtracts
observer time or runs as another required scale lane.

The explicit `--diagnose-rich-navigation` diagnostic keeps all 42 selections,
20 Team plus one Person Add, full rich population, per-sample independent
reopens and real 60-second synchronization during sampling. Managed
dispatch/layout, observation milestones, allocations and independent reopen work
are separate raw observations, never additive or subtracted from native timing.
Only fixture-owned future timers stop after sampling; its own publication and
callbacks must finish before actual Closed and cleanup. This is not a required
lane or native acceptance, and changes no editor/navigation/durability target,
deadline, workload or existing scale selection.

## Timing policy, identity and cleanup contracts

`TimingPolicyPreview` is read-only, preserving all source policies and attempts;
preview plus planning/publication is refused. Synthetic `TEST-...` range fixtures
exercise three-to-five uncertainty paths, never live calibration. Current source
rules distinguish correctness from green/yellow/red/unavailable timing; known
rich goal misses within1500ms are yellow without inventing a reference. Serious
relative blockers require complete comparable evidence and both relative/
practical floors inside `Main validation`. Product Release and metadata renewal
never run scale suites themselves; they consume authenticated durable
`Main validation` qualification rather than running a second scale pass or
substituting compact trend summaries for authenticated qualification proof.

`NonUiCohort.Tests.ps1` invokes `AutomaticBaselines.Tests.ps1 -SmokeOnly`; the
explicit full contract does not become another required matrix.
`-GateSnapshotDirectory <new folder> -GatePolicyVersion ci-timing-v4` exports
real fixture publisher-produced records for `Release.Gates.Tests.ps1` or
`LaneHealth.Tests.ps1 -TimingFixtureMetadata`. Real validators, isolated Git
and release independence use controlled external effects, not production
history or hosted timing.

`-RichIdentityOnly`, `-RichIdentitySourceOnly` and `-RichNativeIdentityOnly`
cover actual display/DPI and native tuples at planner, collector, publisher,
history and release surfaces. A tuple must match the independently validated
prefix handoff/tail receipt, not merely a nonblank string. Unavailable identity
keeps raw success and prior immutable references, but cannot establish a key,
promote or request replacement attempts. Required `LaneHealth.Tests.ps1` retains
two representative standalone native negatives; explicit `-NativeIdentityOnly`
selects the bounded history subset, not the full cohort matrix.
`-LegacyNativeOnly` uses actual immutable255-produced old width/height/partial
native records: original hashes, verdicts and Git blobs survive without
comparison-eligibility upgrades.

V4 permits only authenticated disposable-hosted post-verification native build
housekeeping warnings. Original AccessDenied/path/unknown holder and failed
deletion remain; this is not cleanup success. Intact raw/source/run/nonce proof,
standard-root signature, actual supervised exit and original budget are
mandatory. Local/shared/self-hosted scope, failed work, wrong targets, missing/
invalid proof, malformed metadata and expired budgets stay failed.
Build/DLL bytes are excluded, never TRX, metrics, phases, snapshots or
cleanup/signature diagnostics.

`HostedCleanup.Tests.ps1` holds a real x64 native image after controlled work,
using controlled external certificate/TSA/GitHub inputs and actual signature
verification/readers. `CleanupRecord.Tests.ps1` rejects missing v4 metadata and
artifact-selected verification modes; `CleanupHistory.Tests.ps1` requires the
retained non-UI report while preserving older versions. Signed historical paths
are compared as metadata without requiring their drive. A separately signed
absent-drive reader control retains exact path, failed housekeeping, raw counts
and signature checks.

For cross-step signing, the worker prepares unaccepted proof and exits first.
Start observes its genuine native exit and matching receipt before returning;
Complete requires original source/invocation/acceptance deadline and valid
attestation. A live worker is never assumed to survive workflow-step boundaries.
`ScaleWorkerStep.Tests.ps1` tests separate controllers, late diagnostic work,
normal/expired deadlines and missing/failed/unsigned completion refusal.
Preparing proof or waiting longer for diagnostic observation cannot accept it.

The default-off `cleanup_signing_probe` is signing-only and baseline-ineligible:
all workload/cohort/union jobs are skipped. Its bounded Windows worker uses
narrow attestation permissions and candidate A/controller B identities.
Trusted witnessed-time verification preserves real standard-root proof after
certificate expiry; it neither waits for expiry nor manufactures acceptance.
`CleanupSigning.Tests.ps1` controls external trust only in its test adapter.
