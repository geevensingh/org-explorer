# Native GitHub Actions CI, release qualification, and scale gates

**Status:** Implemented (#275-#280).

Use native GitHub Actions primitives across five focused workflows (`ci.yml`,
`release.yml`, `scale-verification.yml`, `release-verification.yml`, and
`installer-verification.yml`), single-hop `ci.yml` to `release.yml`
qualification with inline single-pass 10,000-Person scale verification,
generous native `timeout-minutes` watchdogs, and 10,000-Person-only C# p95
product-latency gates rather than custom CI-on-CI orchestration,
`ci-health-data` statistical cohorts, CAS queueing, whole-lane self-kill
cutoffs, or lower-tier PR millisecond cutoffs. Keep the four-layer WPF testing
pyramid and compile-time anti-flake contract in [the testing guide](../testing.md).

## Considered Options

- **Retaining `ci-health-data`, comparative cohorts, CAS queueing, observers,
  and retry-receipt composition:** Maintaining 3-to-5-sample comparative
  cohorts, `Main validation` durable CAS queueing (`MainValidationQueue.ps1`),
  observer workflows (`lane-health.yml`, `non-ui-cohort-history.yml`), signed
  cleanup-warning provenance, and `ci-two-tier-v2` retry-receipt composition
  made CI tooling larger than `src/` while failing to resolve underlying suite
  flakes and waits.
- **PR path filtering to stay within ten minutes:** Skipping required suites on
  PRs weakens merge confidence across coupled workflow, persistence, and WPF
  surfaces; lean deterministic suites achieve sub-10-minute end-to-end PR
  checks without conditional skips.
- **Custom whole-lane wall-clock self-kill cutoffs and a Win32 PowerShell job
  scheduler:** Enforcing `420 s`, `660 s`, `900 s`, and `2000 s` whole-lane
  cutoffs in `Run-CiLane.ps1` and scheduling companions through
  `CoreContracts.ps1`'s Win32 job-object queue turned ordinary hosted-runner
  variance into terminal Attempt-1 failures; native `timeout-minutes` watchdogs
  and sequential `eng/Test-Contracts.ps1` bound deadlocks without false
  capacity failures.
- **Keeping hard millisecond product-latency gates on 2-Person PR tests:**
  Hard `1,000 ms` and `2 s` wall-clock assertions on tiny PR fixtures measured
  hosted Windows runner scheduling noise rather than application regressions;
  PR suites assert deterministic causality while blocking product-latency gates
  live exclusively at 10,000-Person scale.

## Consequences

- Single-pass 10,000-Person scale (`scale-verification.yml`, invoked via
  `workflow_call` from `release.yml`, nightly on `main`, and manually on any
  pushed branch) trades automated cross-commit relative regression blocking for
  predictable release latency and lower runner cost; C# hard p95 ceilings
  (<= 1,000 ms non-UI, <= 1,500 ms UI) remain blocking while sub-ceiling drift
  is inspected through `$GITHUB_STEP_SUMMARY` and 14-day JSON/TRX artifacts.
- Native `concurrency: { group: org-explorer-production-release, cancel-in-progress: false }`
  coalesces rapid `main` merges instead of sequentially qualifying every
  intermediate commit; `Resolve-NewestQualifiedMainCandidate` on `workflow_run`
  and once-daily `schedule` sweeps recovers the newest qualified first-parent
  `main` commit strictly ahead of the last published **Release version** and
  evaluates ADR `0009`'s deterministic `Get-ReleasePlan` over the accumulated
  range.
- Every PR and `main` push runs all eight parallel required workers (`core`,
  `filesystem`, `contracts`, `desktop-xaml`, and four `Desktop smoke (*)`
  journeys) plus the trivial `CI` aggregator with zero PR path filtering,
  achieving <= 10 minutes end-to-end through deterministic, thin suites and
  failure-only 14-day diagnostic artifacts.
- Manual `workflow_dispatch` on `geevensingh/org-explorer` `refs/heads/main`
  provides an emergency `skip_scale` bypass requiring a single-line
  `hotfix_reason`; it preserves every ADR `0006`/`0009` guardrail (trusted
  `main`-push `ci.yml`, first-parent mainline ancestry, anti-rollback,
  project-key signing, and SHA-256 verification) while recording honest
  `scaleVerified: false` and `hotfixReason` provenance in
  `release-provenance.json` and the GitHub Release body.
- Once-daily scheduled metadata renewal (`17 9 * * *` UTC) preserves the
  14-day signed manifest validity and <= 7-day renewal window and authenticates
  original qualification strictly through the GitHub Actions API using a single
  current-layout `Assert-TrustedCi` (eight workers plus `CI`) and a
  single-schema renewal verifier (original `ci.yml` plus original `release.yml`
  `plan`/`publish` and `scale` jobs matching `scaleVerified`) with zero
  `ci-health-data`, zero historical `ci.yml` blob-SHA switch, and zero legacy
  renewal branches; legacy or incomplete provenance fails closed and requires
  shipping a new product release, while scheduled sweeps first recover any
  coalesced qualified `main` candidate via `Resolve-NewestQualifiedMainCandidate`.
