# Testing

This is the authoritative test-placement, determinism, and execution strategy
for developers and agents ([approved spec #21](https://github.com/geevensingh/org-explorer/issues/21),
[ADR 0010](adr/0010-native-github-actions-ci-and-scale-gates.md)). Choose the
lowest-cost layer in the four-layer WPF testing pyramid that can prove the
behavior. A desktop click alone does not establish a successful navigation or
save.

## Four-layer WPF testing pyramid

| Layer / Job | Project / Entry point | Observes | Limits |
|---|---|---|---|
| Layer 1: Workflow & view model (`core`) | `tests/OrgExplorer.Core.Tests` (`Category!=HigherTierGraph`) | Real `IApplicationWorkflow` and `WorkspaceViewModel`, primarily in memory: identity, textual fields, Import omission/null/false, reporting graphs, Team inheritance, Historical team context, search/Favorites, archival, and update protocol. | In-memory success is not SQLite durability or WPF rendering. |
| Layer 2: Real filesystem persistence (`filesystem`) | `tests/OrgExplorer.Persistence.Tests` (`Category!=Performance`) | The same workflow/view-model seams backed by isolated real folders: SQLite Commit/reopen, copied and decoded photos, WAL/lock recovery, snapshot publication/adoption/divergence, version refusal, and abrupt-process-death recovery. | Storage projections do not prove XAML bindings or rendered pixels. |
| Layer 3: Desktop XAML & layout (`desktop-xaml`) | `tests/OrgExplorer.Desktop.Tests` (STA xUnit, direct `<ProjectReference>` + `InternalsVisibleTo`) | Compiled `MainWindow` XAML/BAML loading, bindings, `AutomationProperties`, keyboard shortcuts/logical focus, quiet toolbar/infobar chrome, `WorkspaceOpening`/`WorkspaceExit` risk copy, reporting-tree presentation, Markdown entity decoding/`Image not loaded`, and exhaustive responsive `Measure`/`Arrange` matrices. | Headless STA checks do not establish native Win32 input, OS clipboard, cursor/tooltips, or rendered desktop pixels. |
| Layer 4: Thin native WPF smoke (`Desktop smoke (*)`) | `tests/OrgExplorer.Desktop.Smoke` (`eng/Invoke-DesktopSmoke.ps1`, 4 parallel jobs) | Normal WPF executable and actual Windows UI Automation across 4 single-journey scenarios: `smoke-profile-and-pixels`, `smoke-notes-search-and-refresh`, `smoke-lifecycle-and-updates` (1024 x 768), and `smoke-responsive-layout` (1920 x 1080). | Ordinary fixtures only; does not prove 10,000-Person latency or Windows 11 publisher trust. |
| Release, packaging & repo contracts (`contracts`) | `eng/Test-Contracts.ps1` + PR `Assert-ReleasePrGuardrail` | ADR `0009` Release intents and Compatibility contracts, ADR `0006` signing/renewal/trust lifetime, native ICO/PE frames, Release publish, and product-output isolation (zero leaked fixtures/tests/analyzers). | Non-UI contracts; does not execute Setup or publish real releases. |
| Explicit 10,000-Person scale (`scale-verification.yml`) | `Category=HigherTierGraph`, `eng/Run-Performance.ps1`, `eng/Run-UiScale.ps1` (`prefix` -> `tail`) | 10,001-Person reporting-chain import, 10,000-Person durable SQLite workload (`p95 <= 1,000 ms`), and isolated 1920 x 1080 WPF scale workers (`p95 <= 1,500 ms`). | Runs inline during product release, nightly on `main`, and on manual dispatch; not a default PR or local command. |

`OrgExplorer.Core.Tests` is **not synonymous with isolated unit tests**: six
classes exercise real OS processes, pipes, or file locks and share
`[Collection("RealOsProcessAndFilesystem")]` (`DisableParallelization = true`).
Classify dependencies by what a test actually does.

Use independent expected values at the agreed public surfaces. Keep parsing,
storage mechanics, and graphs behind the shared workflow; private-method tests,
per-record public repositories, and success-only app flags are not migration
seams. Control only genuine external effects (clock, browser/release/installer
boundary); never mock away the business behavior under test.

## Determinism, isolation, and anti-flake guardrails

- **Deterministic clocks (`FakeTimeProvider`):** `OrgExplorer.Workflow` and
  `MainWindow.Exit` inject `TimeProvider`. C# tests use
  `Microsoft.Extensions.TimeProvider.Testing` (`FakeTimeProvider`) to drive
  autosave cadence, 3-second stall deadlines, exit timers, and synchronization
  ticks with zero wall-clock sleeps.
- **Public-event synchronization:** Replace sleep-and-poll loops with
  `WorkspaceSignals.WaitForAsync(...)` over `WorkspaceChanged` /
  `PropertyChanged` or explicit `TaskCompletionSource` / observer barriers.
- **Causality on PR suites, p95 gates at 10K scale:** Lower-tier PR tests
  assert deterministic causality (for example, edits committing and reopening
  while typing continues or browsing completing while a Commit is held) rather
  than millisecond wall-clock cutoffs. Blocking product-latency p95 gates live
  exclusively in `scale-verification.yml`.
- **xUnit isolation:** `OrgExplorer.Persistence.Tests` and
  `OrgExplorer.Desktop.Tests` disable collection parallelization via
  `xunit.runner.json` (`"parallelizeTestCollections": false`) to eliminate
  SQLite/dispatcher contention; real-OS `Core.Tests` classes serialize under
  `[Collection("RealOsProcessAndFilesystem")]`.
- **Compile-time Roslyn guardrails (`.editorconfig`):** `RS0030 = error`
  (`Microsoft.CodeAnalysis.BannedApiAnalyzers`) and `xUnit1031 = error` (no
  blocking `.Result`/`.Wait()` in async tests).
  - `BannedSymbols.workflow.txt` (`src/OrgExplorer.Workflow`): bans
    `Thread.Sleep`, unclocked `Task.Delay`, `SpinWait.SpinUntil`, unclocked
    `CancellationTokenSource` timeouts/`CancelAfter`, and
    `DateTime(Offset).{Now,UtcNow}`.
  - `BannedSymbols.tests.txt` (`Core.Tests`, `Persistence.Tests`,
    `Desktop.Tests`): bans `Thread.Sleep`, unclocked `Task.Delay`, and
    `SpinWait.SpinUntil`. Single-site `#pragma warning disable RS0030 // Real-OS wait: <reason>`
    suppressions are restricted to genuine OS lock/pipe tests (currently
    `OpeningWindowDiscoveryTests.cs` and `OrgExportScaleTests.cs`).
  - `OrgExplorer.Desktop.Smoke` and `OrgExplorer.Installer.Smoke` remain exempt
    from `RS0030` because UIA and OS process polling require real wall-clock
    backoff.

### Find the owning contract

| When changing or verifying | Open |
|---|---|
| Profile editing, identity, reporting, Team names, photos or Copy | [Person profiles](testing/person-profiles.md) |
| Reporting-tree subtree actions, progress, cancellation or menu targeting | [Reporting-tree actions](testing/reporting-tree-actions.md) |
| Preferred-name defaults, Save/Enter, cancellation or stale retries | [Person-text submission](testing/person-text.md) |
| Person-note/Team-note autosave, immutable drafts, retained writing or independent failures | [Note writing](testing/note-writing.md) |
| Ongoing/Other selections, Read/Edit, inherited ownership or current/frozen context | [Note reading and context](testing/note-reading-context.md) |
| Search ranking, Favorites ordering, accepted destinations, automatic Person selection or startup restoration | [Person search and navigation](testing/person-search-navigation.md) |
| Responsive reading, exact-row restoration, editor geometry or dividers | [Person reading layout](testing/person-reading-layout.md) |
| Workspace Create/Open, remembered views, Settings, close or exit | [Workspace opening and exit](testing/workspace-opening-exit.md) |
| Local SQLite Commit, WAL readers, receipts, compatibility or crash recovery | [Workspace storage and recovery](testing/workspace-storage-recovery.md) |
| Snapshot publication/adoption, periodic synchronization or whole-version choice | [Workspace synchronization](testing/workspace-synchronization.md) |
| Person-first Import review, Apply/reentry, collector policy or captured producer evidence | [Import and producer verification](testing/import-and-producer.md) |
| Signed update drain, safe restart or installed Workspace preservation | [Application updates](testing/application-updates.md) |
| Required CI jobs, focused local checks, artifacts or product-output isolation | [CI and artifacts](testing/ci-and-artifacts.md) |
| Native harness setup, Layer 3 compiled checks, fixture isolation or visual evidence | [Desktop harness operation](testing/desktop-harness.md) |
| Required native smoke journeys (1024 x 768 and 1920 x 1080) | [Required desktop scenarios](testing/required-desktop-scenarios.md) |
| Explicit 10,000-Person performance and UI scale commands, p95 gates and handoff | [Scale verification](testing/scale-verification.md) |
| Exact-candidate release gates, nightly/manual dispatch or rehearsal | [Release and manual verification](testing/release-and-manual.md) |

Add specialized guidance to its owning reference and keep this entry a concise
router.

### Retired-engine coverage reconciliation (#100)

For retired protocol coverage and its current semantic replacements, read
[storage and recovery](testing/workspace-storage-recovery.md#retired-engine-coverage-reconciliation-100).

## Moving coverage

1. Read the actual assertions at both layers before removing a desktop check.
   A similarly named test is not equivalent coverage.
2. Add missing Layer 1/2/3 assertions first and run them. Exhaustive field,
   query, note-scope, inheritance, graph, archival, compatibility, and delivery
   permutations belong in Layers 1–2; compiled-XAML wiring, bindings, focus,
   chrome, exit-copy, and responsive layout matrices belong in Layer 3.
3. Retain native WPF smoke (Layer 4) only for behaviors that require a real
   displayed HWND, OS pixels, native Win32 dialogs/clipboard/cursor, physical
   input, or real-EXE process lifecycle/update handoff.
4. Validate locally with non-UI commands, then verify native smoke on hosted CI.
   Keep missing or unexecuted work red.

## Required PR/main execution

Default local verification is non-UI:

```powershell
dotnet test tests\OrgExplorer.Core.Tests -c Release --filter Category!=HigherTierGraph
dotnet test tests\OrgExplorer.Persistence.Tests -c Release --filter Category!=Performance
dotnet test tests\OrgExplorer.Desktop.Tests -c Release
.\eng\Test-Contracts.ps1
```

Every PR and `main` push runs all eight parallel worker jobs (`core`,
`filesystem`, `contracts`, `desktop-xaml`, and the four `Desktop smoke (*)`
journeys) plus the trivial `CI` aggregator with zero PR path filtering, native
`timeout-minutes` watchdogs, and failure-only 14-day diagnostic artifacts. Read
[CI and artifacts](testing/ci-and-artifacts.md#required-prmain-execution) for
the full CI topology and
[local contract checks](testing/ci-and-artifacts.md#local-contract-checks) for
targeted selectors.

## Real desktop execution

**Use hosted Windows or a dedicated isolated interactive desktop. Local desktop
automation requires separate explicit permission.** Routine test implementation,
this strategy, and a request for CI do not grant permission to open/focus
windows on a shared workstation. An unavailable or locked interactive desktop is
a visible prerequisite failure, never a skipped assertion or permission to
change shared-machine display settings.

Before native execution, read
[harness setup](testing/desktop-harness.md#running-required-desktop-suites) and
[required desktop scenarios](testing/required-desktop-scenarios.md). For Layer 3
headless STA XAML checks and their evidence limits, read
[invisible compiled checks](testing/desktop-harness.md#invisible-compiled-checks).

## Separate scale commands and results

For unified `scale-verification.yml`, the 10,001-Person reporting-chain import
test, the 10,000-Person non-UI SQLite workload (`p95 <= 1,000 ms`), and the
isolated 1920 x 1080 `ui-scale-prefix` / `ui-scale-tail` WPF workers
(`p95 <= 1,500 ms`), read
[scale verification](testing/scale-verification.md#separate-scale-commands-and-results).

## Nightly and manual execution

For nightly `scale-verification.yml` runs on `main` and manual branch dispatch
of scale or release rehearsal, read
[nightly and manual execution](testing/release-and-manual.md#nightly-and-manual-execution).

## Active pre-publication integration

For single-hop `ci.yml` -> `release.yml` qualification, inline reusable scale
verification, emergency `skip_scale` hotfixes, once-daily 14-day metadata
renewal, and standalone `release-verification.yml` rehearsal, read
[pre-publication integration](testing/release-and-manual.md#active-pre-publication-integration).

## Isolation and remaining blockers

Use fictitious people and local images, never company exports or production
credentials. Keep fixtures/results out of product output. Dispose workflows,
streams, and application processes before cleanup.

Installer verification, owner signing/trust provisioning, and release operating
prerequisites remain separate evidence; test reorganization is not v1 acceptance
or permission to publish. The approved 1.0 criteria are in the
[App 1.0 readiness policy](app-1-0-readiness.md).
