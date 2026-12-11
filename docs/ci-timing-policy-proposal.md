# Timing policy: ci-timing-v5

**Delivery status (2026-12-10):** the original design and implementation were
jointly delivered to `main` by
[#169](https://github.com/geevensingh/org-explorer/pull/169)
(`f7f261b20b6673283ae9551a635105fcf5a77d2b`, merged 2026-11-28).
[#133's completed verification record](https://github.com/geevensingh/org-explorer/issues/133#issuecomment-7601757764)
closes the final original ticket. Current source selects `ci-timing-v5`; trusted
production reference history is established, not pending activation.
See [the delivery and pinned-history record](ci-reliability-plan.md) for the
historical non-promoting v4 pilot and current v5 references. Neither is fresh
qualification of today's candidate or proof that all CI is healthy.
Current CI/CD selection and upstream `Main validation` qualification are owned
by [CI and artifacts](testing/ci-and-artifacts.md) and
[release and manual verification](testing/release-and-manual.md), including the
subsequent #199 topology changes. Earlier sections below retain their original
source policies, approvals, evidence and pre-delivery checkpoints.

## Request-scoped native note receipt

V5 changes only the rich native note acknowledgment semantics, not timing
thresholds, execution budgets, input schedules or scenario/sample matrices.
The owner approved native observation of immutable accepted writing independently
of newer Pending generations. Exact scope/owner/note/title and one known
submitted payload covering the first request must match the scoped accepted
Basis fingerprint delivered by WPF. Visible Pending/error feedback remains
truthful and unchanged; optimistic text, unknown/failed first saves and stale
receipt reuse cannot acknowledge. Final fresh complete-store exact latest-writing
and owner/wrong-owner verification remains mandatory for every sample.

`eng/timing-policy.json` binds v5 to its source revision. Earlier v4 and other
records retain their original source contracts and verdicts, including failures;
artifact metadata cannot upgrade them. V5 inherits v4's signed housekeeping
policy and v3's1000ms goal/1500ms inclusive rich-profile ceiling unchanged.
Its native note1000ms goal/1500ms ceiling and during-typing requirement are also
unchanged. Comparison/reference identity includes the new policy version.
Local real-store/compiled-control regressions establish provenance and races,
not native rendering or complete candidate acceptance. Exact-candidate hosted
CI and prefix/actual-snapshot/tail verification remain separate delivery evidence.
See [the native contract](testing/scale-verification.md#independent-reopen-and-latency-boundaries)
and [its regressions](testing/note-writing.md#commit-acknowledgment-and-cancellation).

## Retained v4 status and contracts

**Historical pre-delivery status:** v2/v3 remained integrated with their original
verdicts. #164's source-bound v4 housekeeping policy was under public-contract
verification. Independent integration and a new exact-candidate full cohort
belonged to #133. No earlier failed execution was reclassified and joint `main`
delivery was pending.
These were the v4 checkpoint's gates, subsequently completed by #169/#133;
they are not current outstanding work.

## Approved core goal and safety amendment

The owner approved `core-goal-safety-v2`: retain the 300-second whole-core goal,
enforce a separate inclusive 420-second safety cutoff and use an eight-minute
workflow watchdog for upload/teardown. Complete execution above the goal but
within safety is yellow and nonblocking for duration alone. Failed, missing or
unfinished checks still block; product latency limits and required selection
are unchanged.

Three complete nonaccepting hosted observations at
`daa6449c0e5046470be8f5fd1a0d1f361d6d113a` ran all 757 compiled cases and 21
companions on the same four-CPU `20261123.321.1` image:
251.0151487, 262.1259543 and 311.5764762 seconds. The maximum plus the observed
60.5613275-second range is 372.1378037 seconds; rounding upward to whole minutes
gives 420 seconds. This is measured headroom, not a calibrated probability or
guarantee. This was not fresh qualification of later `main` revisions.

`eng/core-timing-policy.json` independently identifies the core source policy.
Sources without it retain `core-original-v1` and the original 300-second
acceptance cutoff. Old failed/cancelled observations are not reinterpreted.
The scale `ci-timing-v4` policy and all its numerical rules remain unchanged.

## Temporary high-resolution headroom (2026-11-29)

The owner separately approved `high-resolution-headroom-v2`:1800s whole
execution and30m watchdog for high-resolution, replacing900s/15m only on sources
carrying `eng/high-resolution-timing-policy.json`. During reconciliation with
#177, the owner explicitly retained main's newer reading2000s/35m
`desktop-reading-safety-v2` policy. With both source markers, reading keeps
2000s/35m and context uses1800s/30m; either earlier source retains its own
unamended policy. Ordinary desktop remains900s/15m. The original table below and original failures retain
their historical limits; neither comparison eligibility nor scale `ci-timing-v4`
numerical rules change. Current temporary tree/filesystem tolerances are recorded
in [Testing](testing.md). These are unblocking allowances, not root-cause repairs.

## Scoped disposable-worker housekeeping

V4 changes **no timing value or evidence rule**. It permits a visible warning
only for a real `UnauthorizedAccessException`/AccessDenied refusal deleting
the run-owned x64 compiled `e_sqlite3.dll` in an expected project's isolated
`build\bin\<project>\release\runtimes\win-x64\native` output, after complete
required verification and within the original whole-execution budget.
The actual cleanup outcome stays **failed**, with exact error, HRESULT, path,
phase and remaining-build metadata. The holder is unknown; this is policy,
not a causal repair or a claim that deletion succeeded.

The runner produces a fresh nonce-bound raw proof and exits without accepting
verification before the standard `actions/attest@v4` signing handoff. Completion
verifies that proof within the original budget. A supervised process receipt
preserves execution errors even if terminal result writing preceded a later
exception. `gh attestation verify` checks the real signature and witnessed time;
positive `signature.certificate.runnerEnvironment=github-hosted`, repository
identifiers and authenticated run/attempt/workflow context are mandatory.
Signer/controller source B and checked-out candidate A are verified separately,
including immutable reusable-workflow digests and each source's effective
policy. Predicate hosting claims, environment flags, copied IDs and artifact
versions are not authority. No bearer/request token or private signing key is
retained. Only measurement jobs and their necessary callers receive signing
permissions; workers cannot write baseline history.

Signing, waiting and verification count inside the unchanged budget. Missing,
invalid, stale or mismatched proof, failed work, known running owned commands,
unknown source/runtime scope, local/shared/self-hosted execution, unexpected
targets/error types and budget exhaustion remain failures. Required raw
21-sample percentiles, matrices, phases, TRX, actual native/runtime identities
and logical handoffs are still validated normally. Compact history retains
signed inputs and failed housekeeping independently of workload validation.

Artifact upload and union copies exclude the allocated compiled build subtree,
including its DLL and generated build metadata, while preserving raw metrics,
TRX, phase logs, lifecycle/Join snapshots, PNGs and cleanup/provenance diagnostics.
Only normal disposable-VM teardown is relied on: no deletion retry, accepting
time extension, shared-server shutdown, AV change or holder-PID kill.
Housekeeping warnings alone never request samples4/5 or a clean retry.
Otherwise-qualified main cohorts retain ordinary approved eligibility rules;
manual, diagnostic, pilot, fork and local observations remain ineligible.

V1/v2/v3 sources, previews and stored verdicts retain their original semantics,
including cohorts45775685351 and45787987253. #154 ended inconclusively; v4 does
not identify their holder or turn those failures into successful verification.

## Native rich-profile amendment

The [coordinator's exercise of owner-delegated discretion](https://github.com/geevensingh/org-explorer/issues/133#issuecomment-7186339099)
changes **only native rich-profile Save** in the held-export prefix and
normal-executable tail: **1,000-ms goal, 1,500-ms inclusive enforced p95 ceiling**.
An accepted goal miss warns; an individual p95 above1,500ms remains hard red.
All21 raw samples, nearest-rank p95, independent whole-Person/photo reopen,
actual native Save-to-postcommit-acknowledgment boundary and causal assertions
remain. Ordinary/small-fixture and non-UI profile/note1,000-ms limits are unchanged.
Prefix900s/30m, rich-note1000/1500, tail/non-UI660s and the approved five-run
20%/100ms or20%/30s practical/empirical rule are unchanged.

Concrete evidence is the original non-promoting
[cohort45775685351/1](https://github.com/geevensingh/org-explorer/actions/runs/45775685351/attempts/1)
at `5adcd52fad1fbcc7ba28e5b62c2691c1f12e5200`: sample1's native tail profile
p95 was **1153.9702ms**, independently recomputed from all21 raw samples, above
its actual v2 1,000-ms ceiling. Tail cleanup and navigation passed. Samples2/3
completed, but the original cohort remains **failed, two complete accepted/one
failed** under `ci-timing-v2`. It is not reclassified under the new buffer.
This is a policy adjustment, **not a demonstrated performance/root-cause repair,
five-run serious-relative finding, or fix for #154**.

The committed source marker, raw native note/profile metadata, collectors,
validators, active evaluator, release/renewal consumers and automatic controller
flags select `ci-timing-v3`. Native profile metadata includes source policy,
goal/goalMet, enforced ceiling and acceptance use. Historical v2 sources retain
their original native-profile1,000-ms requirement; unknown/amended markers or
artifact-provided policy disagreement are refused. New policy series and their
once-pinned bootstrap are separate from retained v2 history. Public
`ci-timing-preview-v3` is available explicitly; v1/v2 preview replay and existing
preview defaults remain backward compatible and read-only.

At this historical v3 checkpoint, one new full cohort was authorized **after**
retaining the original outcomes and freezing the amended source.
It is a distinct new-policy execution, not
replacement selection from the failed cohort. No further numerical adjustment,
diagnostic run, production reference write or main merge is authorized without
a new concrete checkpoint. Actual canonical activation was then pending joint
delivery; the pre-delivery pilot cannot acquire `main` authority retroactively.

## Retained v2 calibration and policy

The owner approved the [watchdog/rich-note amendment](https://github.com/geevensingh/org-explorer/issues/130#issuecomment-7179249205)
and [practical-significance floors](https://github.com/geevensingh/org-explorer/issues/130#issuecomment-7179368429).
#130, #131 and #132 are closed after independent integration verification.
#133 then owned final complete hosted verification and the joint-delivery record,
now completed as recorded above.
Existing acceptance and historical verdicts remain enforced. No additional
measurement executions are requested by this policy or the preview code.

Version2 replaces the proposed prefix17-minute watchdog with **30 minutes**,
leaves prefix execution safety at **900 seconds**, and replaces rich-note1050ms
with **1500ms**, retaining the1000ms goal in both normal-executable and
background-export phases. It adds inclusive practical floors to the unchanged
five-run/stable/beyond-envelope test: **both20% and100ms** for selected product
latency, or **both20% and30s** for whole-lane duration. These are owner-selected
practical policy decisions, not estimates of runner noise or calibrated
probabilities. Other limits and approved rules are unchanged.

Historical `ci-timing-preview-v1`, its17-minute/1050ms values and its unapproved
preview grades remain available at
[the preserved source](https://github.com/geevensingh/org-explorer/blob/2f9050f020df974da1ba7a4e33a13e32cbe3fa3f/docs/ci-timing-policy-proposal.md).
The public observers also accept `TimingPolicyVersion ci-timing-preview-v1` for
read-only replay. Preview version selection cannot authorize dispatch, gates or history
writes. New previews default to approved v2; original raw policy/validation is
kept separate from the approved absolute-requirement preview.

The original activation commits carry `eng/timing-policy.json` with
`ci-timing-v2`; the amended source carries `ci-timing-v3`. Runners and rich raw
metadata use their committed source's identifier.
Collectors derive the expected policy from the exact trusted source Git object
(or authenticated immutable source tree), never a result's declared ceiling.
An absent source marker selects `rich-scale-original-v1`; unknown versions or
extra policy fields fail closed. Validators retain explicit legacy consumption
at660s/1050ms; old diagnostics and preview records are not converted to v2.
The shared evaluator reports `timingEvaluation` separately from `policyPreview`
and original validation. Yellow/unbaselined alone do not block, and zero-range/
zero-median relative uncertainty cannot authorize promotion. Complete three-run
yellow evidence requests only samples4/5; actual failures do not request retries.
The prefix now uses900s safety and30m watchdog; the tail/non-UI remain660s/13m.
Both rich note phases enforce1500ms inclusively with a1000ms goal. This activates
contracts, not proof of three complete hosted executions or canonical rollout.

`New-TimingExecutionRecord` and `Set-TimingExecutionComparison` are the shared
public consumption interface for one complete verification execution. Both
release gates and complete-union observations use the same source-bound raw
validation and approved evaluator. They read an existing history snapshot and
the canonical selector's validated predecessor, without collecting or waiting.
Already available complete five-run serious evidence remains blocking before a
new publication; individual fresh metrics do not become five independent runs.
Scoped names such as `scale-ui-scale-prefix` and
`renewal-scale-ui-scale-prefix` retain the same900s/1500ms policy. Unavailable
source identity cannot let artifact declarations select a higher ceiling.

## Verified baseline and diagnostic

This section preserves the historical pre-delivery verification, not today's
baseline or outstanding gates.

The isolated worktree passed the shared fetched-base gate against pushed
`integration/ci-reliability` at `4fcb58d84237589bf840fa832fbfbd5dfb83344a`.
The source handoff verifier freshly checked source
`geevensingh-ci-reliability-design`, immediate base
`caec4da7a96a57a5e49b3ea047f29eaabf299835`, documentation
`4334a254827d450151b536347b52dc20b49fd487`, and exactly
`docs/ci-reliability-plan.md`. Incorporation is by ancestry. Observed newer
main `87c6adeacaef6de440fcf344900e8f23a8571f10` was not merged.
The integration's product, full rich matrices, original hard limits and staged
#127/#129/#154 dispositions were reconciled against live specs/comments.

Exactly **one** separately authorized prefix-only diagnostic was dispatched:
[45714583109/1](https://github.com/geevensingh/org-explorer/actions/runs/45714583109/attempts/1),
immutable source `5563bc50c189d1adb32aed4f37d0cb10b6a69405`,
prefix job `139557263857`. Its registered Scale verification dispatch selected
`prefix_only_diagnostic=true`, with 900-second observation and 17-minute
watchdog. The held publisher inherited the observation deadline, not a new
product requirement. Non-UI, cohort, tail and union were skipped; their skipped
job records remain visible. The latter two have reversed API timestamps and
must not acquire computed negative durations.

| Retained result | Actual value |
|---|---|
| Whole prefix including setup/cleanup | **683.0593558 s** |
| Original acceptance / observed work | **timed_out / success**, diagnosticOnly=true |
| Native command | 624.2439535 s, exit 0 |
| Original deadline / observation deadline | 22:46:56.0700518Z / 22:50:56.0700518Z |
| Completed scenario | scale-mutation-save-prefix, 622.8407859 s, Passed |
| Normal / held note nearest-rank p95 | 874.6613 / **1030.138 ms** |
| Held profile Save p95 | 294.464 ms |
| Held note policy | Goal1000 ms missed; temporary enforced1050 ms passed |
| Normal / held note phases | 209632.2 / 352787.5 ms |
| Handoff capture | 8593.9 ms, completed after the original acceptance deadline |
| Lifecycle | Passed, original real hold/release/latest-publication/normal-exit proof |
| Artifact | 15068794414, diagnostic-ui-scale-prefix-5563bc50c189d1adb32aed4f37d0cb10b6a69405-45714583109-1 |
| Artifact digest / expiry | sha256:1b34d065c02c0c0a6d8855d6b102d4930f4d654d75deb4ba76c044b06064c45e / 2026-12-25T22:47:19Z |
| Captured handoff SHA256 | 1C0EF42FD67BF230E63094E0B0390AAC46C1F0E72B6F8C526DF32534468B13D6 |

This captured the intended missing completion interval. It does **not** prove
why the original pilot was slower, a cleanup repair, a complete scale union,
three eligible full samples, or an eligible baseline. There was no rerun,
diagnostic tail/union, release, or canonical write.

## Evidence population and limitations

The [audit](ci-reliability-audit.md) and
[all-attempt snapshot](ci-reliability-audit-evidence.jsonl) remain the complete
bounded inventory: 150 attempts across 138 discovered runs, 762 jobs, including
53 failures, five cancellations and one skipped workflow. The inventory's
selection interval and historical workload/policy distinctions remain intact.
These development/manual observations are not a randomized healthy-main
population or a calibrated failure probability.

Retained raw result/configuration records, phase logs, raw sample vectors,
nearest-rank percentiles, lifecycle records and original artifacts were read,
not just the following summaries.

| Population | Individual observations (s) | Disposition |
|---|---|---|
| Non-UI pilot45683358483/1, source8cfd266b81fdcdd782ac542fa1db5f66bd0a7863 | 163.5375819, 201.0297724, 196.450717 | Rejected: third owned native-DLL cleanup failed after passed named TRX |
| Non-UI guard pilot45692949637/1, sourcea67ee73f1bb10b4e566cdb47e1490d53b0984506 | 197.6465113, 211.6883753, 154.04058 | Three non-UI observations only; pilot authority, no healthy canonical baseline |
| Full pilot45704991010/1, source5078960e12bef092a8a5fccc181943dabc0ac668: non-UI | 190.2177153, 170.2749818, 185.2966182 | All three non-UI workers complete; full cohort still rejected |
| Same full pilot: prefix | 403.0340036, 393.511577, 660.8815275 | Two complete; third censored at660, not a completed660.8815275s workload |
| Same full pilot: tail | 181.5505583, 221.8307915, unavailable | Third skipped; union failed |
| New prefix diagnostic45714583109/1 | 683.0593558 | Complete diagnostic observation, original acceptance timed_out, baseline-ineligible |

The non-UI guard's median197.6465113 and range57.6477953 differ from the
full pilot's non-UI median185.2966182 and range19.9427335. The two completed
full prefixes span9.5224266 s; the two tails span40.2802332 s. These are
**descriptions, not healthy/noise ceilings**. Discarding the third full sample
would conceal the important uncertainty. Its normal/held note p95 values
995.097/853.6043 ms and lifecycle passed; handoff began only0.4414483 s before
the old deadline and had no end. It must not be treated as a measured completion.

The audit's matched-contract release prefix643.0370537 s versus censored
661.0426542 s likewise demonstrates sensitivity, not a healthy distribution.
The diagnostic's683.0593558 s demonstrates one real completion beyond660.
None supplies the missing three eligible independent full executions.

Configuration is retained, not normalized away: hosted image
win25-vs2026/20261116.315.1, OS10.0.26100, four processors, SDK10.0.404,
PowerShell7.6.10, resolved runtimes including .NET10.0.15; actual rich display
1920x1080, work area1920x1032, 96DPI. Loaded SQLite3.54.1 source/hash is recorded
where available. The failed full prefix lacks its native handoff binding.
Non-UI fixtureTree5486612b3265a53e28c58c53be350ada26571b27 in the earlier
pilots differs from730ba5c8e50f45ef816bb5b3c1233f67ec60ce51 in the full pilot.
Rich fixtureTreeb57fa2fcd0aad24b2f44fc9f3acdb4bc0a070eab differs from diagnostic
8d27f768833b58ff48515275b0de36feb53860f2, and diagnostic observation mode differs.
These populations cannot silently become one comparator. Equal advertised host
metadata does not establish equal physical load.

#154's [accepted inconclusive disposition](https://github.com/geevensingh/org-explorer/issues/154#issuecomment-7174479991)
remains binding: historical native cleanup holder/cause unknown; no repair claim.
The local f327 core record's753 checks/22 steps and raw exit0 took667.605643 s,
exceeding original300 s: failure/ineligible, not hosted healthy timing.
Its raw local archive was not available in this checkout; its disposition is
retained from #127, not represented as newly inspected raw measurement.
Earlier failed artifacts, reanalysis and TLS-unavailable **read** attempts remain
distinct evidence events; a later successful read is not another workload
execution or grounds to erase a failed/incomplete/cancelled run.

At this historical query, the remote ci-health-data ref was absent. No canonical
reference or hosted history rollout was established by that evidence; the
later production records are linked in the delivery status above.
Read-only public previews of the actual full pilot retain2 complete/1 failed, all original values and no
reference. Actual CI45528329616/1 preserves original successful jobs:
core/filesystem lack newly attempt-bound artifacts; native whole timings
604.4830649/520.4250956/582.1248981/381.4721127 s lack resolved comparison
configuration. Those missing measurements are not zero or retroactive failure
of the originally successful CI. Optional scale/rehearsal stays skipped.

## Approved versioned per-metric rules

No defensible fixed healthy-duration or universal noise band can be estimated
from this evidence. Their absence is explicit, not filled with padded limits.
Version2 retains the **empirical-envelope rule**
whose numerical bands are derived from a pinned eligible comparable cohort.
The new practical-significance floors supplement that evidence rule; they do
not claim calibrated statistical confidence.

For each selected metric retain the independent per-execution values, count,
minimum L, maximum U, median M and full observed range R=U-L. A user's21 raw
latency samples still produce that execution's original nearest-rank p95;
three p95 values from three workers are not63 independent executions.

| Metric/workload | Healthy / warning policy | Implemented blocking requirement / safety |
|---|---|---|
| Core whole duration | Empirical envelope; 300s goal retained | Original300s safety remains on original sources; see the approved core amendment |
| Filesystem whole duration | Empirical envelope; existing300s target descriptive | Preserve660s safety and full real-storage selection |
| High-resolution reading partition | Empirical envelope, per actual partition/companions | Owner-approved2000s safety/35m watchdog under source-bound `desktop-reading-safety-v2`; full UI/state/size matrices |
| Other desktop/high-resolution partitions | Empirical envelope, per actual partition/companions | Preserve900s safety/15m watchdog, full UI/state/size matrices |
| Non-UI whole duration | Empirical envelope, no healthy band inferred from mixed pilots | Preserve660s safety; observed complete workers are far below it |
| Rich prefix whole duration | Empirical envelope; unavailable reference means unbaselined | **900s safety instead of660s whole-suite acceptance**, with**30m watchdog**, source-bound v2 |
| Rich tail whole duration | Separate empirical envelope; never summed with prefix/non-UI | Preserve660s safety; only two complete pilot tails, so healthy band pending |
| Rich normal/held note p95 | Goal<=1000ms; goal miss within1500ms is yellow unless supported serious-relative red; otherwise envelope | Each p95<=**1500ms**, inclusive, all21 during-typing/final-writing checks; owner-approved change from1050ms, activated only by #131 |
| Non-UI/rich/ordinary profile p95; ordinary note durability | Empirical comparison plus existing one-second requirement | Preserve original1000ms limits and all raw/per-run assertions; no rich exception for ordinary notes |
| Editor/navigation timings, named phases/commands/scenarios | Envelope observations for diagnosis; no invented latency SLA | Remain informational; future relative gates must select whole duration/product-latency metrics explicitly |
| Nested locks/readers/process-death/admission/storage behavior | Attribute named test/phase results, not inferred host noise | Preserve original5s/temporary6s admissions,3s stall,1s busy,20s/180s state observations and actual causal assertions |
| Installer/release/renewal/rehearsal/controllers | Timing comparison pending compatible complete evidence; no healthy absolute band | Preserve20m installer,480s Sandbox scope,2m CI collector,5m plans/15m publication watchdogs and all platform/trust/fresh-candidate requirements |

900 seconds is a **bounded safety limit**, not a predicted healthy p95:
it reuses the already authorized observation horizon, which captured683.0593558s
with216.9406442s remaining. The diagnostic alone cannot establish its future
success rate. No other workload receives a blanket extension. Watchdog reserve
is reporting/termination/upload allowance, never additional accepting time.
The approved30-minute watchdog is1800s of job allowance, not1800s of accepting
execution:900s safety stays separate. Activation must preserve measurement/setup/
cleanup cost rather than subtract it. The historical diagnostic still used17
minutes and1050ms; it is not relabelled as a v2 execution.

For a positive observed reference range:

- Green comparison: complete measured inputs; candidate maximum<=U and
  candidate range<=R, goals met and remaining applicable headroom>R.
- Yellow: maximum>U, range>R, missed existing goal, or headroom<=R. One observed
  range of headroom means an already observed fluctuation could exhaust it.
  Yellow alone never blocks merge/release.
- Serious-relative red: **five** complete eligible comparable candidate
  executions, every value>U+R, candidate range<=R, and median increase>R.
  Also require **both** median increase>=20% and absolute increase>=100ms for
  selected product latency, or **both**>=20% and>=30s for whole duration.
  All practical boundaries are inclusive; the existing beyond-envelope `>`
  conditions remain strict. One slow worker or only one practical floor cannot
  establish serious red. This is an approved deterministic evidence/practical
  rule, not an experimentally calibrated probability. Phase/editor/navigation
  observations remain nonblocking.
- A zero reference range cannot establish a calibrated noise floor: comparative
  health is inconclusive, not a threshold where any epsilon is a serious
  regression. Hard requirements and absolute goals still apply.
- Missing/zero reference median cannot establish percentage significance.
  Keep the percentage unavailable and relative comparison inconclusive while
  evaluating known absolute requirements. A1500ms rich-note p95 satisfies v2's
  ceiling; any value>1500ms violates it immediately, without a reference or five
  runs. A1000ms goal miss within1500ms remains yellow unless the separate
  evidence **and both practical floors** establish serious-relative red.
- Any individual hard violation remains red/actionable under **current** policy,
  even if the cohort median is below its limit. Missing/censored metrics and
  interrupted required work cannot supply green comparison or acceptance.

A compatible note reference990/1000/1010ms has median1000,U1010,R20. Five
complete1050ms candidate p95 values meet the old beyond-envelope/stability
criteria, but their5%/50ms change fails both v2 practical floors. Version2
therefore reports yellow/nonblocking rather than serious-relative red.
Version1's former red preview remains historical, not rewritten. Raising the
absolute ceiling alone would not have solved this mismatch; the owner explicitly
approved the practical floors after that counterexample was reported.

A completed prefix's measured duration can receive the same comparison grade
at659 and661 seconds while its original acceptance remains success/failure.
This is a duration observation, not authority to qualify a failed cohort.
Diagnostic records remain nonaccepting regardless of duration.

## Eligibility, comparison series and automatic promotion

The following approved policy was implemented by the trusted automatic collector
under explicit `ci-timing-v2` and is inherited by current v5. Preview replay
remains read-only, with promotion disabled. Production reference establishment
and complete hosted evidence were joint-delivery/#133 gates, now completed as
recorded above, not claims established by local fixtures.

Start with exactly three independent fresh complete executions, each owning
its required non-UI, actual prefix snapshot, fresh Join/tail and strict union.
All must pass the policy that was actually enforced, share comparison keys and
retain exact candidate/run/attempt/job/runner/invocation provenance. No failed,
skipped, cancelled, missing, unrequested or reused execution can be removed or
replaced to obtain three greens. Pilot/manual/fork/local/diagnostic observations
are never canonical inputs.

With a compatible reference, otherwise complete yellow/out-of-envelope or wider
range evidence proposes two additional fresh executions, numbered4 and5. Stop
at five. Persistent wider range or low headroom is inconclusive and retains
the prior reference. A complete consistent five-execution yellow cohort may
promote after comparison if it is neither a hard failure nor serious-relative
red; warning history survives. No failure authorizes this extension.

For the first eligible main cohort of a new series, compare unavailable before
bootstrap; never claim comparative green. Retain its actual median/range as an
initial empirical envelope. If its measured range spans remaining safety/hard
headroom, extend otherwise eligible evidence to five; unresolved ambiguity
retains no reference. Fixed healthy/noise bands for unsupported workloads remain
pending, not automatic requirements that release wait for collection.

Pin the available reference and history tip **before** evaluation. Exclude
the candidate itself; use its recorded eligible predecessor if already active.
Preserve comparison and prior revision/age before any replacement. Use Git
main ancestry/order, not completion time, for promotion: an older cohort finishing
late cannot replace a newer eligible one. Unknown ancestry or publication
failure is explicit and retains the previous reference. The preview's eligible
prior observation is expressly not a canonical active-reference pointer.

Canonical bootstrap/plan/three-sample decision/reference events are immutable
records on the existing data branch. Initial bootstrap selects verified latest
main once under explicit trusted planning, then remains pinned as main advances.
The shared publisher first appends the comparison, then eligible promotion;
conflict reconciliation keeps that comparison and every attempt unchanged.
The effective pointer is the newest eligible event in actual main first-parent
order, not a mutable timestamp-based file. Missing source/configuration remains
explicit and cannot authorize a promotion.

Keys include workload/selector, ordered scenarios/phases/occurrences, full rich
population/size/sample matrices, metric unit/boundary/percentile/effective policy,
fixture/harness/test identity, resolved runtime/SDK/native binding, OS/architecture,
image/version/processors, actual display/DPI and setup/cache/controlled-clock/
observation scope. Missing relevant identity means incompatible/inconclusive.
Rich prefix and tail comparison requires the actual versioned display state,
including positive integral mode/monitor/work-area/DPI/track dimensions, and
resolved native version/source/hash matching the independently validated
prefix handoff and tail receipt binding. Nonblank placeholders or a different
well-formed tuple cannot replace that actual binding. Unknown or malformed comparison metadata
does not invalidate an otherwise intact workload: retain its raw acceptance,
report comparison uncertainty and preserve the prior reference without
requesting replacement samples. Cached series hashes or eligibility fields
cannot substitute for those actual configurations at canonical evaluation.
Standalone prefix/tail observations retain that validated native binding and
apply the same tuple matcher during live and historical reference selection.
Legacy observation verdicts and hashes remain intact; missing retained actual
binding is comparison-unavailable, never automatic compatibility.
Retained hashes use their original generic configuration/hash contract; newer
comparison-shape requirements cannot invalidate previously accepted metadata.
Live and prior-reference selection still requires current resolved identity.
Existing conservative Get-HealthSeriesKey hashing is reused; an eng/fixture
change may conservatively start a new series. Do not normalize that away.
Application commit/binary hashes remain provenance across revisions, not equality
keys; the stricter exact identities within each real rich handoff stay enforced.

Changed compatible workload/environment definitions may bootstrap a new eligible
series automatically under the approved algorithm, never auto-change hard
product requirements. Keep all-attempt trends and prior references, including
age and raw artifact expiry. Compact validated numeric history survives expiry;
it never certifies fresh release acceptance. Release compares only an already
available reference and never waits for or self-baselines against collection.

## Bounded cost and orchestration proposal

Keep one active noncancelling reference cohort, sequential independent samples,
and at most two measurement workers within a sample (non-UI plus prefix).
Tail waits only for its own handoff; union follows it. The integrated automatic
and non-promoting pilot workflows implement this bound in their separate
noncancelling collection group. It does not share production-release
cancellation/concurrency.

The original full pilot consumed approximately775/786 worker-seconds in its two
complete samples and at least846s in its failed third (runner sums, not billing).
The audit's fuller job-wall estimate remains17.733 worker-minutes per complete
execution:53.2 for three,88.67 for five, or60/100 minutes under per-job rounding.
With only the prefix watchdog approved from13 to30 minutes, a conservative
four-job watchdog envelope is69 minutes/sample,207/345 for3/5 samples.
These are consumed-worker envelopes, not Windows billing multipliers or healthy
duration predictions. Failed executions consume budget and remain recorded.
The one diagnostic used693 job-wall seconds, at most12 rounded worker-minutes,
within its17-minute watchdog; its4,133,480-byte artifact expires after30 days.
No repeated full battery, production release, new cost ceiling extension or
additional diagnostic is authorized by this proposal.

## Public preview and approval handoff

Both existing observer CLIs accept TimingPolicyPreview for read-only output:
Invoke-NonUiCohort.ps1 -Stage Summarize and Invoke-LaneHealth.ps1.
They use the existing real result/union/schema validators and real Git history;
preview plus any history publication is rejected. Summarizing already retained
five-sample evidence is permitted, but planning/dispatch is not. Saved original
records, original policy versions, canonical pointers and release exits remain
unchanged. New grades are nested policyPreview data plus GitHub-compatible
summary Markdown, with version, current verdict, reference/envelope, headroom
and explicit unavailable states.

Public contracts cover no reference, pinned non-self/incompatible comparison,
normal variation, one slight slowdown, low headroom, old659/661 boundary,
five separated slow values, continued five-sample variation, zero-range
uncertainty, zero-median percentage unavailability, both independent practical
floors, hard individual violations and cancelled/skipped/incomplete work.
Existing raw percentile/matrix/union rejection and immutable mixed-Git history
checks remain. Only external GitHub/hosted responses are faked. Controlled
fixture previews are not measured hosted speed or fresh release acceptance.

GitHub-visible conformance examples from that public flow (synthetic values,
not timing evidence):

| Input / pinned reference | Preview | Original validation |
|---|---|---|
| No compatible predecessor | Unbaselined; no reference invented | Unchanged |
| 111/120/129 s; reference110/120/130 | Green | Success |
| 111/120/131 s; same reference | Yellow, no serious regression;4/5 suggested only | Success |
| 639/640/641 s; same reference,660s safety | Yellow,19s headroom versus20s observed range | Success |
| Complete659s and661s prefixes; reference620/630/640 | **Both yellow**,900s proposed safety, no gate activation | Success / rejected respectively under original660 |
| Five200/201/202/203/204 s; reference110/120/130 | Serious-relative red, observation only | Success |
| Five180s; duration reference148/150/152 | Exact20%/30s floors met: serious-relative red | Success |
| Five179.999s; same reference | Below the inclusive floors: yellow | Success |
| Five600ms profile p95; reference495/500/505 | Exact20%/100ms floors met: serious-relative red | Success |
| Five599.999ms; same reference | Below the inclusive floors: yellow | Success |
| Product250→300ms or800→900ms; duration100→120s or200→230s | Only one floor met: yellow, not serious | Success |
| Both rich phases1000→1050ms with five complete values | Version2 yellow, no relative blocker; v1 red replay retained | Success under original1050 ceiling |
| Rich p95=1500ms /1500.1ms, no reference | Approved v2 absolute ceiling satisfied/yellow /violated/red | Historical/current1050 validation is retained separately |
| Five111/120/129/160/100 s; same reference | Yellow/inconclusive, stop at five | Success |
| Individual profile p95=1000.1 ms while cohort median=800 | Hard red; no replacement samples | Rejected |
| Zero-range reference | Inconclusive, no noise-floor fiction | Unchanged |
| Cancelled/skipped/unfinished required work | Inconclusive; all attempts retained, no extension | Rejected |

Read-only real-evidence reproduction after repository/account verification:

```powershell
.\eng\Invoke-NonUiCohort.ps1 -Stage Summarize -Pilot -RichScale `
  -TimingPolicyPreview -TimingPolicyVersion ci-timing-preview-v2 -ReadHistory `
  -Revision 5078960e12bef092a8a5fccc181943dabc0ac668 `
  -CiRunId 45528329616 -CiRunAttempt 1 `
  -CohortRunId 45704991010 -CohortRunAttempt 1 `
  -WorkingDirectory <new-isolated-output-directory>
```

This downloads retained evidence and emits record.json/summary.md. It runs
**no** workload, dispatch, release, history write or promotion. Real pilot
authority remains baseline-ineligible; absent data-branch history is visible.

**Approved handoff version: ci-timing-preview-v2**, including both linked owner
amendments. Unsupported fixed healthy/noise bands remain pending, not invented.
The independently integrated #131/#132 implementations consume this same
approved policy through runners, watchdogs, deadline propagation, raw rich-note
metadata, validators, collectors, gates and trusted promotion/series/ancestry.
Artifact-declared limits cannot confer authority. At this checkpoint, #133 had
to demonstrate three complete policy-accepted full samples, retaining every original failed,
incomplete or cancelled attempt and the unresolved #154 limitation. Its
pre-delivery pilot is explicitly non-promoting: actual hosted acceptance is not
canonical `main` eligibility. Public isolated Git fixtures prove promotion and
ordering; default-branch controller activation and production references were
then pending joint delivery, subsequently established as recorded above.
The calibration amendment itself performed no further
measurement, main merge, promotion or activation.
