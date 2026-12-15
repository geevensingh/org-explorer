# Release, nightly and manual verification

[Return to Testing](../testing.md).

For hosted nightly/manual dispatch, exact-candidate release gates, and
secret-free rehearsal, use this reference. Read
[scale verification](scale-verification.md) for the 10,000-Person jobs and
[release operations](../releasing.md) for signing, versioning, and publication
prerequisites.

## Nightly and manual execution

Three workflows support scheduled or manual hosted runs outside normal PR CI:

- **Scale verification (`.github/workflows/scale-verification.yml`):** runs
  nightly on `main` (`17 7 * * *` UTC) and on manual `workflow_dispatch` against
  any pushed branch or exact 40-character SHA. Nightly and manual runs use only
  `permissions: { contents: read }`, carry zero signing secrets, never publish,
  and surface failures natively with `$GITHUB_STEP_SUMMARY` latency tables and
  14-day artifacts:

```powershell
gh workflow run scale-verification.yml --repo geevensingh/org-explorer --ref YOUR_PUSHED_BRANCH
# Optional: -f candidate=FULL_40_CHARACTER_SHA
```

- **Product release rehearsal (`.github/workflows/release-verification.yml`):**
  standalone manual `workflow_dispatch` on any pushed branch (`timeout-minutes: 15`,
  `permissions: { contents: read }`, zero prerequisite scale run ID, zero
  production secrets). Runs the seven offline release/trust-lifetime contract
  suites plus `.\eng\Test-ReleaseCandidate.ps1 -Candidate $candidate`
  (ephemeral P-256 packaging, signing, due metadata-renewal rehearsal,
  production-trust isolation, and verified cleanup), uploading 14-day JSON
  evidence (`secret-free-release-evidence-<run_id>-<run_attempt>`):

```powershell
gh workflow run release-verification.yml --repo geevensingh/org-explorer --ref YOUR_PUSHED_BRANCH
# Optional: -f candidate=FULL_40_CHARACTER_SHA
```

- **Isolated Windows installer (`.github/workflows/installer-verification.yml`):**
  runs on packaging/installer-relevant PR paths and manual `workflow_dispatch`
  (`timeout-minutes: 20`, 7-day artifacts). Does not replace `CI` or publish
  releases.

## Active pre-publication integration

**Product release** (`.github/workflows/release.yml`) runs strictly on
`geevensingh/org-explorer` `refs/heads/main` inside one non-cancelling
concurrency group (`org-explorer-production-release`,
`cancel-in-progress: false`; ignored non-qualifying `workflow_run` events
isolate into `org-explorer-production-release-ignored-<run_id>`):

1. **Direct `workflow_run`** from passing `main`-push `Continuous integration`
   (`ci.yml`): `plan` authenticates the triggering `ci.yml` run via single
   current-layout `Assert-TrustedCi` (eight workers + `CI`), checks first-parent
   mainline ancestry and anti-rollback ordering, calls
   `Resolve-NewestQualifiedMainCandidate` to recover any newer coalesced
   qualified `main` commit, and computes deterministic ADR `0009`
   `Get-ReleasePlan`. Non-product merges exit cleanly as `publish=false`
   (`No release published - expected no-op`).
2. **Inline reusable `scale` job:** when `publish == 'true'` and
   `skip_scale != 'true'`, `release.yml` calls `./.github/workflows/scale-verification.yml`
   with `permissions: { contents: read }` and zero signing secrets.
3. **Authenticated `publish` job (`needs: [plan, scale]`):** guarded by
   `!cancelled()` and either `needs.scale.result == 'success'` or emergency
   `skip_scale == 'true' && needs.scale.result == 'skipped'`. Re-authenticates
   `Assert-TrustedCi`, mainline order, baseline, and `Assert-ReleaseScaleJobs`,
   supports retry-aware `patch`/`minor` version advancement on `run_attempt > 1`
   if a prior failed attempt reserved a tag for the same candidate, signs with
   `ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8`, verifies embedded trust and SHA-256
   digests, and promotes a verified draft.
4. **Emergency `workflow_dispatch`** on `refs/heads/main`: accepts `ci_run_id`,
   `ci_run_attempt` (default `'1'`), optional `candidate`, and optional
   `skip_scale: true` with a required single-line `hotfix_reason`, recording
   honest `scaleVerified: false` + `hotfixReason` in `release-provenance.json`
   and the GitHub Release body while preserving every ADR `0006`/`0009` gate.
5. **Once-daily `schedule` (`17 9 * * *` UTC on `main`):** first recovers any
   coalesced qualified product release via `Resolve-NewestQualifiedMainCandidate`;
   when `needs.publish.result != 'success'`, `renewal-plan` -> `renew-metadata`
   evaluates the **14-day** signed manifest validity window (renewing at `<= 7`
   days remaining or after expiry) with zero scale execution, authenticating
   original qualification strictly via the GitHub Actions API
   (`Assert-RenewalOriginalQualification`).

Local release, trust-lifetime, icon, and publish-isolation verification runs
sequentially without WPF or network publication via:

```powershell
.\eng\Test-Contracts.ps1
```

All publication-effect tests use controlled fake GitHub responses and local Git
repositories; real scale, native desktop, and installer verification stay
hosted only. See [release operations](../releasing.md) for owner key
provisioning and renewal recovery policy.
