# Safe failed-job-only CI retries

**Status:** Implemented (`ci-retry-v1`, extended by `ci-two-tier-v2` under [#192](https://github.com/geevensingh/org-explorer/issues/192) and [the two-tier CI and main validation plan](ci-verification-tiers-plan.md)).
**Approved:** 2026-11-30.
**Verified source baseline:** `af1f5c7d366efa6bd8338aebaec51b122bd8a722`.

> **Policy supersession note (#192):** All lower-tier failed-job-only CI retry, receipt,
> exact-source, effective-result, coverage, and non-cohort-reuse rules in this design remain
> active unchanged under `ci-two-tier-v2`. Only the earlier release-own-run fresh-scale
> clause below is intentionally superseded by [the two-tier CI and main validation plan](ci-verification-tiers-plan.md):
> Product Release and scheduled metadata-only renewal now consume durable authenticated
> upstream `Main validation` `main-qualification` proof on `ci-health-data`, while manual
> diagnostic rehearsal (`release-verification.yml`) consumes a matching non-publishing
> `diagnostic-validation` artifact (no more than seven days old) from a diagnostic
> `Main validation` run rather than running scale suites inside release. See [Release and manual verification](testing/release-and-manual.md#active-pre-publication-integration)
> and [Product releases](releasing.md).

## Problem and evidence

The final `CI` job currently requires both native partition pairs to supply
artifacts from its own `github.run_attempt`. That rule is incompatible with
GitHub's failed-job-only and individual-job reruns: successful jobs can be
reused without executing or uploading artifacts again.

[CI run 525](https://github.com/geevensingh/org-explorer/actions/runs/46487857081)
at `5fd715011ccdcae56a69974c47a0a55e2cd1f599` demonstrates the mismatch:

- Attempt 1 failed a filesystem test; core and all four native workers passed.
- Attempt 2 passed all 666 filesystem tests and reused the other successes.
- All four logical lane results were successful, but `CI` downloaded zero
  `desktop-*-attempt-2` and `high-resolution-*-attempt-2` artifacts and failed
  with `Missing desktop partition artifacts.`

GitHub's attempt-2 API records also assign new job IDs and `run_attempt: 2`
to reused jobs while retaining their attempt-1 execution times and runner.
Neither that attempt field nor the new job ID establishes a fresh execution.
Do not infer an artifact's execution origin from those fields.

[GitHub documents](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/re-run-workflows-and-jobs)
that reruns retain the original commit/ref, rerun dependent jobs and preserve
outputs of jobs not rerun. Preserved producer outputs are the intended origin
transport; artifact searches and timestamp heuristics are not substitutes.

This design repairs evidence aggregation. It does not diagnose or repair the
underlying intermittent test failure.

## Approved scope

Support normal PR and `main` CI with the existing six required workers:
core, filesystem, desktop people, desktop workspace, high-resolution reading
and high-resolution context, followed by the stable `CI` gate.

Preserve every required scenario, companion command, complete partition
selection, assertion, source-bound policy, deadline and failure rule.
The four logical lanes and six-worker execution topology do not change.

Support full reruns, failed-job-only reruns, individual-worker reruns and
gate-only retries. A successful rerun must not require unrelated successful
workers to execute again merely to regenerate current-attempt artifacts.

Do not add automatic retries, quarantine tests, waive failures, change timing
limits or redesign retry mechanisms in optional scale, installer or release
workflows. Directly affected acceptance/provenance consumers must remain
consistent with this contract.

## Acceptance model

The acceptance boundary is one repository, workflow run and exact candidate
commit, not one shared execution-attempt number.

Each required worker contributes its currently effective execution result.
A worker not rerun can retain its original successful result and evidence.
A worker that is rerun replaces its earlier contribution; an older pass must
never hide a newer failure, cancellation, timeout, skip or unfinished execution.

The final gate must require successful current dependency results before
accepting evidence. A valid-looking receipt or artifact cannot override a
failed job. An earlier failed attempt may be followed by a successful retry,
but the earlier failure remains an immutable historical outcome.

Each native partition remains required exactly once in the accepted selection.
Its complete evidence is validated independently against its actual producer
attempt; the two members of a partition pair may originate from different
attempts of this same run. This intentionally supersedes the current rule
requiring both complete pairs from the gate's attempt.

Never reuse evidence across workflow runs, repositories or candidate commits,
even when another run used the same commit.

## Origin receipts and evidence resolution

Every worker must expose an explicit origin receipt through its job outputs.
Native worker receipts identify their exact uploaded artifact. Use separate,
stable output keys for individual matrix partitions; worker completion order
must not overwrite another partition's contribution.

The receipt identifies the logical worker, repository, candidate commit,
workflow run, actual producer attempt and uploaded artifact identity.
The producer attempt is captured inside the actual execution. A successful
native contribution requires successful upload and a nonempty artifact ID;
an upload warning with no files is not valid evidence.

Publish a worker's usable receipt only after its required work and evidence
upload succeed. Ensure a rerun with missing or invalid new evidence cannot
accidentally retain that worker's previous usable receipt. Failure and
interruption still block through dependency status even if reporting cannot
finish.

The gate resolves preserved receipts, rather than choosing the newest
available or newest successful artifact. It must:

1. Require one unambiguous contribution for each expected worker.
2. Bind every receipt to the consuming workflow's repository, run and commit.
   The producer attempt must be positive and no later than the gate attempt.
3. Resolve each native artifact by its exact identity and verify its run,
   candidate, expected partition/name and availability. Reject duplicates,
   ambiguity, expiry and mismatches.
4. Validate the original execution metadata against the receipt's producer
   attempt, not the gate attempt. Preserve complete scenario/companion,
   source-policy and deadline validation.
5. Require every current worker result to succeed. Never treat a receipt or
   the existence of an older artifact as authority to override that result.

Keep original artifact names, IDs and embedded attempt values. Do not copy
or relabel old artifacts as if they were produced during the retry.
Receipts are provenance inputs, not self-authenticating permission or proof
that a job succeeded. Required API access remains read-only and least-privilege;
an authorization or metadata lookup failure blocks with an explicit diagnostic.

Core and filesystem retain their existing correctness acceptance surfaces;
origin reporting does not introduce new raw-content acceptance gates for them.

## Reporting and operator recovery

The gate must provide a per-worker summary and retained machine-readable
selection record bound to its own run, commit and gate attempt. Show each
worker's effective outcome, actual origin attempt, reused/newly-executed state
and selected artifact identity where applicable.

A retained record explains selection; it cannot overrule the actual final
`CI` job outcome or acquire production authority on its own.

When selected evidence is missing, expired, ambiguous or invalid, keep `CI`
red and name the affected worker, expected origin and reason. Tell the operator
to rerun that worker, which also reruns dependent `CI`, or rerun all jobs.
A gate-only retry can recover a transient gate failure when the selected
producer evidence is valid; it cannot repair genuinely absent evidence.

Never silently fall back to an older receipt/artifact, invent a passing result
or dispatch test reruns automatically.

## Release and observation semantics

A successful retry-composed trusted `main` CI run retains normal eligibility
for authoritative `Main validation` (`ci-two-tier-v2`) and downstream Product Release.
Preserve exact-candidate, repository, push/main, completed-success and mainline-ancestry
trust checks. PR, manual and fork runs do not gain production authority.

**Superseded clause (#192):** The original requirement in this section that Product Release
execute fresh scale verification inside its own run/attempt is intentionally superseded by
[the two-tier CI and main validation plan](ci-verification-tiers-plan.md). Under #192,
unified `Main validation` authenticates the effective lower-tier CI acceptance (including
valid retry-composed workers), executes the moved 10,001-Person graph test once plus the
fresh 3-5-sample performance and rich UI cohort, and persists durable `main-qualification`
proof on `ci-health-data`; Product Release and scheduled metadata-only renewal consume
that durable `main-qualification` proof, while manual diagnostic rehearsal
(`release-verification.yml`) consumes a matching non-publishing `diagnostic-validation`
artifact (no more than seven days old) from a diagnostic `Main validation` run, and none
of them run scale suites themselves. Exact-source
verification, current effective-result validation, required coverage, signing/trust, and
anti-rollback safeguards remain unchanged.

CI acceptance and timing evidence are separate. A reused execution keeps
its original duration, outcome, artifact identity and observation identity.
It is not a new performance sample, and a retry-composed CI pass is not a
new complete same-attempt timing cohort. `Main validation` never treats reused lower-tier
workers as cohort samples and always records genuine fresh run/attempt/handoff identities
for every cohort sample.

Directly affected observers must distinguish reuse from actual execution,
refer back to original observations and avoid duplicate measurement inputs.
Preserve immutable historical failures and existing records. Do not backfill
old missing evidence as green, rewrite prior verdicts or change timing policy,
comparison eligibility or baseline rules. New actual executions remain subject
to the existing observation and qualification rules.

## Compatibility and delivery

The design applies to candidates containing the new workflow/receipt contract.
Rerunning an older workflow revision still uses that revision's behavior;
this change cannot retrofit receipts into already executed jobs.
Until implementation, a complete rerun remains the existing workaround.

Consumers must determine the applicable contract from authenticated source
identity, not allow an artifact to opt into different acceptance rules.
Unknown or incomplete provenance fails closed. Preserve historical-source
semantics rather than reinterpreting earlier attempts under the new contract.

No product-domain glossary entry is needed. No ADR is proposed: this is a
reversible CI execution policy, not a hard-to-reverse architectural commitment.

Keep this design as a pushed, unmerged Markdown-only documentation handoff
under [the documentation delivery contract](agents/documentation-handoff.md).
The returned handoff record supplies the immutable documentation commit and
exact file list. Integration ownership/destination can remain pending until
implementation begins.

Implementation must update directly affected operational testing guidance and
contracts together with the behavior. This design and its implementation reach
`main` together; do not merge a planning-only PR or publish implementation
tickets without the verified handoff. No implementation, workflow dispatch,
ticket creation, PR creation or merge is authorized by this design approval.

## Required verification for implementation

Use the existing non-UI CI/desktop-result contracts for deterministic acceptance
and refusal cases. Do not launch desktop automation on the shared workstation.
Required cases include:

| Case | Required result |
|---|---|
| Initial execution or full rerun succeeds | Accept all six workers with complete native evidence. |
| Filesystem-only retry succeeds | Reuse unchanged worker receipts; accept without new native uploads. |
| One native matrix partition retries successfully | Use its new receipt and the other partitions' preserved receipts; validate all complete selections. |
| Several partial retries succeed | Resolve effective contributions without losing or overwriting distinct matrix outputs. |
| Gate alone retries | Accept valid preserved evidence; do not request new tests. |
| A previously successful worker later fails or is cancelled, skipped, timed out or unfinished | Block despite an older pass or surviving artifact. |
| A rerun has no valid new receipt or upload | Block; do not retain its earlier usable contribution. |
| Selected artifact/receipt is missing, expired, duplicated, malformed or mismatched | Block with worker-specific recovery guidance; no older fallback. |
| Evidence belongs to another run, repository, commit, partition or impossible future attempt | Block even if all reported job conclusions are green. |
| Complete-looking evidence omits work, fails a scenario/companion or exceeds its source deadline | Preserve the existing failing verdict. |
| API access or provenance lookup fails | Block explicitly; do not guess execution origin. |
| Successful trusted-main retry reaches release planning | Retain normal eligibility and every existing release safeguard. |
| PR/manual/fork evidence reaches a release consumer | Preserve the existing production refusal. |
| Observation sees reused workers | Retain original identities/history and publish no duplicate timing sample or fabricated fresh cohort. |
| An older source is retried or observed | Retain its original contract and verdicts. |

Hosted verification must also exercise GitHub's real failed-job-only,
individual-matrix-worker and gate-only rerun behavior for the implementation
candidate, including preserved distinct outputs and exact artifact-ID downloads.
Synthetic fixtures alone do not prove GitHub's matrix-output retention behavior.
Obtain any required workflow-dispatch/rerun authorization separately; this
documentation task does not authorize those mutations.
