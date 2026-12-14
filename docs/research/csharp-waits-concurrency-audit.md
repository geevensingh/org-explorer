# C# Wall-Clock Waits and Concurrency Seams Audit

**Ticket:** [#264](https://github.com/geevensingh/org-explorer/issues/264) (under map [#262](https://github.com/geevensingh/org-explorer/issues/262), *Systemic CI and test simplification*)  
**Audited revision:** `df82646f54312e1e03d16b70de4ec105a7b14dd1` (`research/csharp-waits-concurrency-audit`, based on `main`)  
**Scope:** Primary source audit of `src/OrgExplorer.Workflow`, `src/OrgExplorer.Desktop`, `tests/OrgExplorer.Core.Tests`, `tests/OrgExplorer.Persistence.Tests`, shared test helpers in `tests/`, xUnit parallelization/trait configuration, recent failed GitHub Actions `Real filesystem persistence` logs, and Roslyn anti-flake lint options.

---

## Executive Summary

| Dimension | Audited Primary-Source Finding |
|---|---|
| **Production `src/` time/async seams** | `TimeProvider` is already injected across **10** workflow/UI subsystems (**41** references), but **22** hardcoded wall-clock/timer sites remain across **10** files — most critically **`WorkspaceViewModel.NoteDrafts.cs:148`** (`Task.Delay(250)` note autosave cadence), **`WorkspaceViewModel.NoteDrafts.cs:112`** (`Task.Delay(50)` flush poll), **`WorkspaceViewModel.Exit.cs:102`** (`Task.Delay(50)` exit poll), **6** `DateTimeOffset.UtcNow` calls inside `ApplicationWorkflow` (which already holds `this.timeProvider`), and **2** `CancellationTokenSource.CancelAfter` timeouts in `Updates/`. |
| **`FileSystemWatcher` / `PeriodicTimer` / `Thread.Sleep` in `src/`** | **Zero** occurrences of all three in `src/` or C# tests. External Workspace synchronization is purely periodic polling via `TimeProvider.CreateTimer` at 60 s (`WorkspaceViewModel.Synchronization.cs:199–208`) plus explicit `SyncNow()`/`SynchronizeAsync()`. (`FileSystemWatcher` appears only in two PowerShell scripts: `eng/ScaleRunner.ps1:386` and `tests/HostedCleanup.Tests.ps1:187`.) |
| **`Core.Tests` wait/timeout/poll sites** | **89** call occurrences across **86** lines in **13** files: **5** Category (a) `TimeProvider`-replaceable (**28.8 s** of baked real-clock sleeps), **31** Category (b) explicit-gate sites (**1** `SpinWait` poll + **30** existing in-memory gate waits), and **53** Category (c) real child-process / pipe / OS file-lock waits. |
| **`Persistence.Tests` wait/timeout/poll sites** | **385** call occurrences across **379** lines in **17** files: **25** Category (a) `TimeProvider`-replaceable (**72.65 s** of baked real-clock sleeps), **349** Category (b) sites (**63** polling-loop sites including 17 `SpinWait.SpinUntil` and 42 `WaitUntil`/`AwaitSnapshot` calls + **286** existing storage-boundary gate waits), and **11** Category (c) real child-process / junction / continuous-typing durability sites. |
| **xUnit parallelization** | **Zero** `xunit.runner.json`, **zero** `[CollectionBehavior]`, **zero** `[CollectionDefinition]`/`[Collection]` attributes across all C# tests. All 35+ `Persistence.Tests` classes run concurrently under xUnit 2.9.3 default class-level parallelism (`MaxParallelThreads = Environment.ProcessorCount`, 4 on `windows-latest`). |
| **Root cause of retry-passing `filesystem` CI timeouts** | Verified in three Dec 11–12, 2026 failed `Real filesystem persistence` runs (`48936380571`, `48935689773`, `48869927643`): **(1)** full class-level parallelism runs ThreadPool-blocking `Thread.Sleep(3200)` and `ManualResetEventSlim.Wait(10–20s)` callbacks simultaneously with SQLite `PRAGMA synchronous=FULL` fsyncs; **(2)** `NoteDraftPersistenceTests` embeds a `3200 ms` `Thread.Sleep` plus the hardcoded `250 ms` autosave delay inside a `5000 ms` `WaitAsync` budget (~1.5 s headroom); **(3)** `SqliteWorkspaceTests` enforces a hard `firstCommit <= 2s` wall-clock SLA on continuous typing while 34 other persistence classes contend for NTFS and CPU (observed `2.893 s` in run `48869927643`). |
| **Cleanest mechanical anti-flake lint** | `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`PrivateAssets="all"`) + `BannedSymbols.txt` (enforced as build errors via existing `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` in `Directory.Build.props`) paired with `Microsoft.Extensions.TimeProvider.Testing` (`FakeTimeProvider`) to replace the **7** hand-rolled test clocks. |

---

## 1. Production Time, Timer, Delay, Timeout & Background-Loop Inventory (`src/`)

All `src/OrgExplorer.Workflow` (55 files) and `src/OrgExplorer.Desktop` (48 files) sources were scanned for `DateTime`/`DateTimeOffset`, `Task.Delay`, `Thread.Sleep`, `DispatcherTimer`, `PeriodicTimer`, `System.Threading.Timer`/`ITimer`, `CancellationTokenSource` timeouts, `FileSystemWatcher`, `Stopwatch`, `WaitAsync`/`Wait`/`WaitOne`, `Task.Run`, `SemaphoreSlim`, and SQLite busy timeouts.

### 1.1 Already Injectable Seams (`TimeProvider` — 10 Subsystems, 41 References)

The codebase already has a strong `TimeProvider` convention that future test simplification can build on directly:

| Subsystem | Source Location | Mechanism | Interval / Threshold | Injectable Seam |
|---|---|---|---|---|
| Workflow profile & import timestamps | `src/OrgExplorer.Workflow/ApplicationWorkflow.cs:175–189, 631`; `ApplicationWorkflow.ProfileEdit.cs:230`; `ApplicationWorkflow.ProfileHistory.cs:63, 116`; `ApplicationWorkflow.Projections.cs:31`; `ApplicationWorkflow.Synchronization.cs:670` | `timeProvider.GetUtcNow()` | N/A | `TimeProvider? timeProvider = null` in `CreateInMemory` / `CreateFileBacked` |
| Local save stall tracker | `src/OrgExplorer.Workflow/LocalSaveStatus.cs:21, 37, 53, 74–75`; `ApplicationWorkflow.cs:183`; `WorkspaceViewModel.cs:38` | `clock.GetTimestamp()`, `clock.GetElapsedTime()`, `clock.CreateTimer(...)` | `3 s` stall threshold | `TimeProvider` passed to `LocalSaveRequests` |
| Periodic Workspace snapshot sync | `src/OrgExplorer.Workflow/WorkspaceViewModel.Synchronization.cs:8–9, 199–208`; `WorkspaceViewModel.cs:37` | `synchronizationClock.CreateTimer(...)` | `60 s` due / `60 s` period | `synchronizationTimeProvider ?? timeProvider ?? TimeProvider.System` |
| Workspace opening elapsed display | `src/OrgExplorer.Workflow/WorkspaceViewModel.Opening.cs:5, 22, 38–39`; `WorkspaceOpening.cs:33`; `WorkspaceViewModel.cs:36` | `openingClock.GetTimestamp()`, `GetElapsedTime()` | `10 s` slow-open indicator | `openingTimeProvider ?? TimeProvider.System` |
| Signed update authorization & expiry | `src/OrgExplorer.Workflow/Updates/UpdateChecker.cs:7, 72`; `Updates/ReleaseChecks.cs:38, 56–58`; `Updates/UpdateInstaller.cs:20` | `(clock ?? TimeProvider.System).GetUtcNow()` | `5 min` skew / `31 d` max validity / `ExpiresAt` | `TimeProvider? clock = null` |
| WPF opening progress ticker | `src/OrgExplorer.Desktop/MainWindow.Opening.cs:10–11, 47, 62–65, 79`; `MainWindow.xaml.cs:41–42` | `openingClock.CreateTimer(...)` | `100 ms` periodic | `openingClock` ctor param |
| WPF profile copy-feedback clear | `src/OrgExplorer.Desktop/MainWindow.ProfileEdit.cs:15–16, 51–57`; `MainWindow.xaml.cs:45–48` | `copyFeedbackClock.CreateTimer(...)` | `2 s` one-shot | `copyFeedbackClock` ctor param |
| WPF automatic sync grace indicator | `src/OrgExplorer.Desktop/MainWindow.Synchronization.cs:7, 11, 153`; `MainWindow.xaml.cs:17, 37` | `synchronizationClock.CreateTimer(...)` | `1 s` one-shot | `synchronizationClock` ctor param |
| WPF adaptive reporting-tree sizing | `src/OrgExplorer.Desktop/MainWindow.TreeSizing.cs:12–13, 95, 102, 110, 122, 155`; `MainWindow.xaml.cs:51–52` | `treeSizingClock.CreateTimer(...)` | `150 ms` growth / `2 s` quiet settle | `treeSizingClock` ctor param |
| Storage phase & file-publication hooks | `src/OrgExplorer.Workflow/WorkspaceFileObserver.cs:17–21`; `WorkspaceFilePublisher.cs:13–17` | `IWorkspaceFileObserver.ObservePhase`, `IWorkspaceFilePublisher.Publish` | Synchronous phase callbacks | `fileObserver` / `filePublisher` on `CreateFileBacked` |

### 1.2 Hardcoded / Non-Injectable Time, Delay, Timer & Timeout Sites in `src/` (22 Sites Across 10 Files)

| # | File & Line | Primitive / Code | Behavior | Injectable? | Impact & Recommended Seam |
|---:|---|---|---|---|---|
| 1 | `src/OrgExplorer.Workflow/WorkspaceViewModel.NoteDrafts.cs:148` | `await Task.Delay(250).ConfigureAwait(false);` | Note autosave cadence (starts on first edit; further typing does not postpone it) | **No** (ignores `timeProvider` ctor param!) | **Highest impact.** Store `private readonly TimeProvider saveClock;` on `WorkspaceViewModel` and use `Task.Delay(TimeSpan.FromMilliseconds(250), saveClock)`. Eliminates 250 ms real delay in every autosave test. |
| 2 | `src/OrgExplorer.Workflow/WorkspaceViewModel.NoteDrafts.cs:112` | `await Task.WhenAny(saving, Task.Delay(50));` | `FlushNoteDraftsAsync` polls `LocalSave.EditsPaused` every 50 ms while `saving` is active | **No** | Replace with `Task.Delay(TimeSpan.FromMilliseconds(50), saveClock)` or an event/TCS signal raised when `LocalSave.EditsPaused` transitions to `true`. |
| 3 | `src/OrgExplorer.Workflow/WorkspaceViewModel.Exit.cs:102` | `await Task.Delay(50, cancellationToken).ConfigureAwait(false);` | `PrepareForExitCoreAsync` polls every 50 ms when no config/publish task is active | **No** | Pass `saveClock` to `Task.Delay(TimeSpan.FromMilliseconds(50), saveClock, cancellationToken)` (or await state-change notification). |
| 4 | `src/OrgExplorer.Workflow/ApplicationWorkflow.NoteDrafts.cs:75` | `var now = DateTimeOffset.UtcNow;` | New Person/Team note `CreatedAt`/`UpdatedAt` in `CaptureNoteDraft` | **No** (`this.timeProvider` exists!) | Replace with `timeProvider.GetUtcNow()`. |
| 5 | `src/OrgExplorer.Workflow/ApplicationWorkflow.NoteDrafts.cs:124` | `var now = DateTimeOffset.UtcNow;` | `SaveNewNoteDraft` `UpdatedAt` | **No** (`this.timeProvider` exists!) | Replace with `timeProvider.GetUtcNow()`. |
| 6 | `src/OrgExplorer.Workflow/ApplicationWorkflow.PersonNotes.cs:61` | `UpdatedAt = DateTimeOffset.UtcNow` | `EditPersonNoteCore` timestamp | **No** (`this.timeProvider` exists!) | Replace with `timeProvider.GetUtcNow()`. |
| 7 | `src/OrgExplorer.Workflow/ApplicationWorkflow.PersonNotes.cs:80` | `UpdatedAt = DateTimeOffset.UtcNow` | `ArchivePersonNoteCore` timestamp | **No** (`this.timeProvider` exists!) | Replace with `timeProvider.GetUtcNow()`. |
| 8 | `src/OrgExplorer.Workflow/ApplicationWorkflow.TeamNotes.cs:87` | `UpdatedAt = DateTimeOffset.UtcNow` | `EditTeamNoteCore` timestamp | **No** (`this.timeProvider` exists!) | Replace with `timeProvider.GetUtcNow()`. |
| 9 | `src/OrgExplorer.Workflow/ApplicationWorkflow.TeamNotes.cs:121` | `UpdatedAt = DateTimeOffset.UtcNow` | `ArchiveTeamNoteCore` timestamp | **No** (`this.timeProvider` exists!) | Replace with `timeProvider.GetUtcNow()`. |
| 10 | `src/OrgExplorer.Workflow/Updates/UpdateChecker.cs:25` | `timeout.CancelAfter(TimeSpan.FromSeconds(15));` | Manifest HTTP fetch timeout | **No** (ignores `clock` param!) | Use `new CancellationTokenSource(TimeSpan.FromSeconds(15), clock ?? TimeProvider.System)` linked with `cancellationToken` (.NET 8+ API). |
| 11 | `src/OrgExplorer.Workflow/Updates/UpdateInstaller.cs:46` | `timeout.CancelAfter(TimeSpan.FromMinutes(10));` | Package download timeout | **No** (ignores `clock` param!) | Use `new CancellationTokenSource(TimeSpan.FromMinutes(10), clock ?? TimeProvider.System)` linked with `cancellationToken`. |
| 12 | `src/OrgExplorer.Workflow/Updates/VelopackUpdateRestart.cs:29` | `release.RequireCurrentAuthorization(null);` | Pre-journal expiry verification | **No** (`null` -> `TimeProvider.System`) | Add optional `TimeProvider? clock = null` constructor parameter and forward it. |
| 13 | `src/OrgExplorer.Workflow/Updates/VelopackUpdateRestart.cs:33` | `release.RequireCurrentAuthorization(null);` | Pre-launch expiry verification | **No** (`null` -> `TimeProvider.System`) | Forward injected `clock`. |
| 14–16 | `src/OrgExplorer.Workflow/WorkspaceFileObserver.cs:31, 36, 69` | `Stopwatch.StartNew()` | Diagnostic wall-time measurement for `local-sqlite-read-snapshot` and `ObserveStoragePhase` | Diagnostic only | Keep real clock (non-gating telemetry). |
| 17 | `src/OrgExplorer.Workflow/ApplicationWorkflow.LocalSqlite.cs:25` | `DefaultTimeout = 1` | SQLite 1-second busy timeout (`PRAGMA synchronous=FULL`, WAL mode) | Real engine boundary | Intentional product contract (`docs/testing/workspace-storage-recovery.md`); keep real. |
| 18 | `src/OrgExplorer.Desktop/MainWindow.Exit.cs:12` | `new DispatcherTimer { Interval = 100 ms }` | `exitFeedbackTimer` refreshes `ExitDecision` panel while normal exit is pending | **No** | Convert to injected `TimeProvider.CreateTimer` + `Dispatcher.BeginInvoke` (matching `MainWindow.Opening.cs:62`). |
| 19–20 | `src/OrgExplorer.Desktop/MainWindow.Exit.cs:61, 74` | `await Task.Delay(50, token);` | `ContinueExitAsync` polls `updateHandoffPending \|\| synchronizationPending` and `CanFinishNormalExit` | **No** | Replace with `TimeProvider`-backed `Task.Delay` or `TaskCompletionSource` work notifications. |
| 21 | `src/OrgExplorer.Desktop/MainWindow.SearchFavorites.cs:22` | `new DispatcherTimer { Interval = 150 ms }` | `favoriteScrollTimer` auto-scrolls Favorites during native WPF drag-and-drop | **No** | UI-only drag timer; low priority unless tested without native WPF. |
| 22 | `src/OrgExplorer.Desktop/MainWindow.TreeActions.cs:23–24` | `new DispatcherTimer(Background) { Interval = 16 ms }` | `treeExpansionTimer` pumps `workflow.ContinuePeopleTreeExpansion()` per frame | **No** | UI-only frame pump; `ContinuePeopleTreeExpansion()` is already directly callable in Core tests. |

*(Additional non-gating visual animation: `src/OrgExplorer.Desktop/StatusIndicatorSupport.cs:23` defines a 1,100 ms WPF `DoubleAnimation` spinner.)*

### 1.3 Background Loops & Async Workers in `src/`

Only **three** autonomous background loops exist in `src/OrgExplorer.Workflow`:
1. **Note autosave worker** (`WorkspaceViewModel.NoteDrafts.cs:142–207`): `Task.Run(() => SaveLocalNoteDraftsAsync(epoch))`, waits hardcoded `Task.Delay(250)`, then drains `localNoteDrafts` sequentially. Completion is currently observable only via `FlushNoteDraftsAsync()` (which itself polls `Task.Delay(50)`!) or `WorkspaceChanged` notifications posted through `noteAutosaveContext`.
2. **Synchronization worker** (`WorkspaceViewModel.Synchronization.cs:110–182`): `Task.Run(RunSynchronization)`, triggered by `synchronizationTimer` (60 s `TimeProvider` timer) or explicit `SynchronizeAsync()`. Coalesces overlapping requests via `synchronizationRequested`. Completion is observable via the returned `Task<bool>` for explicit calls, but periodic timer ticks discard the task (`_ = RequestSynchronization(...)`, line 206), forcing tests to poll `!viewModel.IsSynchronizing` (`AwaitSnapshot` / `SpinWait.SpinUntil`).
3. **Exit preparation loop** (`WorkspaceViewModel.Exit.cs:45–104`): `PrepareForExitCoreAsync` loops with hardcoded `Task.Delay(50, cancellationToken)` until drafts flush, synchronization finishes, and `VerifyExitPublication()` passes.

Notice that **zero** `FileSystemWatcher` loops exist in `src/`. The reference to "bounded watcher events" in `docs/testing.md:13` is a leftover from the retired readable-file engine superseded by ADR 0007 and ADR 0008.

---

## 2. xUnit Parallelization & Trait Configuration

| Config / Attribute | Current State in Repository | Source Evidence |
|---|---|---|
| `xunit.runner.json` | **None** | No `xunit.runner.json` anywhere under repository root or `tests/` |
| `[assembly: CollectionBehavior(...)]` | **None** | `rg "CollectionBehavior" tests/` returned 0 matches |
| `[CollectionDefinition]` / `[Collection]` | **None** | `rg "\[Collection" tests/` returned 0 matches |
| Active xUnit version | `xunit 2.9.3`, `xunit.runner.visualstudio 3.1.5` | `OrgExplorer.Core.Tests.csproj:5–6`, `OrgExplorer.Persistence.Tests.csproj:5–6` |
| Effective parallelization | **Default full class-level parallelism** (`parallelizeTestCollections = true`, `maxParallelThreads = Environment.ProcessorCount`, which is 4 on `windows-latest`) | xUnit 2.9.3 defaults; each test class is its own parallel collection |
| Existing `[Trait("Category", ...)]` in `Core.Tests` | `Runner` (162), `Filesystem` (4: `WorkspaceCompatibilityTests` [2], `OrgExportSourceTests` [1], `OrgExportTests` [1]), `HigherTierGraph` (1: `ReportingImportTests`); remainder untagged | `Core.Tests` lane runs `Category!=HigherTierGraph` (`eng/Run-CiLane.ps1:130–131`) |
| Existing `[Trait("Category", ...)]` in `Persistence.Tests` | `Filesystem` (6: `InstallerPreservationTests` [4], `UiScaleHandoffTests` [2]), `Performance` (1: `ScaleWorkflowTests`); remaining ~713 tests untagged | `Filesystem` lane runs `Category!=Performance` (`eng/Run-CiLane.ps1:138–139`) |

Because every test class in `OrgExplorer.Persistence.Tests` is its own implicit xUnit collection, **35+ real-SQLite test classes execute simultaneously** on a 4-vCPU hosted Windows VM — combining heavy NTFS/SQLite `PRAGMA synchronous=FULL` fsyncs, Windows byte-range file locks, spawned `OrgExplorer.Storage.ProcessFixture` processes, and synchronous ThreadPool-blocking `Thread.Sleep(3200)` / `ManualResetEventSlim.Wait(10–20s)` callbacks.

---

## 3. Complete C# Test Wait-Site Census & Taxonomy

### 3.1 Primitive-by-Primitive Census

Counting every non-comment call occurrence of wait, sleep, timeout, and polling primitives (`Task.Delay`, `Thread.Sleep`, `SpinWait.SpinUntil`, `Thread.SpinWait`, `WaitUntil`/`AwaitSnapshot`, `WaitAsync`, `ManualResetEventSlim.Wait`, `WaitHandle.WaitOne`, `Process.WaitForExit`, `Task.WhenAny`, `CancellationTokenSource(timeout)`/`CancelAfter`, `WaitForCompletion`):

| Primitive | `OrgExplorer.Core.Tests` | `OrgExplorer.Persistence.Tests` | Combined |
|---|---:|---:|---:|
| `Task.Delay(...)` | 4 | 18 | **22** |
| `Thread.Sleep(...)` | 3 | 6 | **9** |
| `SpinWait.SpinUntil(...)` | 1 | 17 | **18** |
| `Thread.SpinWait(...)` | 1 | 0 | **1** |
| `WaitUntil(...)` / `AwaitSnapshot(...)` calls | 0 | 42 | **42** |
| `.WaitAsync(TimeSpan)` | 24 | 152 | **176** |
| `.WaitAsync(CancellationToken)` | 1 | 0 | **1** |
| `ManualResetEventSlim.Wait(TimeSpan)` | 11 | 115 | **126** |
| `ManualResetEventSlim.Wait()` (unbounded) | 4 | 0 | **4** |
| `WaitHandle.WaitOne(TimeSpan)` | 9 | 1 | **10** |
| `Process.WaitForExit(...)` | 28 | 9 | **37** |
| `Task.WhenAny(...)` | 0 | 6 | **6** |
| `new CancellationTokenSource(TimeSpan)` / `CancelAfter` | 0 | 19 | **19** |
| `.WaitForCompletion(TimeSpan)` | 3 | 0 | **3** |
| **Total non-clock wait/timeout/poll calls** | **89** *(86 lines, 13 files)* | **385** *(379 lines, 17 files)* | **474** *(465 lines, 30 files)* |
| *Clock/telemetry reads (separate from waits)* | *21 `Stopwatch`, 25 `UtcNow`* | *22 `Stopwatch`, 6 `UtcNow`* | *43 `Stopwatch`, 31 `UtcNow`* |

*(Shared helpers compiled into test projects add **11** sites in `tests/*.cs` — notably `HeldNotePublisher.cs:29` `Release.Wait(15s)` and `ScaleFixture.cs:274` `while (viewModel.IsSynchronizing) Thread.Sleep(10);` — plus **20** sites in linked `NoteCommitObservation.cs` [20 s loop with `Thread.Sleep(5)` and `Thread.Sleep(spacingMs)`], `HeldSnapshotAdoption.cs` [1 s `HoldBudget` + `WaitOne`], and `FinalNoteVerification.cs`.)*

### 3.2 Taxonomy Summary: Categories (a), (b), and (c)

| Category | Definition | `Core.Tests` | `Persistence.Tests` | Combined | Baked Sleep Time Eliminable |
|---|---|---:|---:|---:|---:|
| **(a) Replaceable with `TimeProvider` / `FakeTimeProvider`** | Artificial multi-second sleeps (`3200`/`4000`/`2000`/`1500`/`1200`/`1100`/`450` ms) and settle delays (`100`–`250` ms) testing stall-clock independence, exit-loop polling, or helper timing budgets | **5** | **25** | **30** | **101.45 s** (`28.80 s` Core + `72.65 s` Persistence) |
| **(b1) Polling loops replaceable with explicit async/event gates** | `SpinWait.SpinUntil`, `WaitUntil`, `AwaitSnapshot`, and their internal `Task.Delay(10)` + `CTS` loops (including 5 completely redundant synchronous-commit polls) | **1** | **63** | **64** | Eliminates busy-spin CPU contention & 10 ms poll jitter |
| **(b2) Existing explicit boundary/completion gate waits** | `ManualResetEventSlim.Wait`, `WaitAsync(5–20s)`, `CTS(10s)` coordinating held `IWorkspaceFileObserver` / `IWorkspaceFilePublisher` / `DispatchProxy` boundaries | **30** | **286** | **316** | Not sleeps; need non-starving gates, relaxed safety ceilings (e.g., 15–30 s), & I/O isolation |
| **(c) Genuine real-OS process, lock, junction, or continuous-typing latency** | Real child processes (`Storage.ProcessFixture`, `Installer.ProcessFixture`, `BoundedProcessRunner`, `OrgExport` CLI), Windows pipes/Job Objects, `.source-lock` OS `FileShare.None`, `mklink /J` junctions, and real SQLite WAL continuous-typing durability | **53** | **11** | **64** | Keep real-clock; isolate in non-parallelized xUnit `[Collection]` |
| **Total** | | **89** | **385** | **474** | **101.45 s** |

### 3.3 Per-File Classification Matrix

#### `tests/OrgExplorer.Core.Tests` (89 sites across 13 files)

| File | Total | (a) `TimeProvider` | (b1) Poll -> Gate | (b2) Existing Gate | (c) Real OS/Process | Notes & Primary-Source Citations |
|---|---:|---:|---:|---:|---:|---|
| `SearchFavoriteTests.cs` | 20 | 1 | 0 | 19 | 0 | **L824:** `Thread.Sleep(3200)` (x2 scopes = 6.4 s blocking ThreadPool!) in `Tree_actions_retain_the_open_profile...`; 19 `MRES.Wait`/`WaitAsync(5–10s)` gates around in-memory `NoteSaveDisposalBoundary`. |
| `BoundedProcessRunnerTests.cs` | 18 | 0 | 0 | 0 | 18 | Real Windows Job Objects & child process lifecycles (`Process.WaitForExit` x10, `WaitOne` x4 incl. 350/400 ms negative checks, `WaitAsync` x4). |
| `OpeningWindowDiscoveryTests.cs` | 12 | 0 | 0 | 0 | 12 | Real child stdout/stderr pipe draining & diagnostic deadline enforcement (`L254` `Thread.Sleep(25)`, `WaitForExit` x4, `WaitForCompletion` x3). |
| `UninstallProcessTests.cs` | 9 | 0 | 0 | 0 | 9 | Real `OrgExplorer.Installer.ProcessFixture` deferred cleanup (`WaitForExit` x4, `WaitOne` x3 incl. 500 ms negative check, `WaitAsync` x2). |
| `AutomaticHostLifecycleTests.cs` | 5 | 0 | 0 | 0 | 5 | Real owned no-window child process exit (`WaitForExit` x4, `WaitOne` x1). |
| `OrgExportTests.cs` | 5 | 0 | 0 | 0 | 5 | **L2187:** `Thread.Sleep(5.5s)` holding real OS `.source-lock` (`FileShare.None`) to test lock contention; 3 `WaitForExit` + 1 `MRES.Wait` (`[Trait("Category", "Filesystem")]`). |
| `ExternalRefreshWorkflowTests.cs` | 4 | 1 | 1 | 2 | 0 | **L137:** `Task.Delay(3200)` (x2 scopes = 6.4 s); **L155:** `SpinWait.SpinUntil(() => ...IsSaving != true)` -> replace with `WorkspaceChanged` TCS. |
| `PersonAttributeTests.cs` | 4 | 1 | 0 | 3 | 0 | **L197:** `Task.Delay(3200)` (x2 cases = 6.4 s) in `VerifyOriginalPreferredNameTyping`. |
| `TeamNoteTests.cs` | 4 | 1 | 0 | 3 | 0 | **L123:** `Task.Delay(3200)` (3.2 s) in `VerifyInheritedSecondaryNavigation`. |
| `PersonNoteTests.cs` | 3 | 1 | 0 | 2 | 0 | **L203:** `Task.Delay(3200)` (x2 scopes = 6.4 s) in `VerifyInFlightDiscard`; **L185:** historical 6 s `WaitAsync` flake (`NOTE-SAVE-CORE-ENTRY-REFUSAL`). |
| `ReleaseSignerInteropTests.cs` | 3 | 0 | 0 | 0 | 3 | Real PowerShell signer interop child process (`WaitForExit` x3). |
| `HarnessRuntimeTests.cs` | 1 | 0 | 0 | 0 | 1 | `L121`: `Thread.SpinWait(25)` CPU-time delta probe. |
| `ReleaseUpdateTests.cs` | 1 | 0 | 0 | 1 | 0 | `L263`: `Response.Task.WaitAsync(cancellationToken)` mock feed seam. |
| **Subtotal** | **89** | **5** | **1** | **30** | **53** | |

#### `tests/OrgExplorer.Persistence.Tests` (385 sites across 17 files)

| File | Total | (a) `TimeProvider` | (b1) Poll -> Gate | (b2) Existing Gate | (c) Real OS/WAL | Notes & Primary-Source Citations |
|---|---:|---:|---:|---:|---:|---|
| `WorkspaceSnapshotTests.cs` | 211 | 13 | 43 | 155 | 0 | **L2449:** `Task.Delay(3200)` (x3 kinds = 9.6 s); **L3994,4003:** `Thread.Sleep(1200)` (3.6 s); **L709,718,893,1041,1116,1170:** 6 `Task.Delay(100–250)` + 4 `Task.WhenAny`; **38** `AwaitSnapshot` (10 ms poll) + **3** `SpinWait.SpinUntil` + 2 loop internals (`L4377–4378`). |
| `SqliteRecoveryTests.cs` | 70 | 1 | 5 | 56 | 8 | **L330:** `Task.Delay(3200)` (x2 scopes = 6.4 s, **Dec 12 CI timeout at L320**); **5** `SpinWait.SpinUntil` (`L103,180,243,350,1059`); **8** real `Storage.ProcessFixture` crash/exit process waits (`WaitForExit` x7, `WaitOne` x1). |
| `SqliteWorkspaceTests.cs` | 34 | 9 | 6 | 18 | 1 | **L780** (`50/1200` ms), **L1057** (`3200` ms x2), **L1131** (`3200` ms x2), **L1251** (`2000` x2 + `4000` x2 = 12 s), **L1632** (`1500` + `3200` ms), **L1435,1446,1452,1490** (`NoteCommitObservation` synthetic `1100`/`450` ms sleeps); **4** `WaitUntil` + 2 internals (`L1294–1295`); **L1367:** `Continuous_typing_becomes_durable...` (**Dec 11 CI failure at L1383**). |
| `WorkspaceOpeningTests.cs` | 15 | 0 | 0 | 15 | 0 | 10 `WaitAsync(10s)` + 5 `MRES.Wait(20s)` on real SQLite open/WAL/cancellation boundaries. |
| `NoteDraftPersistenceTests.cs` | 12 | 1 | 2 | 9 | 0 | **L442:** `Thread.Sleep(3200)` inside `ObservePhase` (**Dec 11 & Dec 12 CI timeouts at L125, L166**); **L71,126:** 2 `SpinWait.SpinUntil`; **L321:** historical 5 s `NOTE-SAVE-ENTRY-REFUSAL` timeout. |
| `SearchFavoritePersistenceTests.cs` | 10 | 0 | 3 | 7 | 0 | **L837,844:** 2 redundant `SpinWait.SpinUntil(() => reader.RefreshWorkspace() && ...)` after synchronous writer commit; **L570:** 1 `SpinWait.SpinUntil` on periodic sync completion. |
| `SqlitePublicReaderCausalityTests.cs` | 6 | 1 | 0 | 5 | 0 | **L159:** `Thread.Sleep(3200)` (x2 scopes = 6.4 s) inside `NotificationContextScope.Post`! |
| `WalWorkspaceTests.cs` | 5 | 0 | 1 | 4 | 0 | **L37:** `SpinWait.SpinUntil(() => control.Read()?.Held == true, 5s)`; 4 held WAL reader/publish gates. |
| `AutomaticUpdateTests.cs` | 4 | 0 | 0 | 4 | 0 | 3 `WaitAsync(10s)` + 1 `MRES.Wait(15s)` on real update staging/publication gates. |
| `PersonArchivalPersistenceTests.cs` | 3 | 0 | 3 | 0 | 0 | **L223,233,238:** 3 completely redundant `SpinWait.SpinUntil(() => reader.RefreshWorkspace() && ...)` after synchronous SQLite commits. |
| `FinalNoteVerificationTests.cs` | 3 | 0 | 0 | 3 | 0 | 2 `MRES.Wait(5–10s)` + 1 `WaitAsync(10s)` on held note Commit gate. |
| `ExternalRefreshTests.cs` | 3 | 0 | 0 | 3 | 0 | 1 `MRES.Wait(5s)` + 2 `WaitAsync(5s)` on snapshot selection gate. |
| `WorkspaceWriteObservationTests.cs` | 3 | 0 | 0 | 3 | 0 | **L76:** `entered.Task.WaitAsync(5s)` (**Dec 12 CI timeout under ThreadPool starvation**). |
| `UpdateSettingsTests.cs` | 2 | 0 | 0 | 2 | 0 | 2 `WaitAsync(5s)` on loopback HTTP feed `LocalReleaseServer`. |
| `PhotoTests.cs` | 2 | 0 | 0 | 0 | 2 | `L329,347`: `cmd /c mklink /J` / `rmdir` junction process `WaitForExit(10000)`. |
| `SqliteShmRecoveryTests.cs` | 1 | 0 | 0 | 1 | 0 | `L47`: `MRES.Wait(15s)` in `ShmReadBoundary` (delegates to `SqliteRecoveryTests.AssertAbruptCommitRecovery`). |
| `WorkspaceReadLifetimeTests.cs` | 1 | 0 | 0 | 1 | 0 | `L38`: `started.Wait(5s)` coordinating 20 real note/favorite writes vs long-running reader. |
| **Subtotal** | **385** | **25** | **63** | **286** | **11** | |

### 3.4 The Systemic "3200 ms Wall-Clock Regression" Pattern

A single recurring anti-pattern accounts for **>85%** of all intentional test sleeps across both assemblies:

1. `LocalSaveRequests` (`src/OrgExplorer.Workflow/LocalSaveStatus.cs:37, 74`) enforces a 3-second stall threshold via injected `TimeProvider`.
2. When earlier tests used `TimeProvider.System`, slow hosted runners occasionally crossed 3 s during held-writer tests and falsely tripped `LocalSavePhase.Stalled`.
3. Fixes injected frozen test clocks (`SaveClock`, `FaultOutcomeClock`, `DiscardContractClock`, `NoteFailureClock`, `NavigationContractClock`, `PreferredNameContractClock`) **and then added 3,200 ms (or 2,000/4,000 ms) real `Task.Delay` / `Thread.Sleep` companion cases** to assert that wall time does not advance the frozen clock (`docs/testing/note-writing.md:27–57`, `docs/testing/workspace-storage-recovery.md:90–102`).
4. In reality, sleeping 3.2 real seconds while holding a `ManualResetEventSlim.Wait(...)` or blocking a `SynchronizationContext.Post` / `ObservePhase` callback **starves the .NET ThreadPool and directly causes the 5-second admission timeouts in neighboring parallel tests**. Once `WorkspaceViewModel.NoteDrafts.cs:148` uses `TimeProvider` and tests share `FakeTimeProvider` (verifying `LocalSaveRequests` stall boundaries explicitly via `clock.Advance(TimeSpan.FromSeconds(3))` as `SearchFavoriteTests.cs:916–921` already does), all **101.45 s** of synthetic sleeps collapse to **0 ms**.

---

## 4. Flake Hotspots & Live CI Failure Attribution

### 4.1 Verified Recent `Real filesystem persistence` Failures (Dec 11–12, 2026)

Inspecting the three most recent failed `Real filesystem persistence` CI runs (`gh run view --log-failed`) pinpoints **four exact failure sites** — every single one a wall-clock timeout or hard latency assertion under parallel class contention:

| CI Run / Job | Failing Test | Exact Source Site | Observed Failure & Causal Mechanism |
|---|---|---|---|
| Run `48935689773` (Job `150508335250`, 2026-12-12) | `NoteDraftPersistenceTests.Commit_and_followup_read_failure_...` `(Team, 3200)` | `NoteDraftPersistenceTests.cs:125` | `System.TimeoutException` at `await app.FlushNoteDraftsAsync().WaitAsync(5s)` [7 s]. Hardcoded `250 ms` autosave delay + SQLite WAL `1 s` busy timeout (`DefaultTimeout = 1`) + NTFS/ThreadPool starvation from 34 parallel classes exceeded 5 s. |
| Run `48869927643` (Job `150283333884`, 2026-12-11) | `NoteDraftPersistenceTests.Commit_and_followup_read_failure_...` `(Person, 3200)` | `NoteDraftPersistenceTests.cs:166` | `System.TimeoutException` at `await app.RetryNoteDraftAsync(...).WaitAsync(5s)` [8 s]. **Structurally broken budget:** `RetryNoteDraftAsync` waits `250 ms` hardcoded `Task.Delay` (`WorkspaceViewModel.NoteDrafts.cs:148`) + **`3200 ms` `Thread.Sleep`** (`NoteDraftPersistenceTests.cs:442`) + `PRAGMA synchronous=FULL` fsync = **~3.45 s burned before real I/O even starts**, leaving only ~1.5 s inside a 5 s timeout! |
| Run `48869927643` (Job `150283333884`, 2026-12-11) | `SqliteWorkspaceTests.Continuous_typing_becomes_durable_before_idle_and_finishes_with_exact_latest_writing` `(Team)` | `SqliteWorkspaceTests.cs:1383` | `First completed independent durable read took 00:00:02.8928584; temporary acceptance 2s, original goal 1s.` Runs 25 × `Task.Delay(60)` + 25 full `OpenWorkspace` reads against real SQLite WAL while 34 parallel persistence classes saturate disk fsyncs and CPU. |
| Run `48936380571` (Job `150510603191`, 2026-12-12) | `SqliteWorkspaceTests.Lost_note_acknowledgment_reconciliation_survives_delayed_after_commit_return` `(Person)` | `SqliteRecoveryTests.cs:320` | `System.TimeoutException` at `await committed.Task.WaitAsync(5s)` [5 s]. Autosave `Task.Run` -> `Task.Delay(250)` -> real SQLite commit did not reach `AfterSuccessfulSave` within 5 s because concurrent tests held ThreadPool threads in `Thread.Sleep(3200)` and `ManualResetEventSlim.Wait(10–15s)`. |
| Run `48936380571` (Job `150510603191`, 2026-12-12) | `WorkspaceWriteObservationTests.Public_read_End_callback_can_be_held_without_blocking_a_real_independent_commit` | `WorkspaceWriteObservationTests.cs:76` | `System.TimeoutException` at `await entered.Task.WaitAsync(5s)` [5 s]. A trivial `Task.Run(() => reader.OpenWorkspace(...))` took >5 s just to reach `local-sqlite-read-snapshot` `End` — pure ThreadPool + NTFS starvation from sibling parallel classes (confirmed by both failures happening at `[xUnit.net 00:00:09.78]` in the exact same burst!). |

### 4.2 Historical Recurring Flakes Confirmed by `docs/ci-reliability-audit.md`

Cross-checking against `docs/ci-reliability-audit.md:260–280` confirms the exact same causal family in earlier runs:
- **Filesystem 5 s admission refusals (`NOTE-SAVE-ENTRY-REFUSAL`):** `NoteDraftPersistenceTests.Retaining_newer_typing_does_not_wait_behind_in_flight_IO_and_uses_the_successful_base` (`NoteDraftPersistenceTests.cs:321`, `boundary.Entered.Wait(5s)` — runs `44383352513/1`, `44591924656/2`, `45123281436/1`).
- **Core 5 s -> 6 s admission refusals (`NOTE-SAVE-CORE-ENTRY-REFUSAL`):** `PersonNoteTests.VerifyInFlightDiscard` (`PersonNoteTests.cs:185`, `admitted.Task.WaitAsync(6s)` — runs `44998243412/1`, `45136206509/1`, `45509328822/1`). Driven by hardcoded `Task.Delay(250)` + parallel `Core.Tests` classes running `Thread.Sleep(3200)` (`SearchFavoriteTests.cs:824`), `Thread.Sleep(5.5s)` (`OrgExportTests.cs:2187`), and real child processes (`BoundedProcessRunnerTests`, `UninstallProcessTests`).
- **Stale-SHM file-in-use contention:** `SqliteShmRecoveryTests` / `SqliteRecoveryTests.AssertAbruptCommitRecovery` (run `45519388019/2`, passing on retry attempt 3 at identical SHA).

### 4.3 Hard Wall-Clock Latency Assertions in Lower-Tier Persistence Tests

Only **two** tests in `Persistence.Tests` assert hard wall-clock latency SLAs (excluding `Category=Performance` `ScaleWorkflowTests`):
1. `SqliteWorkspaceTests.cs:1383` — `Assert.True(firstCommit <= TimeSpan.FromSeconds(2), ...)` in `Continuous_typing_becomes_durable_before_idle_and_finishes_with_exact_latest_writing` (**active Dec 11 CI flake**).
2. `SqliteWorkspaceTests.cs:790` — `Assert.True(navigation.Elapsed < TimeSpan.FromSeconds(1), "Draft/browse operations waited behind SQLite I/O.")` in `Held_profile_commit_never_blocks_browsing_or_overwrites_newer_owner_drafts` (in-memory browse while commit is held; still vulnerable to GC/ThreadPool stalls when 34 parallel classes run).
*(Plus `SqliteWorkspaceTests.cs:1463` asserts `collectedMs - observedMs >= 1000` only to validate its own `Task.Delay(1100)`, and `WorkspaceSnapshotTests.cs:3994–4025` tests `HeldSnapshotAdoption`'s 1 s `HoldBudget` via `Thread.Sleep(1200)` — both vanish once `NoteCommitObservation` and `SnapshotAdoptionCommitControl` accept `TimeProvider`.)*

---

## 5. Mechanical Anti-Flake Lint Recommendation

### 5.1 Current Repo Tooling State

- `Directory.Build.props` (`Directory.Build.props:1–8`) already enforces `<TargetFramework>net10.0</TargetFramework>`, `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, and **`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`**.
- No `.editorconfig`, no `BannedSymbols.txt`, and no custom Roslyn analyzers exist today; only `xunit.analyzers 1.18.0` is restored transitively via `xunit 2.9.3` (`packages.lock.json:21, 119`).
- `NuGet.Config` uses `nuget.org`, and `eng/Run-CiLane.ps1` restores with `--locked-mode` (`packages.lock.json` must be updated alongside any new package reference).

### 5.2 Recommended Mechanism: `Microsoft.CodeAnalysis.BannedApiAnalyzers` + `.editorconfig` + `FakeTimeProvider`

1. **Add `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`PrivateAssets="all"`)** to `Directory.Build.props` (conditioned on `$(IsTestProject) == 'true'` initially, then expanded to `OrgExplorer.Workflow` once the 11 workflow sites in §1.2 are migrated).
   - Because `PrivateAssets="all"` makes it compile-time-only, it **never leaks into product output** (preserving `docs/testing.md` product-output isolation).
   - Because `Directory.Build.props` already sets `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, every `RS0030` violation fails `dotnet build`/`dotnet test` deterministically with zero extra CI scripts.
   - **Why Roslyn `BannedSymbols.txt` beats grep/PowerShell checks:** Roslyn matches exact **documentation comment IDs (overloads)**, so it bans real-clock overloads while **explicitly allowing** `TimeProvider`-aware overloads:

```text
# BannedSymbols.tests.txt (AdditionalFiles for test projects)
M:System.Threading.Thread.Sleep(System.Int32);Use FakeTimeProvider.Advance or an explicit synchronization gate instead of wall-clock Thread.Sleep.
M:System.Threading.Thread.Sleep(System.TimeSpan);Use FakeTimeProvider.Advance or an explicit synchronization gate instead of wall-clock Thread.Sleep.
M:System.Threading.Tasks.Task.Delay(System.Int32);Use Task.Delay(TimeSpan, TimeProvider) with FakeTimeProvider or an explicit completion gate.
M:System.Threading.Tasks.Task.Delay(System.Int32,System.Threading.CancellationToken);Use Task.Delay(TimeSpan, TimeProvider, CancellationToken) with FakeTimeProvider.
M:System.Threading.Tasks.Task.Delay(System.TimeSpan);Use Task.Delay(TimeSpan, TimeProvider) with FakeTimeProvider or an explicit completion gate.
M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken);Use Task.Delay(TimeSpan, TimeProvider, CancellationToken) with FakeTimeProvider.
M:System.Threading.SpinWait.SpinUntil(System.Func{System.Boolean});Use an event-driven TaskCompletionSource gate instead of CPU-spinning SpinWait.SpinUntil.
M:System.Threading.SpinWait.SpinUntil(System.Func{System.Boolean},System.Int32);Use an event-driven TaskCompletionSource gate instead of CPU-spinning SpinWait.SpinUntil.
M:System.Threading.SpinWait.SpinUntil(System.Func{System.Boolean},System.TimeSpan);Use an event-driven TaskCompletionSource gate instead of CPU-spinning SpinWait.SpinUntil.
P:System.DateTime.Now;Inject TimeProvider / FakeTimeProvider instead of reading system wall clock.
P:System.DateTime.UtcNow;Inject TimeProvider / FakeTimeProvider instead of reading system wall clock.
P:System.DateTimeOffset.Now;Inject TimeProvider / FakeTimeProvider instead of reading system wall clock.
P:System.DateTimeOffset.UtcNow;Inject TimeProvider / FakeTimeProvider instead of reading system wall clock.
```

   - Genuine Category (c) sites (e.g. `SqliteWorkspaceTests.Continuous_typing_becomes_durable...` or `OpeningWindowDiscoveryTests` pipe wait) opt out explicitly with `#pragma warning disable RS0030 // Category (c): real SQLite WAL continuous-typing durability` so every real-clock wait is visible and review-gated.

2. **Add a root `.editorconfig`** to reinforce `dotnet_diagnostic.RS0030.severity = error` in IDEs and enable already-installed `xunit.analyzers` anti-blocking diagnostics (e.g., `dotnet_diagnostic.xUnit1031.severity = error` to prevent synchronous `.Wait()`/`.Result` ThreadPool starvation in async test methods).

3. **Adopt `Microsoft.Extensions.TimeProvider.Testing` (`FakeTimeProvider`)** in `Core.Tests` and `Persistence.Tests` to replace the **7** duplicated minimal `TimeProvider` subclasses (`SaveClock`, `SnapshotClock`, `FaultOutcomeClock`, `DiscardContractClock`, `NoteFailureClock`, `NavigationContractClock`, `PreferredNameContractClock`). `FakeTimeProvider` natively supports `Task.Delay(TimeSpan, TimeProvider)`, `CreateTimer`, `GetTimestamp`, `GetUtcNow`, and `new CancellationTokenSource(TimeSpan, TimeProvider)`.

---

## 6. Prioritized Action Sequence for Map #262

1. **Wire `TimeProvider` through the remaining `OrgExplorer.Workflow` seams** (zero behavior change on `TimeProvider.System`):
   - Store `saveClock = timeProvider ?? TimeProvider.System` in `WorkspaceViewModel` and pass it to `Task.Delay(250, saveClock)` (`WorkspaceViewModel.NoteDrafts.cs:148`), `Task.Delay(50, saveClock)` (`WorkspaceViewModel.NoteDrafts.cs:112`), and `Task.Delay(50, saveClock, cancellationToken)` (`WorkspaceViewModel.Exit.cs:102`).
   - Replace the 6 `DateTimeOffset.UtcNow` calls in `ApplicationWorkflow.{NoteDrafts,PersonNotes,TeamNotes}.cs` with `timeProvider.GetUtcNow()`.
   - Pass `clock` into `CancellationTokenSource` timeouts in `UpdateChecker.cs:25` and `UpdateInstaller.cs:46`, and inject `clock` into `VelopackUpdateRestart.cs:29, 33`.
   - *(Optional high-leverage test seam)* Expose an internal `WaitForSynchronizationIdleAsync()` / `WaitForAutosaveIdleAsync()` or `WorkspaceChanged`-backed test helper to eliminate the 42 `WaitUntil`/`AwaitSnapshot` and 12 `SpinWait.SpinUntil` polls.
2. **Delete the 101.45 s of Category (a) synthetic `3200`/`4000`/`2000`/`1200`/`1100` ms test sleeps** by migrating those 30 sites to `FakeTimeProvider` (plus replacing the 5 redundant `SpinWait.SpinUntil(() => reader.RefreshWorkspace() && ...)` calls with direct synchronous assertions and converting the remaining 12 `SpinWait.SpinUntil` + 42 `WaitUntil`/`AwaitSnapshot` calls to event-driven `TaskCompletionSource` helpers).
3. **Isolate real-I/O and child-process tests from class-level contention:**
   - Put `OrgExplorer.Persistence.Tests` real-SQLite/WAL/process classes (or the entire `Persistence.Tests` assembly once the 72.65 s of fake sleeps are removed) into a non-parallelized xUnit collection (`[CollectionDefinition("RealFilesystemStorage", DisableParallelization = true)]` or `xunit.runner.json` `parallelizeTestCollections: false` for `Persistence.Tests`), and group `Core.Tests` real-process/lock classes (`BoundedProcessRunnerTests`, `OpeningWindowDiscoveryTests`, `UninstallProcessTests`, `AutomaticHostLifecycleTests`, `OrgExportTests`, `ReleaseSignerInteropTests`) into a `[Collection("RealProcessRunner")]` so they cannot starve in-memory workflow tests.
   - Raise safety-net gate timeouts on real SQLite I/O boundaries from `5 s` to `15–20 s` (they only fire on genuine deadlocks, never slow healthy runs).
   - Isolate `SqliteWorkspaceTests.Continuous_typing_becomes_durable...` in its own non-parallelized collection (or evaluate whether the hard 2 s wall-clock SLA belongs solely in dedicated scale/timing telemetry rather than parallel PR CI).
4. **Lock the floor with `Microsoft.CodeAnalysis.BannedApiAnalyzers` + `BannedSymbols.txt` + `.editorconfig`** so no new `Thread.Sleep`, unclocked `Task.Delay`, `SpinWait.SpinUntil`, or `DateTimeOffset.UtcNow` can re-enter `Core.Tests`, `Persistence.Tests`, or `OrgExplorer.Workflow`.
