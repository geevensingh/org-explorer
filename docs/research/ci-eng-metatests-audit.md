# Audit of `.github/workflows/`, `eng/`, and `tests/*.ps1`

**Issue:** [#263](https://github.com/geevensingh/org-explorer/issues/263) (for Wayfinder map [#262](https://github.com/geevensingh/org-explorer/issues/262))  
**Repository / Revision audited:** `geevensingh/org-explorer` @ `df82646f` (`research/ci-eng-metatests-audit`, branched from `main`)  
**Live telemetry sampled:** 5 passing `ci.yml` `core` runs (`49353325603` att 1, `49348880818` att 1, `49348833885` att 3, `49243911530` att 2, `49215767490` att 4) and the latest 10 published GitHub Releases (`v0.1.14`–`v0.1.23`) plus the `ci-health-data` branch tree.

---

## Executive Summary

Across `.github/workflows/` (10 files, **1,915** physical lines), `eng/` (50 `.ps1` + 7 `.json` = 57 files, **19,982** lines), and `tests/*.ps1` (45 files, **22,857** lines), the repository carries **112 files totaling 44,754 physical lines** of CI/CD orchestration, health-database machinery, and PowerShell meta-tests — **2.51x the size of `src/` (17,832 lines)**.

1. **65.9% of the estate (70 files, 29,486 lines)** exists purely for self-referential CI infrastructure — `ci-health-data` / 3–5-sample cohorts / durable mainline queueing (`c`: 38.9%), `ci-two-tier-v2` retry-receipt composition & lane-health observers (`d`: 15.0%), and cleanup signing/provenance + whole-lane wall-clock budget enforcement (`e`: 11.9%).
2. **Only 31.0% (34 files, 13,872 lines)** guards product invariants: ADR 0006/0009 release/signing/versioning/compatibility contracts (`a`: 23 files, 13,132 lines — of which ~4,300 lines are themselves `MainValidation`/`ci-health-data` gate plumbing) and Windows packaging/installer verification (`b`: 11 files, 740 lines). Repository/doc/baseline governance (`f`) accounts for the remaining **3.1% (8 files, 1,396 lines)**.
3. **In PR `core`, 90.7% of all step work is PowerShell meta-tests, not product tests.** Across 5 recent passing `core` runs, `dotnet restore` + `dotnet test tests\OrgExplorer.Core.Tests` accounts for **99.6s median** (9.3% of 1,065.8s sum-of-medians step work), while the **22 PowerShell companions in `eng/CoreContracts.ps1` consume 966.2s sum-of-medians** (784.9s–1,047.0s per run across 4 parallel `pwsh` workers, pushing wall-clock to 343–418s against a 420s ceiling). Retiring the 10 infrastructure companions eliminates **609.0s median (63.0%)** immediately; stripping `ci-health-data` fixtures from the 4 surviving Release companions saves another **~120–145s**; and fixing `ImplementationBaseline.Tests.ps1`'s 26-process spawn pattern saves another **~85–90s**.
4. **Clean retirement removes 65 entire files (28,647 lines, 64.0%) outright**, and trimming the 24 simplified files removes another **~5,100–5,600 lines**, yielding a minimal surviving core of **~47 files (+1 lean scale workflow) / ~10,500–11,100 total lines (~75–76% reduction)** — shrinking `eng/` + `.github/workflows/` from **21,897 lines to ~5,800–6,300 lines (~0.34x of `src/`)** while preserving every sacred invariant in ADR 0006, ADR 0009, automatic `main` releases + metadata renewal, Windows installer verification, and 10K-Person scale verification.
5. **Cutover risk is lower than expected because `v0.1.23` (current `Latest`) is already decoupled from `ci-health-data`.** Live GitHub Release provenance confirms `v0.1.23` (published `2026-12-13T22:14:48Z`) was published via `manual-ci-dispatch` (`mainValidationRun: false`), so scheduled metadata renewal of `Latest` does not require `ci-health-data` today.

---

## 1. Category Summary (Exact Physical Line Counts)

Physical line counts were measured with `[IO.File]::ReadAllLines($path).Length` and match the map #262 baseline (`1,915 + 19,982 = 21,897` for workflows + `eng/`, `22,857` for `tests/*.ps1`).

| Cat | Domain Guarded / Executed | Workflows | `eng/` (`.ps1` + `.json`) | `tests/*.ps1` | Total Files | Total Lines | Share |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **(a)** | ADR 0006/0009 product release, signing, versioning, compatibility contracts | 2 (254L) | 13 (6,793L) | 8 (6,085L) | **23** | **13,132** | **29.3%** |
| **(b)** | Windows packaging & installer verification | 1 (114L) | 4 (254L) | 6 (372L) | **11** | **740** | **1.7%** |
| **(c)** | `ci-health-data` / timing cohorts / reference promotion / durable mainline queue | 4 (994L) | 14 (7,944L) | 10 (8,490L) | **28** | **17,428** | **38.9%** |
| **(d)** | `ci-two-tier-v2` retry-receipt composition & lane-health observers | 2 (377L) | 8 (2,118L) | 6 (4,219L) | **16** | **6,714** | **15.0%** |
| **(e)** | Cleanup signing/provenance & whole-lane wall-clock budget enforcement | 1 (176L) | 14 (2,425L) | 11 (2,743L) | **26** | **5,344** | **11.9%** |
| **(f)** | Repository / documentation / baseline governance checks | 0 (0L) | 4 (448L) | 4 (948L) | **8** | **1,396** | **3.1%** |
| **Total** | **All audited CI/tooling/meta-test files** | **10 (1,915L)** | **57 (19,982L)** | **45 (22,857L)** | **112** | **44,754** | **100.0%** |

> **Hybrid note on Category (a):** Several Category `(a)` files (`eng/ReleaseGates.ps1`, `eng/Invoke-Release.ps1`, `eng/ReleaseArtifacts.ps1`, `eng/ReleaseRenewal.ps1`, and `tests/Release.{Gates,Publication,Renewal,Workflow}.Tests.ps1`) guard product release/renewal invariants *through* `MainValidation` and `ci-health-data`. Roughly **4,100–4,600 lines** inside Category `(a)` vanish when `MainValidation` / `ci-health-data` are retired.

---

## 2. Complete Primary-Source File Inventory (All 112 Files)

### Category (a) — ADR 0006/0009 Release, Signing, Versioning & Compatibility Contracts (23 files, 13,132 lines)

| File | Lines | Primary-Source Role & Key Entrypoints | Retirement Fate |
| --- | ---: | --- | --- |
| `.github/workflows/release.yml` | 185 | Production `Product release` (`plan` → `publish`) + scheduled metadata renewal (`renewal-plan` → `renew-metadata`). Currently triggers on `workflow_run: [Main validation]`, 2-hourly cron sweep, and manual `workflow_dispatch` (`ci_run_id`). | **Simplify** (~110L): trigger directly on `workflow_run: [Continuous integration]` (`main` push) + daily renewal cron + manual dispatch. |
| `.github/workflows/release-verification.yml` | 69 | Reusable secret-free release & renewal rehearsal (`workflow_call`); currently runs 7 `Release.*.Tests.ps1` scripts then `eng/Test-ReleaseCandidate.ps1` gated on a diagnostic `Main validation` run ID. | **Simplify** (~45L): drop mandatory `diagnostic_validation_run_id` Main validation gate. |
| `eng/compatibility-contracts.json` | 52 | ADR 0009 tracked Compatibility contract manifest (`schemaVersion: 1`, 10 contracts: `import.schema`, `packaging.identity`, `update.protocol`, `update.settings`, `update.trust`, `workspace.{favorites,note,settings,snapshot,sqlite}`). | **Keep intact** (52L) |
| `eng/CompatibilityContracts.ps1` | 1,438 | ADR 0009 live source verification (`Get-LiveCompatibilityContracts`, `Assert-CompatibilityContracts`), manifest diffing, coverage checks, and PR guardrail (`Assert-ReleasePrGuardrail`). Depends only on `ReleaseVersioning.ps1`. | **Keep intact** (1,438L) |
| `eng/ReleaseVersioning.ps1` | 1,149 | ADR 0009 Release intent filename/schema validator (`Read-ReleaseIntent`, `Assert-ReleaseIntentsInTree`), Git batch object/tree diff reader, and semver resolver (`Resolve-ReleaseVersionDecision`). Zero external script dependencies. | **Keep intact** (1,149L) |
| `eng/ReleaseSigning.ps1` | 134 | ADR 0006 P-256 ES256 key validation (`Assert-ReleaseTrustJson`, `Open-ReleasePublicKey`, `Open-ReleaseSigningKey`) and 14-day signed manifest creation (`New-SignedReleaseManifest`). Zero external script dependencies. | **Keep intact** (134L) |
| `eng/Release.ps1` | 689 | Release facade & planner: dot-sources the 8 release modules, computes `Test-ProductImpact`, `Get-ShippedResources`, `Get-MainlineRevisionOrder`, `Assert-ReleaseMainlineOrder`, `Get-ReleasePlan`, `Write-ReleasePlanSummary`. | **Simplify** (~640L): remove `MainValidation` summary wording and `LaneHealth`/`MainValidation` transitive dot-source via `ReleaseGates.ps1`. |
| `eng/ReleaseArtifacts.ps1` | 515 | Archive hygiene (`Assert-ReleasePayload`), inventory hashing (`Get-ReleaseInventory`, `Assert-ReleaseInventory`), `versionDecision` & provenance validation (`New-ReleaseProvenance`). | **Simplify** (~380L): drop `ci-health-data` `main-qualification-v1` creation path; keep read-only tolerance if inspecting legacy releases. |
| `eng/ReleaseGitHub.ps1` | 392 | GitHub Release API (`Invoke-ReleaseApi`, `Assert-TrustedCi`, `Assert-TrustedMainCi`, `Get-ReleasePublicationState`, `Get-PublishedReleaseProvenance`, `Get-ReservedReleaseVersions`, `Format-ReleaseHighlights`, `Publish-Release`). | **Simplify** (~320L): update `Assert-TrustedCi` job names for simplified `ci.yml`; collapse `Publish-Release` dual parameter sets (`MainValidation` vs `ManualCiDispatch`) into direct trusted-CI publication. |
| `eng/ReleaseRenewal.ps1` | 459 | ADR 0006 14-day signed metadata renewal without binary rebuild (`Read-ReleaseAuthorization`, `Get-MetadataRenewalPlan`, `Assert-OriginalPackageTrust`, `New-MetadataRenewalArtifacts`, `Assert-RenewalArtifacts`, `Assert-RenewalSnapshot`, `Publish-MetadataRenewal`). | **Simplify** (~340L): replace `ci-health-data` `main-validation` original-qualification verification with direct trusted-CI provenance check; keep legacy tolerance. |
| `eng/MetadataRenewalContext.ps1` | 94 | Loads `Get-MetadataRenewalContext` (downloads embedded trust from original `sourceSha`, checks `releases/latest`, verifies renewal controller CI) and `Receive-OriginalRelease`. | **Simplify** (~75L): drop `-HistoryRemote` / `ci-health-data` plumbing. |
| `eng/Invoke-MetadataRenewal.ps1` | 79 | Scheduled `release.yml` renewal CLI (`-Mode Plan|Publish`). | **Simplify** (~65L): drop `-HistoryRemote` / `ci-health-data` params. |
| `eng/Invoke-Release.ps1` | 522 | Production `release.yml` Plan/Publish CLI. Currently has 3 branches: `workflow_run` (reads `ci-health-data`), `schedule` (sweeps pending `main-qualification` on `ci-health-data`), and `workflow_dispatch` (authenticates directly against `ci.yml`). | **Simplify** (~240L): unify on direct `ci.yml` main-push authentication (already proven by `workflow_dispatch`); drop `Open-HealthHistory`, `Resolve-ReleaseNonPublishingMainValidation`, and `Select-PendingQualifiedMainCandidate`. |
| `eng/ReleaseGates.ps1` | 1,117 | **Hybrid (a)/(c):** dot-sources `LaneHealth.ps1` + `MainValidation.ps1` (lines 12–16). ~1,000L authenticate `ci-health-data` qualification records (`Assert-ReleaseUpstreamQualification`, `Resolve-ReleaseNonPublishingMainValidation`, `Select-PendingQualifiedMainCandidate`, `Assert-ReleaseRehearsalQualification`, `Assert-RenewalOriginalQualification`). Only ~90L (`Assert-ManualReleaseDispatchRun`, `Assert-ReleaseManualCiQualification`) authenticate direct `ci.yml` runs. | **Simplify heavily** (~120L, or fold into `ReleaseGitHub.ps1`): delete all `LaneHealth`/`MainValidation`/`ci-health-data` gating. |
| `eng/Test-ReleaseCandidate.ps1` | 153 | Secret-free rehearsal: builds ephemeral P-256 trust, packages with `Package-Windows.ps1`, signs manifest + tests metadata renewal + verifies production trust isolation and cleanup. Currently blocked on `-DiagnosticValidationRunId`. | **Simplify** (~115L): remove `Assert-ReleaseRehearsalQualification` / diagnostic Main validation gate. |
| `tests/Release.Tests.ps1` | 1,616 | Core ADR 0006/0009 contract suite: `Test-ProductImpact`, `Open-ReleaseSigningKey`, `New-SignedReleaseManifest`, Release intent parser/resolver, `CompatibilityContracts`, and **live `Assert-ReleasePrGuardrail -Root $root -FromCiEnvironment` (line 194)**. | **Keep intact** (1,616L) |
| `tests/Release.Payload.Tests.ps1` | 33 | Verifies `Assert-ReleasePayload` rejects Workspace/fixtures/keys/PDBs/test DLLs/path traversal while allowing `System.Private.CoreLib.dll`. | **Keep intact** (33L) |
| `tests/Update.Trust.Tests.ps1` | 28 | Loads compiled `OrgExplorer.Desktop.dll` bytes, verifies zero test markers leaked, and checks `OrgExplorer.UpdateTrust.json` SHA-256 matches config. | **Keep intact** (28L) |
| `tests/Update.TrustLifetime.Tests.ps1` | 45 | Compiles a synthetic DLL with `csc.dll` and verifies `Assert-OriginalPackageTrust` + `Update.Trust.Tests.ps1` release file locks immediately for same-process `Remove-Item`. | **Keep intact** (45L) |
| `tests/Release.Publication.Tests.ps1` | 1,661 | Tests `Publish-Release`, `Assert-ReleaseInventory`, `versionDecision` provenance, GitHub Release highlights (ADR 0009), manual CI dispatch, and `ci-health-data` `upstreamQualification`. | **Simplify** (~900L): delete `ReleaseQualificationFixture.ps1` / `ci-health-data` bare-Git fixture scaffolding (~760L). |
| `tests/Release.Renewal.Tests.ps1` | 690 | Tests ADR 0006 metadata renewal plan, unchanged-binary enforcement, Release intent isolation, and `ci-health-data` `originalQualification` checks. | **Simplify** (~380L): delete `ci-health-data` / `MainValidation` renewal branches (~310L). |
| `tests/Release.Gates.Tests.ps1` | 730 | ~85% tests `MainValidation`/`ci-health-data` upstream & diagnostic rehearsal gates; ~15% (lines 657–727) tests `Assert-ReleaseManualCiQualification`. | **Simplify heavily** (~120L): keep only direct `ci.yml` trusted-main push gate tests. |
| `tests/Release.Workflow.Tests.ps1` | 1,282 | Tests workflow trigger topology (lines 207–270 hardcode `Main validation`, `lane-health.yml`, `non-ui-cohort-history.yml`), `Invoke-Release.ps1`, `Invoke-MetadataRenewal.ps1`, and `Test-ReleaseCandidate.ps1`. | **Simplify** (~450L): remove `MainValidation`/queue/cohort topology & `ci-health-data` fixture orchestration (~830L). |

### Category (b) — Windows Packaging & Installer Verification (11 files, 740 lines)

| File | Lines | Primary-Source Role & Key Entrypoints | Retirement Fate |
| --- | ---: | --- | --- |
| `.github/workflows/installer-verification.yml` | 114 | Runs `UninstallProcessTests`, builds two ephemeral-trust Velopack installers (`0.1.0`, `0.1.1`), runs `Installer.Bootstrap.Tests.ps1`, `Test-WindowsInstaller.ps1 -Mode Hosted`, and proves production trust isolation (`Update.Trust.Tests.ps1`). | **Keep intact** (114L) |
| `eng/Package-Windows.ps1` | 74 | Pins Velopack `1.2.161`, publishes self-contained `win-x64` .NET 10 WPF app, runs `dotnet tool run vpk -- pack`, emits `package-metadata.json`, validates via `Installer.Artifacts.Tests.ps1`. | **Keep intact** (74L) |
| `eng/Export-ApplicationIcon.ps1` | 51 | Renders 10 PNG frames (`16..256px`) from `assets/app-icon.xaml` into `src/OrgExplorer.Desktop/Assets/OrgExplorer.ico`. | **Keep intact** (51L) |
| `eng/New-UpdateTestFixture.ps1` | 23 | Generates ephemeral P-256 keypair + loopback manifest URL `trust.json` for installer and desktop update-settings smoke tests. | **Keep intact** (23L) |
| `eng/Test-WindowsInstaller.ps1` | 106 | Validates baseline/upgrade releases, publishes self-contained `OrgExplorer.Desktop.Smoke` + `OrgExplorer.Installer.Smoke`, verifies host isolation, generates `VerifyInstaller.wsb`, runs Hosted or Windows Sandbox lifecycle. | **Keep intact** (106L) |
| `tests/ApplicationIcon.Tests.ps1` | 73 | Decodes all 10 `.ico` frames, pixel-probes C1 artwork, and checks native executable icon resource via `NativeIconResource.cs`. | **Keep intact** (73L) |
| `tests/Installer.Artifacts.Tests.ps1` | 142 | Validates Velopack `Setup.exe`, `full.nupkg`, `Portable.zip`, feeds, `.nuspec`, bundled .NET 10 WPF runtime, x64 PE headers, icons, and `Assert-ReleasePayload`. | **Keep intact** (142L) |
| `tests/Installer.Bootstrap.Tests.ps1` | 36 | Runs `--veloapp-{install,updated,obsolete,uninstall}` hooks and asserts fast exit without creating Workspace or WPF UI. | **Keep intact** (36L) |
| `tests/Installer.Isolation.Tests.ps1` | 40 | Verifies `OrgExplorer.Installer.Smoke.exe` refuses execution on `no-isolation`, `shared-runner`, `foreign-repository`, and `outside-checkout`. | **Keep intact** (40L) |
| `tests/Installer.PackagedDesktop.Tests.ps1` | 59 | Local/manual portable-zip desktop smoke verifier (0 workflow/script callers; manual tool). | **Keep intact** (59L, manual) |
| `tests/Installer.Preparation.Tests.ps1` | 22 | Tests `Test-WindowsInstaller.ps1 -Mode Hosted -PrepareOnly` (referenced in `README.md`). | **Keep intact** (22L) |

### Category (c) — `ci-health-data` / Timing Cohorts / Reference Promotion / Durable Mainline Queue (28 files, 17,428 lines)

Every file in Category `(c)` exists solely to implement, orchestrate, or meta-test the `ci-health-data` orphan-branch database (10 root directories: `ci-worker-references/`, `lanes/`, `observations/`, `qualifications/`, `rich-scale-cohorts/`, `timing-bootstrap/`, `timing-decisions/`, `timing-plans/`, `timing-references/`, `validation-queue/`), 3–5-sample statistical cohorts, automatic reference promotion, and CAS mainline queueing. **All 28 files (17,428 lines) cleanly vanish.**

| File | Lines | Primary-Source Role | Fate |
| --- | ---: | --- | --- |
| `.github/workflows/main-validation.yml` | 393 | Durable mainline queue (`plan` → `higher-tier-graph` → `rich-sample-1..3` → `decision` → `rich-sample-4..5` → `qualify` + `Release` slot + `diagnostic` branch). No Actions concurrency group; CAS-serialized on `ci-health-data`. | **Vanish** |
| `.github/workflows/main-validation-diagnostic.yml` | 288 | Read-only reusable duplicate of `main-validation.yml` created to work around `actions/runner#4151` static permission validation. | **Vanish** |
| `.github/workflows/rich-cohort-sample.yml` | 257 | Reusable single cohort sample: `non-ui` + `prefix` + `tail` + `union` jobs, each wrapped in `Invoke-ScaleWorker.ps1` + `actions/attest@v4` cleanup signing. | **Vanish** |
| `.github/workflows/non-ui-cohort-history.yml` | 56 | Post-`Main validation` `workflow_run` observer + 30-min cron queue-recovery sweep writing to `ci-health-data`. | **Vanish** |
| `eng/timing-policy.json` | 1 | `{"version":"ci-timing-v5"}` source-bound cohort timing policy marker. | **Vanish** |
| `eng/note-typing-policy.json` | 3 | `{"version":"rich-note-continuous-v2"}` cohort note-typing policy marker. | **Vanish** |
| `eng/FilesystemHealth.ps1` | 856 | `ci-health-data` Git database engine (`Open-HealthHistory`, `Publish-HealthRecord(s)`, schema registry, canonical series keys, filesystem health comparison). | **Vanish** |
| `eng/Invoke-FilesystemHealth.ps1` | 132 | Legacy filesystem `ci-health-data` writer — **already throws immediately** on `ci-two-tier-v2` repos (lines 22–24: "This legacy writer changed no history"). | **Vanish** |
| `eng/TimingPolicy.ps1` | 747 | Policy table (`ci-timing-v2..v5`, preview `v1..v3`, core/desktop/high-res policies), statistical cohort comparison (`Set-TimingPolicyPreview`/`Evaluation`), `ci-two-tier-v2` policy/TRX helpers. | **Vanish** |
| `eng/TimingReferences.ps1` | 411 | Canonical timing bootstrap, frozen 3-sample decision records, and automatic reference promotion on `ci-health-data`. | **Vanish** |
| `eng/NonUiCohort.ps1` | 514 | 3–5-sample non-UI cohort aggregator, metric medians/ranges, `performance-cohort` schema validation. | **Vanish** |
| `eng/RichScaleCohort.ps1` | 301 | 3–5-sample rich UI-scale cohort aggregator (`Read-RichCohortSample`, `Assert-RichCohortSample`, `Get-RichCohortSeriesKey`). | **Vanish** |
| `eng/Invoke-NonUiCohort.ps1` | 525 | Multi-stage cohort CLI (`Plan`/`Decision`/`Summarize`/`Promote`) writing `timing-*` and `rich-scale-cohorts/` to `ci-health-data`. | **Vanish** |
| `eng/Invoke-NonUiCohortObservation.ps1` | 125 | Dispatcher invoked by `non-ui-cohort-history.yml` routing `main-validation.yml` to `Invoke-MainValidation.ps1 -Stage Observe` and legacy `non-ui-cohorts.yml` to `Invoke-NonUiCohort.ps1`. | **Vanish** |
| `eng/MainValidation.ps1` | 1,757 | Unified higher-tier qualification engine (`main-qualification`, `diagnostic-validation`, lower-tier CI proof verification, higher-tier graph + cohort binding). | **Vanish** |
| `eng/MainValidationQueue.ps1` | 962 | Durable CAS queue state machine (`enqueue`/`claim`/`release`/`incident`, stale-claim reaping, `gh workflow run` dispatch) stored on `ci-health-data`. | **Vanish** |
| `eng/Invoke-MainValidation.ps1` | 1,534 | 5-stage CLI (`Plan`/`Decision`/`Qualify`/`Release`/`Observe`) orchestrating `MainValidation.ps1` + `MainValidationQueue.ps1`. | **Vanish** |
| `eng/Assert-UiScaleUnion.ps1` | 76 | Cross-job prefix/tail isolated UI-scale union verifier for `rich-cohort-sample.yml`. | **Vanish** |
| `tests/FilesystemHealth.Tests.ps1` | 454 | Meta-tests `FilesystemHealth.ps1` + `Invoke-FilesystemHealth.ps1`. | **Vanish** |
| `tests/NonUiCohort.Tests.ps1` | 1,594 | Meta-tests `NonUiCohort.ps1`, `Invoke-NonUiCohort.ps1`, `Invoke-NonUiCohortObservation.ps1`; invokes `AutomaticBaselines.Tests.ps1`. | **Vanish** |
| `tests/AutomaticBaselines.Tests.ps1` | 1,195 | Meta-tests `TimingReferences.ps1` automatic bootstrap/decision/reference promotion; invokes `CleanupHistory.Tests.ps1`. | **Vanish** |
| `tests/MainValidation.Tests.ps1` | 1,555 | Meta-tests `MainValidation.ps1` + `Invoke-MainValidation.ps1` (invoked with `-CoreSmoke` by `Performance.Tests.ps1`). | **Vanish** |
| `tests/MainValidationQueue.Tests.ps1` | 1,874 | Meta-tests `MainValidationQueue.ps1` CAS queue (invoked with `-CoreSmoke` by `Performance.Tests.ps1`). | **Vanish** |
| `tests/ReleaseQualificationFixture.ps1` | 652 | Synthetic `ci-health-data` bare-Git qualification & rich-cohort fixture builder used by `MainValidation*.Tests.ps1` and `Release.*.Tests.ps1`. | **Vanish** |
| `tests/UiScaleUnion.Tests.ps1` | 502 | Meta-tests `Assert-UiScaleUnion.ps1` + `RichScaleCohort.ps1` cross-worker handoff/typing/policy union. | **Vanish** |
| `tests/UiScaleUnionFixture.ps1` | 159 | Synthetic prefix/tail handoff artifact builder used by 9 cohort/health/release tests. | **Vanish** |
| `tests/CleanupHistory.Tests.ps1` | 55 | Meta-tests `NonUiCohort.ps1` v2 vs v4 historical cleanup compatibility. | **Vanish** |
| `tests/Performance.Tests.ps1` | 450 | Meta-tests `ScaleRunner.ps1`, `Run-Performance.ps1`, `ci.yml` manual scale bridge, and spawns `MainValidation.Tests.ps1 -CoreSmoke` + `MainValidationQueue.Tests.ps1 -CoreSmoke`. | **Vanish** |

### Category (d) — `ci-two-tier-v2` Retry-Receipt Composition & Lane-Health Observers (16 files, 6,714 lines)

| File | Lines | Primary-Source Role | Fate |
| --- | ---: | --- | --- |
| `.github/workflows/ci.yml` | 304 | Required PR/`main` CI workflow. Currently contains 4 test jobs (`core`, `filesystem`, `desktop[2]`, `high-resolution[2]`) + `ci` gate with `Write-CiReceipt.ps1`, `CiGate.ps1`, `LANE_STARTED_AT`, `core-capacity` 3-sample diagnostic, and manual scale/release bridges. | **Simplify** (~120–140L): keep required PR/`main` lanes + simple `needs` `CI` gate; remove receipts, `CiGate.ps1`, `core-capacity`, and bridges. |
| `.github/workflows/lane-health.yml` | 73 | `workflow_run` observer triggered after every `ci.yml`, `scale-verification.yml`, `installer-verification.yml`, `release.yml`, and `release-verification.yml` run; writes `lanes/`, `observations/`, `ci-worker-references/` to `ci-health-data`. | **Vanish** |
| `eng/ci-acceptance-policy.json` | 1 | `{"version":"ci-two-tier-v2"}` retry-receipt & two-tier core-exclusion policy marker. | **Vanish** |
| `eng/Write-CiReceipt.ps1` | 55 | Emits per-worker JSON retry receipt (`schemaVersion`, `contractVersion`, `selection`, `producerAttempt`, `artifactId`) to `GITHUB_OUTPUT`. | **Vanish** |
| `eng/CiGate.ps1` | 283 | Parses `needs` JSON receipts, calls GitHub API to verify effective job IDs, downloads all 4 native partition artifacts to re-run `Assert-DesktopPartition`, uploads `ci-selection-attempt-N`. | **Vanish** |
| `eng/CiHealth.ps1` | 298 | Parses `ci-selection` artifacts, resolves PR merge commit provenance (`referenced_workflows`), writes `ci-worker-reference` records for reused retry workers on `ci-health-data`. | **Vanish** |
| `eng/LaneHealth.ps1` | 961 | Parses artifacts across all 5 workflows into `lane-health`/`lane-observation` records, computes series keys/reliability/comparisons, publishes to `ci-health-data`. | **Vanish** |
| `eng/Invoke-LaneHealth.ps1` | 287 | CLI entrypoint for `lane-health.yml` (`-Publish` / `-PublishObservations` / `-TimingPolicyPreview`). | **Vanish** |
| `eng/HigherTierGraphSuite.ps1` | 183 | Validates TRX & `result.json` for the single moved 10,001-Person `ReportingImportTests` test (`Category=HigherTierGraph`) excluded from lower-tier `core` under `ci-two-tier-v2`. | **Vanish** |
| `eng/Run-HigherTierGraph.ps1` | 50 | Runs that single `HigherTierGraph` test via `ScaleRunner.ps1`. (The C# test itself survives — run either in the lean scale workflow or back in `core` once fast.) | **Vanish** |
| `tests/CiGate.Tests.ps1` | 131 | Meta-tests `CiGate.ps1` + `ci.yml` 4-lane layout; invokes `CiAcceptance.Tests.ps1` and `CoreTimingPolicy.Tests.ps1`. | **Vanish** |
| `tests/CiAcceptance.Tests.ps1` | 646 | Meta-tests `Write-CiReceipt.ps1` + `CiGate.ps1` `ci-two-tier-v2` retry-receipt composition and PR merge provenance. | **Vanish** |
| `tests/LaneHealth.Tests.ps1` | 1,696 | Meta-tests `LaneHealth.ps1` + `Invoke-LaneHealth.ps1` across all 5 workflows. | **Vanish** |
| `tests/CiHealth.Tests.ps1` | 1,139 | Meta-tests `CiHealth.ps1` `ci-worker-reference` reuse tracking and PR merge provenance. | **Vanish** |
| `tests/MixedHealth.Tests.ps1` | 118 | Meta-tests mixed `FilesystemHealth`/`LaneHealth` `ci-health-data` history; invokes `CiHealth.Tests.ps1`. | **Vanish** |
| `tests/HigherTierGraph.Tests.ps1` | 489 | Meta-tests `Run-HigherTierGraph.ps1` + `HigherTierGraphSuite.ps1` (spawned as child process by `CiRunner.Tests.ps1`). | **Vanish** |

### Category (e) — Cleanup Signing/Provenance & Whole-Lane Wall-Clock Budget Enforcement (26 files, 5,344 lines)

| File | Lines | Primary-Source Role | Fate |
| --- | ---: | --- | --- |
| `.github/workflows/scale-verification.yml` | 176 | Manual-only specialized probes (`cleanup_signing_probe` using `actions/attest@v4`, `prefix_only_diagnostic`, `extended_observation`). Also contains 4 stale `.ci-results/ui-scale-union/...` lines (167–170). | **Vanish** (replace with 1 lean ~80L `scale-verification.yml` for single-pass 10K-Person non-UI + WPF scale). |
| `eng/core-timing-policy.json` | 1 | `{"version":"core-goal-safety-v2"}` (300s goal / 420s ceiling). | **Vanish** |
| `eng/desktop-timing-policy.json` | 3 | `{"version":"desktop-reading-safety-v2"}` (900s / 2000s reading ceiling). | **Vanish** |
| `eng/high-resolution-timing-policy.json` | 1 | `{"version":"high-resolution-headroom-v2"}` (1800s ceiling). | **Vanish** |
| `eng/ScaleCleanupPolicy.ps1` | 354 | Verifies `e_sqlite3.dll` PE headers on `Remove-Item` `UnauthorizedAccessException` and verifies GitHub OIDC `gh attestation verify` bundles so locked-DLL cleanup refusals become signed warnings. | **Vanish** |
| `eng/Invoke-ScaleWorker.ps1` | 149 | 3-stage `Start`/`Execute`/`Complete` supervisor splitting worker execution across workflow steps so `actions/attest@v4` can sign cleanup proofs mid-job. | **Vanish** |
| `eng/Test-CleanupSigning.ps1` | 118 | Signing-only provenance probe verifying standard-root OIDC certificates and nonce/run/source/mutation refusals. | **Vanish** |
| `eng/ScaleRunner.ps1` | 442 | Generic scale watchdog/heartbeat/git-tree-hash/`LeaseOwners.cs`/cleanup-proof wrapper. | **Vanish** (GitHub Actions `timeout-minutes` enforces job timeouts). |
| `eng/Run-CiLane.ps1` | 347 | Whole-lane wall-clock budget runner (`LANE_STARTED_AT`, `Invoke-BudgetedDotnet`, git-tree hashing, `execution.json`/`timing.json`, `CoreCapacityDiagnostic`). | **Vanish** (inline direct `dotnet test` + minimal desktop smoke step in `ci.yml`, preserving `New-UpdateTestFixture.ps1`, `Update.Trust.Tests.ps1`, and `ApplicationIcon.Tests.ps1`). |
| `eng/CoreContracts.ps1` | 292 | Custom C# P/Invoke Windows Job Object (`CreateJobObject` + `EventWaitHandle`) parallel scheduler running 22 PowerShell companions with deadline kill. | **Vanish** (the 4–6 surviving checks run sequentially in `ci.yml` without a custom Job Object scheduler). |
| `eng/DesktopResults.ps1` | 133 | Checks `scenarios.json` completeness against `DesktopScenarios.json`/`DesktopPartitions.json` (~35L) plus `execution.json` whole-lane policy/deadline validation (~98L). | **Simplify** (~35L, or move scenario completeness check into `OrgExplorer.Desktop.Smoke` exit code). |
| `eng/PerformanceSuite.ps1` | 68 | Defines `Category=Performance` filter + 10K-Person test name + TRX check + git-tree config hash. | **Simplify** (~20L, or direct `dotnet test --filter Category=Performance`). |
| `eng/Run-Performance.ps1` | 39 | Wrapper running 10K-Person `OrgExplorer.Persistence.Tests` (`Category=Performance`) via `ScaleRunner.ps1`. | **Simplify** (~20L): direct `dotnet test` without `ScaleRunner`/`CohortId`. |
| `eng/Run-UiScale.ps1` | 90 | Wrapper running 10K-Person WPF UI scale (`OrgExplorer.Desktop.Smoke --ui-scale-*`) via `ScaleRunner.ps1` + `TimingPolicy.ps1`. | **Simplify** (~45L): direct single-pass build + display prep + `OrgExplorer.Desktop.Smoke` without `ScaleRunner`/handoff/cohorts. |
| `eng/UiScaleResults.ps1` | 388 | Validates UI-scale phase logs, `result.json` ceilings, cross-worker logical handoff SHA-256 bindings, and note/profile latency JSON schemas. | **Vanish** (single-pass UI scale asserts its own phases/latencies inside `OrgExplorer.Desktop.Smoke`). |
| `tests/CiRunner.Tests.ps1` | 298 | AST-parses `Run-CiLane.ps1`, runs 3 `dotnet restore` calls, spawns 2 `pwsh` high-res expired-deadline checks, and runs `CoreContracts.Tests.ps1` + `HigherTierGraph.Tests.ps1`. (**210.8s median in `core`!**) | **Vanish** |
| `tests/CoreContracts.Tests.ps1` | 505 | Meta-tests `CoreContracts.ps1` Job Object process-tree kill, 22-companion manifest, and terminal safety expiry. | **Vanish** |
| `tests/CoreTimingPolicy.Tests.ps1` | 268 | Meta-tests `core-goal-safety-v2` 300s/420s policy and `ci-two-tier-v2` selection binding. | **Vanish** |
| `tests/CoreCapacity.Tests.ps1` | 31 | **Orphaned (0 callers in repo):** meta-tests `Run-CiLane.ps1 core -CoreCapacityDiagnostic`. | **Vanish** |
| `tests/DesktopResults.Tests.ps1` | 228 | Meta-tests `DesktopResults.ps1` scenario completeness + partition deadline/policy binding. | **Simplify** (~40L) or **Vanish** if moved to C#. |
| `tests/UiScale.Tests.ps1` | 387 | Meta-tests `Run-UiScale.ps1` + invokes `UiScaleUnion.Tests.ps1`. | **Vanish** |
| `tests/HostedCleanup.Tests.ps1` | 543 | Meta-tests `ScaleRunner.ps1` / `ScaleCleanupPolicy.ps1` / `Invoke-ScaleWorker.ps1` native DLL cleanup refusals + invokes `CleanupRecord.Tests.ps1` & `ScaleWorkerStep.Tests.ps1`. | **Vanish** |
| `tests/CleanupRecord.Tests.ps1` | 79 | Meta-tests `ScaleCleanupPolicy.ps1` / `NonUiCohort.ps1` cleanup metadata validation. | **Vanish** |
| `tests/ScaleWorkerStep.Tests.ps1` | 195 | Meta-tests `Invoke-ScaleWorker.ps1` cross-step supervision and PID reuse refusal. | **Vanish** |
| `tests/CleanupSigning.Tests.ps1` | 93 | **Orphaned (docs-only ref):** meta-tests `Test-CleanupSigning.ps1`. | **Vanish** |
| `tests/CleanupEvidenceFixture.ps1` | 116 | Synthetic signed cleanup attestation fixture used by 4 meta-tests. | **Vanish** |

### Category (f) — Repository / Documentation / Baseline Governance Checks (8 files, 1,396 lines)

| File | Lines | Primary-Source Role | Fate |
| --- | ---: | --- | --- |
| `eng/Configure-Repository.ps1` | 59 | Idempotent GitHub ruleset/merge-policy applier (`Main requires passing CI PRs`, squash-only, required check `CI`, `integration_id: 15368`, zero bypass actors). | **Keep intact** (59L; update if required status checks change) |
| `eng/Test-ImplementationBaseline.ps1` | 105 | Agent preflight CLI (`docs/agents/implementation-preflight.md`): checks clean worktree, no in-progress rebase/merge, verifies `geevensingh` token, fetches base branch, fails if `behind > 0`. | **Keep intact** (105L) |
| `eng/Test-TestingDocumentation.ps1` | 168 | Checks `docs/testing.md` ≤300 lines, local markdown links/fragments, reachability, return links, and 6 legacy forwarding anchors. | **Simplify** (~100L): keep link/anchor integrity; drop stale legacy anchor hardcoding after doc consolidation. |
| `eng/Verify-DocumentationHandoff.ps1` | 116 | Agent CLI (`docs/agents/documentation-handoff.md`): verifies Markdown-only handoff commits against remote source/default branches. | **Keep intact** (116L) |
| `tests/ImplementationBaseline.Tests.ps1` | 389 | Local-Git test suite for `eng/Test-ImplementationBaseline.ps1`. **Spawns 26 separate `pwsh` child processes** (`Check 1..26`), burning **96.0s median** in `core`. | **Simplify / optimize** (~200L, ~2–5s): invoke in-process or batch checks instead of 26 fresh `pwsh` spawns. |
| `tests/DocumentationHandoff.Tests.ps1` | 329 | Local-Git test suite for `eng/Verify-DocumentationHandoff.ps1` (18.1s median). | **Keep intact** (329L; or optimize child spawns) |
| `tests/TestingDocumentation.Tests.ps1` | 207 | Tests `eng/Test-TestingDocumentation.ps1` + live `docs/testing.md` graph (8.5s median). | **Simplify** (~120L) alongside `Test-TestingDocumentation.ps1`. |
| `tests/DraftDiscard.Tests.ps1` | 23 | **Redundant wrapper:** invokes `dotnet test OrgExplorer.Core.Tests.dll --filter FullyQualifiedName~PersonNoteTests.In_flight_discard_preserves_exact_writing_and_idle_discard_clears_only_its_scope` (9.0s median) — the exact two tests already executed by `dotnet test tests\OrgExplorer.Core.Tests` seconds earlier in the same `core` job! | **Vanish** (covered directly by `OrgExplorer.Core.Tests`). |

---

## 3. `eng/CoreContracts.ps1`: Breakdown of the 22 PowerShell Companions & Live PR `core` Cost

`eng/Run-CiLane.ps1` (`core` lane) runs `dotnet restore`, `dotnet test tests\OrgExplorer.Core.Tests`, and then calls `Invoke-CoreContracts` (`eng/CoreContracts.ps1:24-39`), which runs **22 PowerShell companions** across `min(4, ProcessorCount)` parallel `pwsh -NoProfile` child processes owned by Win32 Job Objects.

### Live Timing Breakdown (5 Recent Passing `core` Runs)

Measured from `timing.json` inside `core-attempt-*` artifacts for runs `49353325603` (att 1: 877.8s sum of steps, 343.5s wall), `49348880818` (att 1: 1,076.7s sum), `49348833885` (att 3: 1,138.3s sum), `49243911530` (att 2: 1,004.9s sum), and `49215767490` (att 4: 1,149.2s sum):

- **Actual C# product tests (`restore` + `test`):** **99.6s** sum-of-medians (**9.3%** of 1,065.8s total step work; `restore` 2.9s + `test` 96.7s).
- **All 22 PowerShell companions:** **966.2s** sum-of-medians (**90.7%** of all work in `core`; mean 950.6s, per-run range 784.9s–1,047.0s).
- **10 vanishing companions:** **609.0s** sum-of-medians (**63.0%** of companion work) disappears completely.
- **4 Release companions (trimmed of `ci-health-data` fixtures):** currently **189.6s** sum-of-medians → estimated **~45–70s** after dropping `ReleaseQualificationFixture.ps1` bare-Git repo creation (~120–145s saved).
- **`ImplementationBaseline.Tests.ps1` (26 `pwsh` spawns):** currently **96.0s** median → **~2–5s** in-process (~90s saved).

| # | Companion (`tests/`) | Cat | Lines | Median (s) | Mean (s) | Min–Max (s) | Nested Sub-Tests / Hidden Work | Fate |
| ---: | --- | :---: | ---: | ---: | ---: | --- | --- | --- |
| 1 | `CiRunner.Tests.ps1` | (e) | 298 | **210.8** | 204.2 | 168.9–221.7 | Runs 3x `dotnet restore`, 2x `Run-CiLane high-resolution` `pwsh`, `CoreContracts.Tests.ps1` (505L), and child `HigherTierGraph.Tests.ps1` (489L) | **Vanish** |
| 2 | `ImplementationBaseline.Tests.ps1` | (f) | 389 | **96.0** | 94.6 | 77.0–103.6 | Spawns 26 separate `pwsh -File eng\Test-ImplementationBaseline.ps1` processes over cloned Git fixtures | **Optimize** (~5s) |
| 3 | `HostedCleanup.Tests.ps1` | (e) | 543 | **88.8** | 84.8 | 72.2–94.4 | Invokes `CleanupRecord.Tests.ps1` (79L) & `ScaleWorkerStep.Tests.ps1` (195L) | **Vanish** |
| 4 | `Release.Publication.Tests.ps1` | (a) | 1,661 | **85.4** | 86.4 | 68.9–100.0 | Builds bare-Git `ci-health-data` repos via `ReleaseQualificationFixture.ps1` (652L) | **Simplify** (~25s) |
| 5 | `NonUiCohort.Tests.ps1` | (c) | 1,594 | **81.7** | 81.9 | 68.9–93.7 | Invokes `AutomaticBaselines.Tests.ps1` (1,195L) → `CleanupHistory.Tests.ps1` (55L) | **Vanish** |
| 6 | `Release.Workflow.Tests.ps1` | (a) | 1,282 | **58.6** | 57.8 | 44.9–67.4 | Spawns `Invoke-Release`/`Invoke-MetadataRenewal` against `ReleaseQualificationFixture.ps1` | **Simplify** (~15s) |
| 7 | `Performance.Tests.ps1` | (c) | 450 | **49.0** | 48.9 | 44.8–52.3 | Spawns child `MainValidation.Tests.ps1 -CoreSmoke` (1,555L) & `MainValidationQueue.Tests.ps1 -CoreSmoke` (1,874L) | **Vanish** |
| 8 | `LaneHealth.Tests.ps1` | (d) | 1,696 | **41.2** | 39.7 | 30.6–51.6 | Uses `CleanupEvidenceFixture.ps1` (116L) + `UiScaleUnionFixture.ps1` (159L) | **Vanish** |
| 9 | `MixedHealth.Tests.ps1` | (d) | 118 | **40.8** | 39.1 | 32.7–45.8 | Invokes `CiHealth.Tests.ps1` (1,139L) | **Vanish** |
| 10 | `Release.Tests.ps1` | (a) | 1,616 | **36.5** | 35.6 | 28.4–42.5 | Pure ADR 0006/0009 + **live `Assert-ReleasePrGuardrail -FromCiEnvironment`** | **Keep** (~36s) |
| 11 | `CiGate.Tests.ps1` | (d) | 131 | **30.2** | 29.9 | 24.4–35.9 | Invokes `CiAcceptance.Tests.ps1` (646L) & `CoreTimingPolicy.Tests.ps1` (268L) | **Vanish** |
| 12 | `FilesystemHealth.Tests.ps1` | (c) | 454 | **29.3** | 28.1 | 21.0–32.7 | Tests `FilesystemHealth.ps1` / `Invoke-FilesystemHealth.ps1` | **Vanish** |
| 13 | `UiScale.Tests.ps1` | (e) | 387 | **28.2** | 29.4 | 23.0–35.8 | Invokes `UiScaleUnion.Tests.ps1` (502L) | **Vanish** |
| 14 | `Release.Gates.Tests.ps1` | (a) | 730 | **26.5** | 26.3 | 20.1–31.0 | 85% `MainValidation`/`ci-health-data` via `ReleaseQualificationFixture.ps1` | **Simplify** (~4s) |
| 15 | `Release.Renewal.Tests.ps1` | (a) | 690 | **19.1** | 18.5 | 14.3–20.9 | Uses `ReleaseQualificationFixture.ps1` for post-cutover `ci-health-data` renewal | **Simplify** (~8s) |
| 16 | `DocumentationHandoff.Tests.ps1` | (f) | 329 | **18.1** | 18.6 | 15.9–22.1 | Local Git remotes for `Verify-DocumentationHandoff.ps1` | **Keep** (~18s) |
| 17 | `DraftDiscard.Tests.ps1` | (f) | 23 | **9.0** | 8.9 | 8.0–9.7 | Re-runs 2 `OrgExplorer.Core.Tests` cases already executed by `dotnet test` | **Vanish** |
| 18 | `TestingDocumentation.Tests.ps1` | (f) | 207 | **8.5** | 8.8 | 7.2–10.1 | Tests `Test-TestingDocumentation.ps1` + live `docs/testing.md` link graph | **Simplify** (~5s) |
| 19 | `Update.TrustLifetime.Tests.ps1` | (a) | 45 | **3.0** | 3.4 | 2.9–4.4 | Compiles fixture DLL + runs `Update.Trust.Tests.ps1` (28L) | **Keep** (~3s) |
| 20 | `DesktopResults.Tests.ps1` | (e) | 228 | **2.5** | 2.5 | 1.7–3.2 | Tests `DesktopResults.ps1` scenario completeness + deadline policy | **Simplify** (~1s) |
| 21 | `ApplicationIcon.Tests.ps1` | (b) | 73 | **2.2** | 2.3 | 1.8–2.9 | Decodes 10 `.ico` frames + pixel probes | **Keep** (~2s) |
| 22 | `Release.Payload.Tests.ps1` | (a) | 33 | **0.8** | 0.9 | 0.8–1.0 | Tests `Assert-ReleasePayload` exclusion list | **Keep** (~1s) |
| — | **Total (22 companions)** | — | **11,777*** | **966.2** | **950.6** | **784.9–1,047.0** | *Direct files only; including nested sub-tests & fixtures, `core` exercises **37** of the 45 `tests/*.ps1` files (**22,300+ lines**)! | **10 vanish (609.0s), 12 kept/trimmed (~120s total)** |

**Key takeaway:** Eliminating the 10 vanishing companions + stripping `ci-health-data` fixtures + optimizing `ImplementationBaseline.Tests.ps1` cuts PowerShell work in `core` from **966.2s → ~120s** (~88% reduction). Even run sequentially without `CoreContracts.ps1`'s Job Object scheduler, `core` wall-clock drops from **343–418s → ~130–160s** (easily below the 300s target on Attempt 1).

---

## 4. Exact Retirement Dependency Graph

### Why the Infrastructure Currently Looks Indivisible (The Single Coupling Seam)

```text
release.yml ──► Invoke-Release.ps1 / Invoke-MetadataRenewal.ps1
                     │
                     ▼
               eng/Release.ps1
                 ├── ReleaseSigning.ps1          (0 external deps — ADR 0006)
                 ├── ReleaseVersioning.ps1       (0 external deps — ADR 0009)
                 ├── CompatibilityContracts.ps1  (-> ReleaseVersioning.ps1 — ADR 0009)
                 ├── ReleaseArtifacts.ps1        (-> ReleaseVersioning.ps1)
                 ├── ReleaseGitHub.ps1           (gh API only)
                 ├── ReleaseRenewal.ps1          (ADR 0006 renewal)
                 ├── MetadataRenewalContext.ps1  (-> Assert-RenewalOriginalQualification)
                 └── ReleaseGates.ps1  ◄═══ THE SOLE COUPLING SEAM TO ci-health-data ═══
                       ├── LaneHealth.ps1        (-> CiHealth -> CiGate -> DesktopResults -> TimingPolicy
                       │                          -> FilesystemHealth, NonUiCohort, RichScaleCohort,
                       │                          -> TimingReferences, PerformanceSuite, UiScaleResults)
                       └── MainValidation.ps1    (-> MainValidationQueue, TimingPolicy, HigherTierGraphSuite)
```

Once `eng/ReleaseGates.ps1` drops its two dot-sources (`LaneHealth.ps1` and `MainValidation.ps1`, lines 12–16) and `Invoke-Release.ps1` / `Invoke-MetadataRenewal.ps1` authenticate directly against passing `ci.yml` main-push runs (via `Assert-TrustedCi`, the pattern already implemented in `Assert-ReleaseManualCiQualification`), the entire `ci-health-data` / cohort / queue / retry-receipt / lane-health / cleanup-signing graph becomes **zero-reference dead code** and detaches cleanly in one cut.

### Exact Totals: Vanish vs. Simplify vs. Keep

| Retirement Fate | Workflows | `eng/` (`.ps1` + `.json`) | `tests/*.ps1` | Total Files | Current Lines | Est. Post-Cut Lines |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **Cleanly Vanish (delete outright)** | 6 (1,243L) | 32 (12,157L) | 27 (15,247L) | **65** | **28,647** (64.0%) | **0** |
| **Survive — Simplified / Trimmed** | 3 (558L) | 14 (4,518L) | 7 (5,187L) | **24** | **10,263** (22.9%) | **~4,600–5,200** |
| **Survive — Intact** | 1 (114L) | 11 (3,307L) | 11 (2,423L) | **23** | **5,844** (13.1%) | **5,844** |
| **New lean scale workflow (replacement)** | +1 (~80L) | — | — | **+1** | — | **~80** |
| **Total** | **5 (~430L)** | **25 (~5,600L)** | **18 (~4,800L)** | **48** | **44,754** | **~10,500–11,100** (~75–76% smaller) |

### Minimal Surviving Core (Preserving All Sacred Invariants)

1. **Workflows (5 files, ~430 lines vs. 10 files / 1,915 lines):**
   - `ci.yml` (simplified): PR + `main` push required lanes (`core`, `filesystem`, desktop smoke) + trivial `CI` aggregator job (`needs` result check). No receipts, no `CiGate.ps1`, no `core_capacity_diagnostic`.
   - `release.yml` (simplified): `workflow_run: [Continuous integration]` (`main` push) + daily scheduled renewal cron + manual `workflow_dispatch`. Runs `Invoke-Release.ps1` / `Invoke-MetadataRenewal.ps1`.
   - `release-verification.yml` (simplified): manual secret-free release & renewal rehearsal (`Test-ReleaseCandidate.ps1`).
   - `installer-verification.yml` (intact): isolated Windows installer install/upgrade/preserve/uninstall/reinstall verification.
   - `scale-verification.yml` (replaced by lean single-pass ~80L workflow): nightly + manual 10,000-Person non-UI (`Category=Performance`), 10,001-Person `ReportingImportTests` (`Category=HigherTierGraph`), and 10,000-Person WPF UI scale — single execution per run, standard Actions `timeout-minutes`, no cohorts, no `ci-health-data`, no `actions/attest@v4`.
2. **`eng/` (25 files, ~5,600 lines vs. 57 files / 19,982 lines):**
   - **ADR 0006/0009 Release & Contracts (13 files, ~4,700L):** `compatibility-contracts.json`, `CompatibilityContracts.ps1`, `ReleaseVersioning.ps1`, `ReleaseSigning.ps1`, `Release.ps1`, `ReleaseArtifacts.ps1`, `ReleaseGitHub.ps1`, `ReleaseRenewal.ps1`, `MetadataRenewalContext.ps1`, `Invoke-MetadataRenewal.ps1`, `Invoke-Release.ps1`, `ReleaseGates.ps1` (minimal ~120L or merged into `ReleaseGitHub.ps1`), `Test-ReleaseCandidate.ps1`.
   - **Packaging & Installer (4 files, 254L):** `Package-Windows.ps1`, `Export-ApplicationIcon.ps1`, `New-UpdateTestFixture.ps1`, `Test-WindowsInstaller.ps1`.
   - **Lean Scale & Desktop Helpers (4 files, ~120L):** minimal `DesktopResults.ps1`, `PerformanceSuite.ps1`, `Run-Performance.ps1`, `Run-UiScale.ps1`.
   - **Repo & Governance (4 files, ~380L):** `Configure-Repository.ps1`, `Test-ImplementationBaseline.ps1`, `Test-TestingDocumentation.ps1`, `Verify-DocumentationHandoff.ps1`.
3. **`tests/*.ps1` (18 files, ~4,800 lines vs. 45 files / 22,857 lines):**
   - **ADR 0006/0009 (8 files, ~3,570L):** `Release.Tests.ps1`, `Release.Payload.Tests.ps1`, `Update.Trust.Tests.ps1`, `Update.TrustLifetime.Tests.ps1`, trimmed `Release.{Publication,Renewal,Gates,Workflow}.Tests.ps1`.
   - **Packaging & Installer (6 files, 372L):** `ApplicationIcon.Tests.ps1`, `Installer.{Artifacts,Bootstrap,Isolation,PackagedDesktop,Preparation}.Tests.ps1`.
   - **Minimal Desktop & Governance (4 files, ~690L):** trimmed `DesktopResults.Tests.ps1`, optimized `ImplementationBaseline.Tests.ps1`, `DocumentationHandoff.Tests.ps1`, trimmed `TestingDocumentation.Tests.ps1`.

---

## 5. Key Risks & Subtle Coupling Points

1. **`eng/ReleaseGates.ps1` → `LaneHealth.ps1` + `MainValidation.ps1` transitive lock-in (`eng/ReleaseGates.ps1:12-16`):**  
   `eng/Release.ps1` unconditionally dot-sources `ReleaseGates.ps1`, which dot-sources `LaneHealth.ps1` and `MainValidation.ps1`. Deleting any `ci-health-data` script before decoupling `ReleaseGates.ps1` will break `Release.ps1`, `Invoke-Release.ps1`, `Invoke-MetadataRenewal.ps1`, and `tests/OrgExplorer.Core.Tests/ReleaseSignerInteropTests.cs`.
2. **Metadata renewal of existing published releases (`eng/ReleaseGates.ps1:30-260`, `eng/ReleaseRenewal.ps1:75-210`, `eng/MetadataRenewalContext.ps1:44-53`):**  
   Live GitHub Release provenance (`gh api repos/geevensingh/org-explorer/releases`) shows:
   - `v0.1.23` (`Latest`, `2026-12-13`): `manual-ci-dispatch` (`mainValidationRun: false`, `ciRunId: 48939333671`, `ciRunAttempt: 2`) — **zero `ci-health-data` dependency!**
   - `v0.1.17`–`v0.1.22`: `main-validation` (`upstreamQualification` pointing to `ci-health-data` commits/paths/SHA-256s).
   - `v0.1.14`–`v0.1.15`: `historical-pre-cutover`.
   Because `Get-ReleasePublicationState` (`eng/ReleaseGitHub.ps1:80-108`) inspects only `Latest` and its product release, retiring `ci-health-data` **will not break scheduled metadata renewal of `v0.1.23`**. However, `Assert-RenewalOriginalQualification` (`eng/ReleaseGates.ps1:250-257`) currently checks `Get-MainValidationSourcePolicies` for `ci-two-tier-v2` on any release lacking `upstreamQualification`/`manualCiDispatch`, and `Get-PublishedReleaseProvenance` (`eng/ReleaseGitHub.ps1:110-128`) calls `Assert-ReleaseUpstreamQualificationProvenance`. Both must be updated cleanly to accept the new simplified direct-CI provenance without breaking `v0.1.23`'s `manualCiDispatch` renewal before the first post-cutover release ships.
3. **`Assert-TrustedCi` hardcoded `ci.yml` job names & historical blob SHAs (`eng/ReleaseGitHub.ps1:18-71`):**  
   `Assert-TrustedCi` requires an exact set of 7 job names (`Core and view models`, `Real filesystem persistence`, `Actual Windows desktop smoke (people|workspace)`, `High-resolution Windows smoke (reading|context)`, `CI`) and switches on hardcoded Git blob SHAs of historical `.github/workflows/ci.yml` files. Any rename/consolidation of PR lanes in `ci.yml` MUST update `Assert-TrustedCi` (and add the outgoing `ci.yml` blob SHA to the historical table if renewal of `v0.1.23` runs under the new controller!).
4. **ADR 0009 PR Compatibility Contract guardrail hidden inside `tests/Release.Tests.ps1:194`:**  
   `Assert-ReleasePrGuardrail -Root $root -FromCiEnvironment` is NOT called directly by `ci.yml` or `Run-CiLane.ps1` — it is called on line 194 of `tests/Release.Tests.ps1`, relying on `ci.yml` passing `fetch-depth: 0`, `PR_BASE_SHA: ${{ github.event.pull_request.base.sha }}`, and `GH_TOKEN: ${{ github.token }}`. When retiring `CoreContracts.ps1` and `Run-CiLane.ps1`, `ci.yml`'s `core` job MUST keep `fetch-depth: 0`, `PR_BASE_SHA`, `GH_TOKEN`, and execute `tests/Release.Tests.ps1` (or invoke `Assert-ReleasePrGuardrail` explicitly).
5. **C# test dependencies on `eng/` scripts:**
   - `tests/OrgExplorer.Core.Tests/ReleaseSignerInteropTests.cs:35-44` spawns `pwsh` and dot-sources `eng/Release.ps1` to verify C# `UpdateChecker` interop with PowerShell `New-SignedReleaseManifest` (ADR 0006).
   - `tests/OrgExplorer.Desktop.Smoke/UpdateSettingsFlow.cs:16-17` requires `ORG_EXPLORER_UPDATE_FIXTURE` prepared by `eng/New-UpdateTestFixture.ps1` (currently wired inside `eng/Run-CiLane.ps1:145-148`). Retiring `Run-CiLane.ps1` must preserve `New-UpdateTestFixture.ps1` setup/teardown and `-p:UpdateTrustFile` / `-p:UpdateEffectsFile` build args for desktop smoke.
6. **`Test-ProductImpact` release-trigger coupling (`eng/Release.ps1:26`):**  
   `Test-ProductImpact` classifies changes to `eng/(Package-Windows|Release[^/]*|CompatibilityContracts|Invoke-Release|MetadataRenewalContext|Invoke-MetadataRenewal)\.ps1$` and `.github/workflows/release\.yml$` as product-impacting. Editing those files during cutover will intentionally trigger a patch release once merged to `main`; the cutover PR should therefore land `release.yml` + `Invoke-Release.ps1` + `ReleaseGates.ps1` atomically so that merge itself succeeds end-to-end.
7. **Branch protection (`eng/Configure-Repository.ps1:25-33`):**  
   GitHub ruleset `Main requires passing CI PRs` requires the single status check `CI` (`integration_id: 15368`, strict). Keeping the final aggregator job named `CI` in simplified `ci.yml` preserves branch protection with zero ruleset churn.
8. **Moved `HigherTierGraph` test must not be lost (`eng/TimingPolicy.ps1:11-15`):**  
   `OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap` is currently excluded from `core` (`Category!=HigherTierGraph`) and run only in `main-validation.yml`. When `main-validation.yml` and `ci-acceptance-policy.json` vanish, that test must either run unconditionally in `core` (removing the filter) or be explicitly included in the replacement lean `scale-verification.yml`.
9. **Dead / orphaned files already present:**  
   - `eng/Invoke-FilesystemHealth.ps1` (132L) already refuses to write on `ci-two-tier-v2`.
   - `tests/CoreCapacity.Tests.ps1` (31L) has 0 callers anywhere in the repo.
   - `tests/CleanupSigning.Tests.ps1` (93L) is referenced only in `docs/testing/scale-verification.md`.
   - `.github/workflows/scale-verification.yml:167-170` contains stale orphaned `.ci-results/ui-scale-union/...` artifact lines separated by a blank line.
