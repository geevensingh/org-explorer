# Two-tier CI and main validation plan

Status: approved design; implementation is not part of this documentation change.

Reconciled against fetched `main` at
`b120590e35e34385898a1e18173652f835c4cb3c`. The owner approved the decisions
below, including preservation of the subsequently merged CI-retry policy.
The [Testing strategy](testing.md) and its references describe current execution
until the implementation and corresponding documentation updates land together.

## Goal and boundaries

Separate merge-required regression checks from complete mainline qualification.
Make one unified main-validation workflow own higher-tier scale/performance
execution and cohort evaluation. Product release consumes its qualification;
release does not run additional scale/performance suites.

The two tiers are different workloads, not different standards for a passing
assertion. Preserve existing product latency targets, source-specific timing
policies, deadlines, complete selections and truthful failure evidence.

In this plan, **lower-tier CI** means the required PR/main regression checks.
**Main validation** means the unified higher-tier workflow, including its
diagnostic nightly/manual entry points. **Qualification** is authenticated proof
that a particular main candidate passed its required upstream checks and complete
higher-tier evaluation. A timing observation or successful diagnostic run is
not production qualification.

These are verification terms, not changes to the product domain glossary.

## Approved coverage and triggers

### Lower-tier CI

- Keep the existing required logical lanes: core/workflow/view-model,
  filesystem, ordinary desktop smoke and high-resolution desktop smoke.
  Keep both native partition pairs, their assertions and their current limits.
- Move only
  `ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap`
  out of the lower-tier selection. Run that existing 10,001-Person correctness
  test in the higher tier instead; do not delete, weaken or rewrite its proof.
- Keep the remaining graph/import cases, smaller real-file timing checks,
  responsiveness/durability regressions and runner/CI contracts merge-required.
  A contract test for a scale runner is not the full scale workload.
- Use explicit, disjoint tier selections. Prove that the moved case is absent
  below and present above, and that no other currently required case disappears.
- Preserve the stable required `CI` check and its failed-job-only retry semantics.
  Changing the tier selector must retain source-bound selection identity; old
  receipts cannot be relabelled as evidence for another selection.

### Higher-tier main validation

Run the moved graph test once per higher-tier validation, separately from
statistical samples. Retain the complete existing cohort: three independent
samples, with fourth and fifth samples only when the existing policy requests
them. Each sample retains:

- The complete `Category=Performance` real-file 10,000-Person workload.
- Both isolated rich WPF workers, every scenario/phase and the strict union.
- The prefix's actual published snapshot handoff, the tail's public Join and
  independent reopen, rather than a substituted or reseeded fixture.
- Existing latency series, current/frozen context, profiles, notes, photos,
  mutations, imports, delivery, rendering and lifecycle assertions.
- Source-bound setup-through-cleanup budgets, native isolation and diagnostics.

Do not replace repeated cohort measurement with one successful release sample.
Do not extend a failed/incomplete cohort merely to obtain replacement greens.

| Entry | Lower-tier relationship | Higher-tier work | Authority |
|---|---|---|---|
| PR CI | Required for merge | Not automatic | Merge acceptance only |
| Main push | Successful lower-tier CI for that exact commit is a prerequisite | Moved graph test and complete 3-5-sample cohort | May qualify that candidate for production |
| Nightly | Observe the current main candidate through the unified path | Same higher-tier workload, even if main is unchanged | Diagnostic; no production or main-push reference authority |
| Manual | Any explicitly selected pushed branch/candidate | Same higher-tier validation path | Diagnostic; no production or main-push reference authority |

Every main commit remains in scope, including documentation/test-only changes.
A lower-tier failure already rejects that candidate; it must not be reported
as a successful higher-tier validation when expensive work consequently does
not run. Nightly/manual execution cannot manufacture the missing prerequisite
or promote its own result into main-push qualification.

Keep one orchestration path for full workloads. Replace independent automatic
cohort orchestration and the separate scale-only nightly path; preserve their
intended work in main validation rather than running them again alongside it.
Manual bridges may delegate to the unified workflow, not duplicate its commands.

## Queueing and publication order

Retain every eligible main candidate. A newer main commit does not cancel,
supersede or silently replace an older unfinished candidate. Preserve one active
cohort at a time and the existing permitted parallelism within a sample.
Ordinary CI may continue to run independently.

This deliberately accepts queueing latency. Implement the queue contract
explicitly: a concurrency setting that replaces pending work is not sufficient.
Queue capacity, failed admission and unfinished work must remain visible.
Nightly/manual work must not cancel or displace pending main candidates.

Qualification and release ordering use actual mainline ancestry, not workflow
completion timestamps. If A qualifies while its descendant B is pending or
fails, A remains eligible. If A fails and B subsequently qualifies, B can ship
without making A pass first. A release must never roll back an already-published
newer product revision, even if an older validation finishes late.

## Acceptance, comparisons and evidence

### Verdicts

Required correctness failures, missing/incomplete evidence, required skips,
cancellation, timeout, hard-limit violations and policy-qualified serious
performance regressions block qualification. Retain the existing serious-relative
comparison rules; do not introduce new thresholds or reinterpret old outcomes.

Complete the three samples and any policy-requested fourth/fifth samples before
qualification. Optional samples that were not requested are not missing required
work. An entirely skipped cohort records nonexecution, never measurements,
qualification or a new reference.

Yellow health or an unavailable compatible historical comparison baseline is
visible and nonblocking under the existing policy. This does not excuse missing
candidate evidence, incompatible required worker identity or incomplete samples.
Do not display an inconclusive comparison as healthy or manufacture a baseline.

Preserve all original failures, cancellations, skips, partial work, raw
measurements, pinned comparison inputs and immutable history. Main-push
qualification remains the authoritative source for eligible main references;
diagnostic observations do not acquire that authority by using the same workflow.

### Lower-tier retries are not cohort samples

Preserve the accepted [CI rerun design](ci-rerun-design.md). Lower-tier acceptance
may combine successful workers from different attempts of the same repository,
workflow run and candidate, subject to its effective-result rules:

- Require explicit worker receipts carrying actual producer attempts and artifact
  identities; validate the corresponding complete selections, policies and limits.
- A rerun replaces that worker's previous contribution. An earlier pass must not
  hide a newer failure, skip, cancellation or unfinished result.
- Reject cross-run/cross-commit reuse and missing, expired, ambiguous or mismatched
  evidence. A receipt cannot override the current dependency outcome.

Do not extend this reuse mechanism to fabricate a fresh cohort. Reused lower-tier
workers are not new timing samples, and retry-composed CI is not a complete
same-attempt higher-tier execution. Preserve genuine execution/run/attempt
identity for every cohort sample and native handoff. Preserve original failures
when performing an explicitly requested rerun; do not silently substitute samples
from other attempts or cherry-pick passing receipts.

### Upstream qualification

Main validation must authenticate the lower-tier source and emit verifiable
qualification only after all required higher-tier work and evaluation succeed.
Bind the proof to the repository, exact candidate, trusted workflow/source,
source run and consuming/producer attempts as applicable, accepted selections,
source policies, complete cohort decision and evidence identities.

A workflow-level success flag or arbitrary candidate-supplied JSON is not enough.
Reject diagnostic, stale, mismatched, partial or substituted proof, and do not let
an earlier receipt override a currently failing source execution.

Retain durable authenticated qualification/provenance independently of ordinary
30-day Actions diagnostic artifacts. Define its issuance, authenticity and
completeness checks as part of implementation; compact numeric trend records are
not a substitute. Raw evidence expiry must not erase the original qualification
of already-published unchanged binaries. Missing verifiable qualification stays
an explicit blocker, not an instruction to run hidden tests in release.

## Release, renewal and rehearsal

### Product publication

Trigger production release from successful authoritative main validation, not
from lower-tier CI alone. Consume that source's exact candidate and verifiable
qualification, including its lower-tier acceptance and complete cohort outcome.
Only main-push qualification authorizes production; manual/nightly success does
not.

Remove product release's separate performance/scale execution and assumptions
that qualification artifacts were produced by the release run itself. Replace
those assumptions with explicit upstream source/evidence validation. Preserve
product-impact planning, mainline/version ordering, owner trust, controlled
secrets, packaging, signing, integrity checks and publication safeguards.
Release no-ops do not imply that validation ran.

### Metadata-only renewal

Reuse the unchanged binaries' original successful qualification. Continue to
verify exact product identity/bytes, original provenance, trust and renewed
metadata. A controller revision is not the product revision. Changed application
binaries require new main qualification, not a renewal exemption.

Do not depend on old raw Actions artifacts remaining available forever. Preserve
the durable binding between the published binaries and original qualification.
For existing releases, retain the actual original qualification source; do not
relabel historic release-run proof as a new main-validation run. If that original
proof cannot be authenticated, fail explicitly with an actionable migration
blocker rather than inventing acceptance or running scale inside renewal.

### Diagnostic packaging/signing rehearsal

Keep genuine ephemeral-key packaging/signing and production-trust isolation.
Consume matching successful diagnostic higher-tier evidence through the unified
path rather than run a second scale suite in the rehearsal/release flow.
This proof remains non-publishing; it cannot be upgraded into production
qualification. Preserve existing non-UI release contracts and controlled external
effects.

## Reconciliation with current source

The initial investigation used `56b0f67f27def855726a095c29f1e50508bcc8fb`.
Fetched-main preflight found it two commits behind. The clean, task-owned branch
was fast-forwarded and preflight passed at
`b120590e35e34385898a1e18173652f835c4cb3c`, with no divergence or local commits
discarded.

The owner explicitly reconciled the newly merged changes:

- Preserve failed-job-only lower-tier receipt acceptance from the CI rerun
  design. It does not permit composed/reused cohort samples.
- Preserve the strengthened rich Import assertions for the reviewed batch's
  identity and actual applied completion, not just control enabled/disabled state.
- Preserve skipped automatic cohorts as nonexecution, without measurements or
  qualification.
- Intentionally replace the old requirement for fresh scale in the release's
  own run/attempt. That exception supersedes the corresponding preservation
  language in the earlier CI rerun design and the current
  [release execution contract](testing/release-and-manual.md).
  It does not waive exact-source verification, current effective-result
  validation, required coverage or durable evidence.

Update the earlier documents together with implementation so that this explicit
policy change does not leave conflicting operational instructions.

## Implementation sequence

1. **Define and prove tier selection.** Move the one graph case into the higher
   tier without losing any other required lower-tier case or runner contract.
   Preserve source-bound acceptance/receipt identity and current budgets.
2. **Build unified main validation.** Connect successful main-push CI to the exact
   candidate, graph check and full cohort. Add the complete aggregate verdict,
   non-superseding bounded queue, nightly/manual diagnostic entry points and
   truthful observation/history adapters. Keep reference eligibility separate.
3. **Implement upstream qualification consumption.** Establish durable
   authenticated proof and update publication, renewal and rehearsal consumers.
   Preserve effective lower-tier retry results and distinct fresh cohort identity.
   Account explicitly for existing releases and unavailable historic proof.
4. **Cut over without duplicate or ungated publication.** Coordinate the old
   cohort/nightly/release paths with the new validator and publisher. In-flight
   old runs must not bypass the new source gate or keep issuing duplicate scale
   work after cutover. Never publish merely to test the wiring.
5. **Verify and deliver together.** Update the affected test-placement,
   CI/artifact, scale/cohort, retry, release/manual and release-operations
   documentation with the implemented behavior. Keep the approved plan and
   implementation integrated until both are ready for joint main delivery.

These are implementation work areas, not pre-authorized tickets, separate
main-targeting documentation merges or a requirement to create stacked PRs.

## Verification requirements

Use focused non-UI contracts locally and hosted Windows for native evidence.
Do not run desktop automation on a shared workstation without separate approval.

- Show disjoint tier coverage, retained required lower-tier workers and successful
  failed-job-only retry composition. Reject a newer failed producer despite an
  older passing receipt, cross-run reuse and expired/mismatched evidence.
- Exercise three-sample completion, policy-requested extension, absolute failures,
  serious-relative blocking, nonblocking comparison uncertainty and truthful
  skipped/failed observations. Never replace failed samples with spare greens.
- Preserve the full real-file/native workload, all assertions and safety limits,
  including the actual prefix/tail handoff and reviewed Import completion.
- Observe every queued main candidate without replacement; cover out-of-order
  completion, failed ancestors, newer pending candidates and publication rollback
  refusal. Verify that manual/nightly results cannot publish or grant references.
- Prove exact-source upstream qualification and refusal of missing, diagnostic,
  forged, stale, mismatched or currently failing source evidence.
- Prove product release and renewal do not invoke performance/scale runners.
  Exercise durable original proof after raw artifact expiry, unchanged-binary
  renewal, missing historic proof, and ephemeral diagnostic rehearsal isolation.
- Verify cutover and the complete hosted main-validation-to-release-consumer
  contract without using a production publication as a test.

## Documentation delivery

This plan is the approved documentation baseline for later specification and
implementation. Its producer supplies the verified documentation handoff
separately, with the immutable source/base/documentation SHAs and exact file list;
the document does not attempt to embed its own commit hash.

Keep its pushed source branch reachable and unmerged into main until matching
implementation is delivered. A subsequent coordinator must verify and incorporate
that handoff before implementation or child dispatch, establish the integration
owner/destination, and follow [Documentation handoff](agents/documentation-handoff.md).
No product domain glossary changes or additional ADR are needed for this plan.
