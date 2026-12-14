# Audit of `OrgExplorer.Desktop.Smoke` Coverage and Native-vs-Lower-Layer Boundaries

> **Wayfinder ticket:** [#265](https://github.com/geevensingh/org-explorer/issues/265) (Map [#262](https://github.com/geevensingh/org-explorer/issues/262) — *Systemic CI and test simplification*)  
> **Audited revision:** `df82646f` (`research/desktop-smoke-coverage-audit`, branched from `main`)  
> **Primary sources:** All 94 `.cs` files in `tests/OrgExplorer.Desktop.Smoke/`, manifests in `tests/*.json`, `eng/Run-CiLane.ps1`, `.github/workflows/ci.yml`, `tests/OrgExplorer.Core.Tests/`, `tests/OrgExplorer.Persistence.Tests/`, `src/OrgExplorer.Desktop/`, and live GitHub Actions job/artifact telemetry from recent `ci.yml` runs (`49353325603`, `49348880818`, `49348833885`, `49243911530`, `49241967536`).

---

## 1. Executive Summary & Headline Metrics

`OrgExplorer.Desktop.Smoke` has inverted the repository's test pyramid. Rather than serving as a thin representative WPF smoke layer (the stated goal of `docs/testing.md`), it has absorbed domain permutations, multi-process storage/exit matrices, a 20,248-line headless compiled-XAML suite, and 25× repeated UIA context-menu/resize matrices:

| Metric | Primary-source figure | Source |
|---|---|---|
| `tests/OrgExplorer.Desktop.Smoke` size | **94 `.cs` files, 38,997 lines** | Direct file count at `df82646f` |
| `src/OrgExplorer.Desktop` size (all `.cs` + `.xaml`) | **44 files, 8,799 lines** (`Desktop.Smoke` is **4.43×** larger than the WPF app; **2.14×** larger than all of `src/` at 18,224 lines) | Direct file count at `df82646f` |
| Lower-layer test suites combined | `OrgExplorer.Core.Tests`: 38 files / 17,567 lines / 554 `[Fact]`/`[Theory]`; `OrgExplorer.Persistence.Tests`: 36 files / 18,026 lines / 370 `[Fact]`/`[Theory]` (**35,593 lines combined** — smaller than `Desktop.Smoke` alone) | Direct scan of `tests/OrgExplorer.*.Tests/` |
| Headless compiled-XAML inside `Desktop.Smoke` | **39 files, 20,248 lines (51.9%)** assert `window.IsVisible == false` and `HWND == 0` (`CompiledXaml.cs:248–254`), yet run inside the native `desktop (workspace)` VM job | `CompiledXaml.cs`, `eng/Run-CiLane.ps1:174–183` |
| Hidden embedded SQLite native suite inside `compatibility-settings` | **11 files, 4,814 lines (12.3%)** executed inside one ordinary scenario, launching **21 extra native WPF processes** on top of 6 compatibility launches (**27 launches total**, **297–402s**) | `WorkspaceCompatibilityFlow.cs:11,158`, `LocalSqliteWorkspace.cs:408–534`, `WorkspaceExit.Native.cs:76–157` |
| `Core.Tests` spent testing `Desktop.Smoke` harness helpers | **19 of 38 files (5,051 lines / 28.8%; 220 of 554 tests / 39.7%)** exist solely to unit-test 20 linked harness-helper files from `Desktop.Smoke` | `tests/OrgExplorer.Core.Tests/OrgExplorer.Core.Tests.csproj` |
| Required PR native CI cost (4 jobs) | **14.3 – 20.6 min** critical-path wall clock (timeouts: 15m / 15m / 35m / 30m); **45.6 – 63.8 runner-minutes** per clean PR pass | GitHub Actions runs `49353325603`–`49241967536` |
| Where active native time actually goes | **~70–85%** in UIA `TreeScope.Descendants` tree walks (`UiaDiscovery`) + `100ms` `Thread.Sleep` polling (`NativeWait`/`Observation`) across duplicated journeys & 25× tree-menu/resize matrices. **PNG captures (~8s total across 295 PNGs) and `ReadPhotoPixels`/`ScreenContrast` (~1.1s total) are <1%.** | `HarnessRuntime` `DIAGNOSTIC:` logs in run `49353325603` artifacts |
| Candidate thin PR desktop smoke target | **4 focused journeys** on **1 VM (~4.3–5.0 min)** or **2 parallel VMs (<3.8 min wall-clock / ~5.8 runner-min)** — an **87–92% reduction in native runner-minutes** with zero loss of truly-native WPF coverage | Section 6 below |

---

## 2. Complete 94-File Inventory of `tests/OrgExplorer.Desktop.Smoke/`

Every `.cs` file in `tests/OrgExplorer.Desktop.Smoke/` falls into one of six mutually exclusive architectural buckets (verified exhaustive: 94 files, 38,997 lines):

| Bucket | Files | Lines | Share | Role & primary files |
|---|---:|---:|---:|---|
| **1. Ordinary native UIA scenarios** | 12 | 6,749 | 17.3% | `ProfileJourney.cs` (1,533), `SearchFavorites.cs` (1,187), `ImportReview.cs` (584), `HistoricalTeamContext.cs` (579), `PhotoSmoke.cs` (544), `WorkspaceCompatibilityFlow.cs` (491), `PersonNotes.cs` (484), `ExternalRefresh.cs` (365), `PersonArchival.cs` (353), `UpdateSettingsFlow.cs` (320), `NavigationFeedback.cs` (217), `ApplicationIcon.cs` (92) |
| **2. High-resolution responsive overlay** | 1 | 1,740 | 4.5% | `AdaptiveWorkspace.cs` (1,740) — called from `SearchFavorites.cs`, `NavigationFeedback.cs`, and `HistoricalTeamContext.cs` when `responsive: true` |
| **3. Embedded SQLite native & dual (compiled+native) suite** | 11 | 4,814 | 12.3% | `LocalSqliteWorkspace.cs` (1,498), `SnapshotSynchronization.cs` (601), `WorkspaceExit.Process.cs` (454), `LocalSaveRecovery.cs` (435), `LocalSqliteImports.cs` (349), `AutomaticSnapshotSynchronization.cs` (319), `WorkspaceExit.Native.cs` (313), `AutomaticSnapshotNativeObservation.cs` (288), `WorkspaceOpening.Native.cs` (264), `WorkspaceVersions.cs` (200), `HeldSnapshotHost.cs` (93) |
| **4. Headless compiled-XAML & BAML contract checks** | 39 | 20,248 | 51.9% | `CompiledXaml.cs` (6,792), `QuietSaveStatusContracts.cs` (1,718), `CompiledTreeGrowth.cs` (1,427), `CompiledWorkspaceOpening.cs` (687), `ContextualInfobarContracts.cs` (673), `ImportPreviewSynchronization.cs` (608), `PreferredNameRetention.cs` (603), `UnifiedInfobarNoticesContracts.cs` (556), `HostedAcknowledgmentContracts.cs` (515), `UpdateYieldReproduction.cs` (504), `HostedOrdinaryFixtureStateContracts.cs` (422), `IncomingSmokePublicationContracts.cs` (413), `ImportObservationLifetime.cs` (383), `Actual39FunctionalContracts.cs` (382), `HostedClosePublicationContracts.cs` (369), `CompactIdentityContracts.cs` (352), `WorkspaceExit.cs` (350), `KeyboardShortcutsContracts.cs` (348), `ActualC38NoteReadinessContracts.cs` (326), `CompiledRichNavigation.cs` (262), `CurrentSearchStorage.cs` (245), `Current1eeeNoteContracts.cs` (238), `HostedNoteModeContracts.cs` (209), `HostedCutoverContracts.cs` (200), `ImportApplyObservation.cs` (177), `RichHostRestorationContracts.cs` (173), `AutomaticInputScrollReplay.cs` (142), `WorkspaceExit.Startup.cs` (138), `HostedMutationFeedbackContracts.cs` (134), `NoteReadDemandContracts.cs` (121), `NormalClosePreparationContracts.cs` (118), `ConfiguredTransportCloseContracts.cs` (110), `HostedRecoveredCopyContract.cs` (102), `ImportRecoveryAdmission.cs` (98), `IndependentNoteLeaveContract.cs` (86), `ManagerChoiceDemand.cs` (79), `LegacySaveFeedback.cs` (74), `HostedIncomingContract.cs` (62), `RichHandoffContracts.cs` (52) |
| **5. Explicit scale & installer native flows (non-PR)** | 4 | 1,305 | 3.3% | `ScaleFlow.cs` (758), `RichScaleSynchronization.cs` (309), `InstallerLifecycle.cs` (144), `InstalledAutomaticUpdate.cs` (94) |
| **6. Harness infrastructure & pure-logic helpers** | 27 | 4,141 | 10.6% | `Program.cs` (852), `StartupDiagnostics.cs` (475), `ControlReadiness.cs` (368), `BoundedProcessRunner.cs` (349), `HeldSnapshotAdoption.cs` (232), `InitialsRejectionEvidence.cs` (193), `TreeItemRealization.cs` (190), `HarnessRuntime.cs` (167), `HostedDisplay.cs` (159), `VisualEvidence.cs` (136), `NoteCommitObservation.cs` (127), `LocalWorkObservation.cs` (104), `SmokeScenarioRunner.cs` (88), `SnapshotNativeUsability.cs` (86), `ImportNavigationTiming.cs` (84), `HostedDisplayPreparation.cs` (70), `DesktopScenarioSelection.cs` (68), `AutomaticHostLifecycle.cs` (60), `ProfileSubmission.cs` (60), `ControlObservation.cs` (47), `ClipboardObservation.cs` (45), `MainReadingNavigation.cs` (39), `FinalNoteVerification.cs` (34), `WorkspaceRestoration.cs` (33), `NavigationRejection.cs` (27), `RetryRejection.cs` (25), `PersonSelection.cs` (23) |
| **Total** | **94** | **38,997** | **100.0%** | |

---

## 3. Scenario-by-Scenario Assertion Map & 3-Way Boundary Classification

Classification legend:
- **(a) Strictly native desktop / UIA:** Requires a live Windows process + HWND, OS display/DPI, Win32 common dialog (`OpenFileDialog`/`OpenFolderDialog`), real OS clipboard / `OpenClipboard` lock, `GetCursorInfo` hardware cursor, physical `keybd_event`/`mouse_event` routing, or GDI `BitBlt`/`GetPixel` rendered WPF pixels.
- **(b) Lower-layer workflow / persistence (`Core.Tests` / `Persistence.Tests`):** Pure domain, view-model, or real-filesystem/SQLite behavior provable through `IApplicationWorkflow` / `WorkspaceViewModel`. Notes indicate where equivalent tests **already exist**.
- **(c) Fast headless compiled-XAML / STA WPF:** Control tree, BAML bindings, `AutomationProperties` / `UIElementAutomationPeer`, `Visibility` / `IsEnabled`, `KeyboardNavigation.TabIndex`, `Measure`/`Arrange`/`UpdateLayout` geometry, `FlowDocument` Markdown parsing, and `DispatcherSynchronizationContext` event wiring — provable without launching `OrgExplorer.Desktop.exe` or UIA (exact technique already used by `CompiledXaml.cs:148–259`).

### 3.1 Ordinary Lane — `people` Partition (`tests/DesktopPartitions.json`)

| Scenario | Primary files (lines) | Launches | Measured time (`49353325603` att. 2 / att. 1) |
|---|---|---:|---|
| `profile-journey` | `ProfileJourney.cs` (1,533), `PhotoSmoke.cs` (544), `ImportReview.cs` (584), `ApplicationIcon.cs` (92) | 2 | **172.8s** (att. 1: 291.0s) |
| `draft-navigation` | `NavigationFeedback.cs` (217) | 1 | **31.1s** (att. 1: 58.4s) |
| `person-note-rendering` | `PersonNotes.cs` (484) | 3 | **36.9s** (att. 1: 71.5s) |
| `team-context-history` | `HistoricalTeamContext.cs` (579) | 3 | **66.4s** (att. 1: 131.7s) |
| `search-favorites` | `SearchFavorites.cs` (1,187) | 2 | **130.5s** (att. 1: timed out at 900s ceiling) |

#### 1. `profile-journey` (`ProfileJourney.cs`, `PhotoSmoke.cs`, `ImportReview.cs`, `ApplicationIcon.cs`)
- **(a) Strictly native desktop / UIA:**
  - `CaptureWindowIconEvidence` (`ApplicationIcon.cs:17–86`): `WM_GETICON` small/large `HICON` pixel-exact match against embedded `OrgExplorer.ico` frames + monitor capture.
  - Native Win32 `Open Workspace` folder picker cancel & accept (`ProfileJourney.cs:76–88`, `Program.cs:717–747`) and native `Choose a local Person photo` file picker (`PhotoSmoke.cs:414–440`).
  - Real OS clipboard + mouse/keyboard copy gestures (`AssertProfileCopyGestures`, `ProfileJourney.cs:1098–1370`): `SetCursorPos`/`mouse_event` primary click & right-click context menu, `keybd_event` Apps key/Enter/Space, `GetCursorInfo` hand-cursor check, real hover `ToolTip` discovery, `ScreenContrast` on `ProfileCopyFeedback`, and genuine Win32 `OpenClipboard(IntPtr.Zero)` lock rejection + retry.
  - Rendered GDI/WPF photo & initials pixels (`PhotoSmoke.cs:36–412, 442–538`): `AssertPhotoVisible` (center magenta + circular corner clip), `ExercisePhotoPresentation` (JPEG display, 5 marked aspect-ratio PNGs `300×300`, `300×150`, `150×300`, `72×72`, `72×36` verifying centered pre-mask fill & circular clip via `ReadPhotoPixels` / `BitBlt`), and `AssertInitialsCircle` (144-DIP blue circle + white glyph ink spans).
  - Physical `keybd_event` Enter/Escape/outside-click on `PreferredNameEntry` popup (`ProfileJourney.cs:232–290`) and field-Enter non-submission (`AssertProfileFieldKeyboard`, `ProfileJourney.cs:920–944`).
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - Import preview non-mutation, missing-file inline error, locked-store Apply failure & Discard retaining independent storage fault, exact replay no-op, ordinary unchanged batch with conditional Observations, rejected Manager-archival batch (`ProfileJourney.cs:115–176, 222–231, 400–430`) → **covered in** `ReportingImportTests.cs` (24), `WorkflowTests.cs` (10), `PersistenceTests.cs` (8), `ReportingPersistenceTests.cs` (5), `SqliteWorkspaceTests.cs` (44).
  - Person category (`V-` vendor vs employee), reporting structure descendant counts (`1 vendor`, `3 total, 1 employee, 2 vendors`, `4 total, 2 employees, 2 vendors`), owned/inherited/duplicate/cleared Team name paths & non-manager edit exclusion (`ProfileJourney.cs:179–191, 616–722`) → **covered in** `ProfileSessionTests.cs` (24), `ProfileSessionPersistenceTests.cs` (20).
  - Preferred-name untouched Directory-name default, whitespace validation failure, save/clear/reopen (`ProfileJourney.cs:232–320, 445–465`) → **covered in** `PersonAttributeTests.cs` (18), `PersonAttributePersistenceTests.cs` (11).
  - Profile timeline provenance (`Imported` vs `Local edit`, photo `.jpg → (clear)`) (`ProfileJourney.cs:427–431`, `PhotoSmoke.cs:474–479`) → **covered in** `ProfileHistoryTests.cs` (5), `ProfileHistoryPersistenceTests.cs` (4), `PhotoTests.cs` (16).
  - Loopback no-fetch for LinkedIn URL (`ProfileJourney.cs:46, 467`) → **covered in** `PersonAttributeTests.cs` (`Profile_projection_never_opens_LinkedIn...`).
- **(c) Headless compiled-XAML / STA WPF:**
  - Quiet everyday chrome (`AssertEverydayChrome`: no `WorkspaceName`, `WorkspaceSaveStatus`/`WorkspaceSyncStatus` non-focusable order left of `OpenSettings`, toolbar non-shift during dirty edit, `OperationalNotice` absent during healthy edit/preview/typing) — **already duplicated** in `CompiledXaml.cs:386–510`, `QuietSaveStatusContracts.cs` (1,718L), `ContextualInfobarContracts.cs` (673L), `UnifiedInfobarNoticesContracts.cs` (556L).
  - Heading Tab order (`ProfileHeading → PersonCategoryLabel → EditPreferredName`), compact header layout, neutral-dash missing-value slots, no `More details` disclosure, read-only `Email` `TextBlock`, grouped import disclosure structure (`ImportReview.cs`).

#### 2. `draft-navigation` (`NavigationFeedback.cs`)
- **(a) Strictly native desktop / UIA:**
  - Real `CloseMainWindow` intercepted by `ExitDecision` modal dialog (`NavigationFeedback.cs:62–68`).
  - One representative live confirmation that `ProfileLeaveDecision` modal opens and returns focus cleanly.
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - Dirty profile retained across Manager/tree browsing; `StayOnProfile` / `SaveProfileBeforeLeaving` / `DiscardProfileBeforeLeaving` on Import; locked-SQLite failed leave-save retaining owner & draft; independent failed Person and Team note drafts blocking Import even after discarding dirty profile; deliberate note discard restoring exact saved note (`NavigationFeedback.cs:48–215`) → **covered in** `PersonNoteTests.cs` (14), `NoteDraftPersistenceTests.cs` (9), `IncrementalProfileStorageTests.cs` (5), `ProfileSessionPersistenceTests.cs` (20), `PersonArchivalTests.cs` (14).
- **(c) Headless compiled-XAML / STA WPF:**
  - `OperationalNotice` visibility/dismissibility, `WorkspaceSaveStatus` `Blank`/`Saved`/`Warning`, `Retry*`/`Discard*` button visibility, `Read`/`Edit` tab state after discard — **already duplicated** in `IndependentNoteLeaveContract.cs`, `HostedMutationFeedbackContracts.cs`, `QuietSaveStatusContracts.cs`, `ContextualInfobarContracts.cs`.

#### 3. `person-note-rendering` (`PersonNotes.cs`)
- **(a) Strictly native desktop / UIA:**
  - Live `FlowDocument` Markdown reading with `TextPattern` + loopback `TcpListener` proving WPF's rendered document never fetches `![Remote portrait](http://127.0.0.1:...)` or `<img src=...>` (`PersonNotes.cs:15–22, 114–124, 241`).
  - Live `ProfileScroll` vertical-stability check during typing & autosave (`PersonNotes.cs:76–104`), native folder-picker cancel/rejected Workspace replacement (`PersonNotes.cs:152–173`), and `CloseMainWindow` rejected-close modal (`PersonNotes.cs:175–183`).
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - True empty invitation vs. existing empty Read-first note vs. ambiguous two-note choice (`Choose an ongoing note`); ongoing designation & locked-preferences designation failure; locked-SQLite note save failure, retained draft across Manager/tree browsing & Retry; Person note non-inheritance on Manager navigation; search -> Person -> Other notes secondary access; exact secondary GUID reopen; archive -> unavailable ongoing status -> ShowArchived read-only; archived remembered-note startup recovery without mutating preferences or bytes (`PersonNotes.cs:54–262`) → **covered in** `PersonNoteTests.cs` (14), `PersonNotePersistenceTests.cs` (6), `NoteDraftPersistenceTests.cs` (9), `WorkspaceStartupTests.cs` (36).
- **(c) Headless compiled-XAML / STA WPF:**
  - Read-first tab selection, `OtherPersonNotes` expander collapsed by default, accessible names (`Person note title`, `Person note Markdown`), empty-document indicator, `PrivateMarkdownReading` entity decoding (`R&D © 🚀 <script>`) and `Image not loaded` text — **provable directly on `PersonNotesControl` / `PrivateMarkdownReading` in headless STA**.

#### 4. `team-context-history` (`HistoricalTeamContext.cs`)
- **(a) Strictly native desktop / UIA:**
  - Live `FlowDocument` Team/Inherited/Historical Markdown reading + loopback `TcpListener` no-fetch (`HistoricalTeamContext.cs:17–19, 86–91, 355`).
  - Keyboard Space toggle on `HistoricalCaptureDetails-*` disclosure header inside rendered `FlowDocument` (`HistoricalTeamContext.cs:478–497`).
  - Editor vertical non-shift during Team autosave (`HistoricalTeamContext.cs:58–83`).
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - Owned Team notes, private Person notes never inherited, ambiguous ongoing choice, locked-SQLite retained secondary Team draft & discard, locked-preferences designation failure, profile edit marking owned Team note `Needs review`, all-ancestor inheritance with attribution, inherited review navigation retaining independent failed Person draft, confirm/archive/restore preserving exact saved version, baseline vs. ancestor-move historical capture & honest dates, `Capture details` provenance (`Prior evidence`, batch ID, `needed review when captured`), reopening & missing remembered-GUID recovery (`HistoricalTeamContext.cs:37–385`) → **covered in** `TeamNoteTests.cs` (10), `TeamNotePersistenceTests.cs` (3), `HistoricalTeamContextTests.cs` (5), `HistoricalTeamContextPersistenceTests.cs` (4), `WorkspaceStartupTests.cs` (36).
- **(c) Headless compiled-XAML / STA WPF:**
  - Collapsed `OtherTeamNotes` / `CurrentTeamContext` / `HistoryAccess` sections exposing `OwnedTeamReviewWarnings` / `InheritedTeamReviewWarnings` / `CurrentTeamAttribution`, read-only `HistoricalCaptureEvidence-*` text, `ActualC38NoteReadinessContracts.cs` & `Current1eeeNoteContracts.cs` already test most of these states headlessly.

#### 5. `search-favorites` (`SearchFavorites.cs`)
- **(a) Strictly native desktop / UIA:**
  - Real `mouse_event` XBUTTON1/XBUTTON2 (`0x80`/`0x100`) and `keybd_event` `Alt+Left`/`Alt+Right` (with repeat) Person history navigation & modal/Settings/Import exclusion (`SearchFavorites.cs:46–215`).
  - Real `keybd_event` `Ctrl+F` / `Ctrl+K` focusing & selecting `SearchQuery` text + `Escape` clearing (`SearchFavorites.cs:103–122`) — note `KeyboardShortcutsContracts.cs` (348L) already tests the WPF command/keybinding logic headlessly!
  - Real physical `TypeSearchText` typing, Down/Up arrow highlight scrolling inside `SearchResults`, mouse click activation (`SearchFavorites.cs:840–1115`).
  - Real mouse pointer drag-and-drop on Favorites drag handle (cancel & commit reorder, `DragFavoriteHandle`, `SearchFavorites.cs:416–429`).
  - Loopback no-fetch for Markdown in search-opened current/frozen notes.
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - Automatic refresh search, grouped single-Person multi-field results, current/archived/frozen/inherited search destinations, Favorite mark/unmark/locked-save failure/retry/reorder persistence, archived-Person startup recovery & favorite reopen, Person history stack rules (`SearchFavorites.cs:238–546`) → **covered in** `SearchFavoriteTests.cs` (59), `SearchFavoritePersistenceTests.cs` (22), `ExternalRefreshTests.cs` (14), `WorkspaceStartupTests.cs` (36).
- **(c) Headless compiled-XAML / STA WPF:**
  - `PersonBack`/`PersonForward` button enablement/placement next to `SearchQuery`, `SearchCount` text, query highlight without activating selection, empty-result Enter retention, `SearchContext` absence, `KeyboardShortcutsContracts.cs`, `CurrentSearchStorage.cs`, `CompactIdentityContracts.cs`.

---

### 3.2 Ordinary Lane — `workspace` Partition (`tests/DesktopPartitions.json` + `eng/Run-CiLane.ps1`)

| Scenario / Step | Primary files (lines) | Launches | Measured time (`49353325603` / `49348880818`) |
|---|---|---:|---|
| `archival-navigation` | `PersonArchival.cs` (353) | 2 | **64.7s** / 88.5s |
| `compatibility-settings` | `WorkspaceCompatibilityFlow.cs` (491) + **11 embedded SQLite/opening/exit files (4,814)** | **27** | **297.3s** / **402.3s** |
| `update-settings` | `UpdateSettingsFlow.cs` (320) | 5 | **41.5s** / 55.7s |
| `external-refresh` | `ExternalRefresh.cs` (365) | 1 | **24.4s** / 32.9s |
| `profile-note-refresh` (`--verify-profile-refresh`) | `CompiledXaml.cs` + 37 headless contract files + `WorkspaceExit.Process.cs` | 8 shards + 8 exit procs | **76.4s** / 84.1s |
| `update-yield` (`--verify-update-yield`) | `UpdateYieldReproduction.cs` (504) + `WorkspaceExit.Process.cs` | 1 headless + 1 exit proc | **9.4s** / 10.4s |
| `release-isolation` + companions | `Update.Trust.Tests.ps1`, `ApplicationIcon.Tests.ps1` | 0 UIA | **3.2s** / 8.0s |

#### 6. `archival-navigation` (`PersonArchival.cs`)
- **(a) Strictly native desktop / UIA:**
  - `PersonMore` menu expand -> `ArchivePerson`/`ReactivatePerson` -> `PersonArchivalConfirmation` modal window (`PersonArchival.cs:256–284`), `ManagerChoice` `ComboBox` expand & item selection (`PersonArchival.cs:310–353`), `CloseMainWindow` rejected-close during failed archival (`PersonArchival.cs:127–131`), and `AssertPhotoVisible` on archived/reactivated profile.
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - Confirmation cancel, dirty-profile Stay/Save/Discard decisions, Manager archival rejection (`No cascade`), independent failed Person note blocking archival, locked-SQLite archival failure + browsing + Retry, archived profile/notes/frozen history retention & reopen, dormant Manager Team name hidden until reactivation, later Manager edits not rewriting frozen history, reactivation + explicit no-Manager clear (`PersonArchival.cs:54–253`) → **100% covered in** `PersonArchivalTests.cs` (14), `PersonArchivalPersistenceTests.cs` (6), `ProfileSessionPersistenceTests.cs` (20).
- **(c) Headless compiled-XAML / STA WPF:**
  - `PersonMore` showing only the applicable action (never both Archive and Reactivate), `TeamNameEditor` hidden for archived/dormant managers, `NavigateManager` disabled with `—` after Manager clear.

#### 7. `compatibility-settings` (`WorkspaceCompatibilityFlow.cs` + 11 Embedded SQLite/Opening/Exit Files)
This single manifest entry actually runs **three distinct native suites back-to-back**, launching **27 live WPF processes**:
1. **`native-workspace-opening` (`WorkspaceOpening.Native.cs`, 16.4s, 2 custom-host launches):**
   - **(a) Native:** First-frame `ContentRendered` check (`OpeningPanel` visible, `ExplorerChrome` excluded), real clipboard copy of `CopyOpeningDiagnostics`, physical click/Space on `CancelWorkspaceOpening` & focus transfer to `CopyOpeningDiagnostics` / `RetryStartupWorkspace` / `SearchQuery`.
   - **(b) Lower-layer — ALREADY COVERED:** `WorkspaceOpeningTests.cs` (14 tests) covers read/create cancellation, safe-stop cleanup, preference preservation, retained creation.
   - **(c) Headless compiled-XAML — ALREADY DUPLICATED:** `CompiledWorkspaceOpening.cs` (687L) runs the same open/create/cancel/focus/gate assertions headlessly in **6.4s** inside `--verify-profile-refresh`!
2. **Compatibility & startup recovery (`WorkspaceCompatibilityFlow.cs`, ~45s, 6 `OrgExplorer.Desktop.exe` launches):**
   - **(a) Native:** Native folder picker on v99/v1/invalid/alternate folders + `RetryStartupWorkspace` Space activation + `AssertPhotoVisible`.
   - **(b) Lower-layer — ALREADY COVERED:** First-run Settings, v99/v1 nonmutation & retry, missing-folder startup recovery (no recreation), failed manual open preserving old preference, alternate-folder reopen → **covered in** `WorkspaceCompatibilityTests.cs` (3), `WorkspaceVersionTests.cs` (4), `WorkspaceStartupTests.cs` (36), `SqliteWorkspaceTests.cs` (44).
   - **(c) Headless compiled-XAML:** Disabled mutation controls when incompatible, `SettingsGuidance` text, `AssertNoFakeUpdater`.
3. **`native-sqlite` (`LocalSqliteWorkspace.cs` + 7 sub-phases = **235.6s** in `49353325603`, **19 WPF process launches**):**
   - `native-sqlite-notes` (**51.8s**, in-process) & `native-sqlite-profile` (**42.4s**, 2 launches): Held SQLite transaction non-blocking note/profile editing + reopen. **(b)** Already covered by `SqliteWorkspaceTests.cs` (44), `NoteDraftPersistenceTests.cs` (9), `SqliteRecoveryTests.cs` (16), `IncrementalProfileStorageTests.cs` (5); **(c)** already duplicated in `LocalSqliteWorkspace.cs:71–406` (`compiled-sqlite`, 11.8s) + `compiled-sqlite-profile` (2.0s)!
   - `native-sqlite-snapshots` (**28.8s**, 2 launches: normal EXE + `HeldSnapshotHost.cs` + `WorkspaceVersions.cs` divergence): Snapshot publish/join/incoming adoption/held-adoption draft/conflict resolution. **(b)** Already covered by `WorkspaceSnapshotTests.cs` (**71 tests, 4,410 lines!**); **(c)** already duplicated in `SnapshotSynchronization.cs:1–250` (`compiled-snapshots`, 3.2s) & `WorkspaceVersions.cs:1–95`!
   - `native-sqlite-reviewed-import` (**16.9s**, 2 launches, `LocalSqliteImports.cs`): Held SQLite Apply while browsing/writing + replay + reopen. **(b)** Already covered by `SqliteWorkspaceTests.cs` (44), `ReportingPersistenceTests.cs` (5); **(c)** already duplicated in `LocalSqliteImports.cs:1–180` (`compiled-sqlite-reviewed-import`, 0.6s)!
   - `native-sqlite-local-recovery` (**17.7s**, 1 custom-host launch, `LocalSaveRecovery.cs`): Locked SQLite `Failed` + 3s held commit `Stalled` + browsing + late commit. **(b)** Already covered by `SqliteRecoveryTests.cs` (16), `NoteDraftPersistenceTests.cs` (9); **(c)** already duplicated in `LocalSaveRecovery.cs:1–210` (`VerifyCompiledLocalSaveRecovery`) & `ContextualInfobarContracts.cs`!
   - `native-sqlite-automatic-snapshots` (**8.6s**, 1 custom-host launch, `AutomaticSnapshotSynchronization.cs`): Held periodic `TimeProvider` export while writing/browsing + incoming refresh + unavailable folder. **(b)** Already covered by `WorkspaceSnapshotTests.cs` (71); **(c)** already duplicated in `HostedClosePublicationContracts.cs` & `AutomaticInputScrollReplay.cs`!
   - `native-sqlite-exit` (**58.8s**, **11 separate custom-host launches** in `WorkspaceExit.Native.cs`: `unconfigured`, `normal-latest`, `update-handoff`, + all 8 `ExitProcessCases`: `failed-export`, `active-export`, `pending-save`, `stalled-save`, `committed-unknown`, `failed-save`, `profile-saving`, `divergence`):
     - **(a) Strictly native:** 1 representative `CloseMainWindow` -> `ExitDecision` Cancel -> browsing -> `ExitAnyway` actual Win32 process termination + SQLite reopen integrity.
     - **(b)/(c) Massive triple duplication:** The exact same 8 `ExitProcessCases` are **also** launched as 8 invisible processes in `VerifyOwnedExitProcesses` (`owned-workspace-exit`, 6.6s inside `--verify-profile-refresh`) **and** verified in `VerifyCompiledWorkspaceExit` (`WorkspaceExit.cs`, 1.8s) **and** `SqliteRecoveryTests.cs` (16 tests, including `OrgExplorer.Storage.ProcessFixture` abrupt-death tests)!

#### 8. `update-settings` (`UpdateSettingsFlow.cs`)
- **(a) Strictly native desktop / UIA:**
  - Live WPF startup/manual check against loopback `LocalReleaseServer` using the ephemeral embedded public-key build (`UpdateTrustFile`/`UpdateEffectsFile`) proving the shipped WPF Settings UI remains responsive during a pending HTTP check, persists `StartupUpdateChecks` toggle across restart, displays signature failure `OperationalNotice`, and reaches the controlled installer handoff boundary after flushing a WPF note draft.
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - Every rejection permutation (unknown key, tampered signature, `beta` channel, HTTP 429 rate-limit, offline, Velopack bad-package bytes, locked-note pause & retry handoff, startup 429/offline/bad-sig) → **already exhaustively covered in** `ReleaseUpdateTests.cs` (16), `UpdateSettingsTests.cs` (8), `AutomaticUpdateTests.cs` (10), `VelopackRestartTests.cs` (1).
  - Running **5 separate `OrgExplorer.Desktop.exe` launches** (`UpdateSettingsFlow.cs:31, 71, 134, 151, 165`) just to test startup 429, startup offline, and startup bad-sig is redundant with `UpdateSettingsTests.cs` + `UpdateYieldReproduction.cs`.
- **(c) Headless compiled-XAML / STA WPF:**
  - `OperationalNotice` shown for signature/verification failures vs. suppressed for 429/offline — **already covered** in `UpdateYieldReproduction.cs` (`VerifyCompiledUpdateNotices`, `compiled-update-yield`, 8.2s) & `UnifiedInfobarNoticesContracts.cs`.

#### 9. `external-refresh` (`ExternalRefresh.cs`)
- **(a) Strictly native desktop / UIA:**
  - Same-path photo replacement pixel check (`GetPixel` confirming green pixels replace magenta when timestamp is unchanged — `ExternalRefresh.cs:226–246`: proves WPF `BitmapImage` `BitmapCacheOption.OnLoad` / cache busting!).
  - Live `SyncNow` updating open profile, notes, and inherited review warning.
- **(b) Lower-layer (`Core.Tests` / `Persistence.Tests`) — ALREADY COVERED:**
  - Peer snapshot publish/adopt, invalid `.oesnapshot` preserving last valid data & recovering, retained failed Person & Team drafts resisting incoming refresh until deliberate discard, stable note IDs → **covered in** `ExternalRefreshTests.cs` (14), `ExternalRefreshWorkflowTests.cs` (7), `TeamNoteExternalRefreshTests.cs` (2), `WorkspaceSnapshotTests.cs` (71).
- **(c) Headless compiled-XAML / STA WPF:**
  - `WorkspaceSaveStatus = Saved` while `WorkspaceSyncStatus = Warning` with exact `HelpText`, `DismissNotice` present without `NoticeRetry`/`NoticeReviewVersions` — **already duplicated** in `QuietSaveStatusContracts.cs` & `ContextualInfobarContracts.cs`.

#### 10. Compiled-XAML & Contract Steps in `desktop (workspace)` (`--verify-profile-refresh`, `--verify-update-yield`)
- **0% requires live UIA or an interactive desktop!** `CompiledXaml.cs:248–254` explicitly asserts every `Window` has `IsVisible == false` and `HWND == 0`!
- **`--verify-profile-refresh` (76.4–84.1s)** spawns 8 child `dotnet` processes (`BoundedProcessRunner.ProfileRefreshShards`: `profile-core`, `sqlite-core`, `layout-tree`, `cutover-c38-search`, `cutover-reading-ack`, `cutover-state`, `cutover-retention`, `opening-imports`) + `owned-workspace-exit` (8 invisible processes, 6.6s) + **`VerifyProfileSubmissionDeadline` (`CompiledXaml.cs:54–78`) which deliberately runs `Program.Await` for 20.1 seconds against a mock delegate that returns `null` forever**!
- Many of the 39 compiled-XAML contract files (e.g., `Actual39FunctionalContracts.cs`, `ActualC38NoteReadinessContracts.cs`, `Current1eeeNoteContracts.cs`, `HostedCutoverContracts.cs`, `HostedOrdinaryFixtureStateContracts.cs`, `IncomingSmokePublicationContracts.cs`) were point-in-time regression harnesses added during the SQLite cutover and overlap heavily with `Persistence.Tests` and with each other.
- **Note:** `release-isolation` (`dotnet publish`, `Update.Trust.Tests.ps1`, `ApplicationIcon.Tests.ps1`, fixture-leak check = **3.2–8.0s**) is fast, non-UIA, and high-value — it does not need a desktop VM either.

---

### 3.3 High-Resolution Lane (`tests/HighResolutionPartitions.json`, 1920×1080)

| Partition & Scenario | Entry point | Measured time (`49353325603` / `49348880818`) |
|---|---|---|
| `reading`: `responsive-workspace` | `RunSearchFavoriteFlow(..., responsive: true)` + `AdaptiveWorkspace.cs` | **678.5s** (att. 1 failed at 91.9s) / **1,140.1s (19.0 min!)** |
| `context`: `responsive-draft-navigation` | `RunNavigationFeedbackFlow(..., responsive: true)` + `AdaptiveWorkspace.cs` | **605.5s** / **662.5s (11.0 min!)** |
| `context`: `responsive-team-history` | `RunTeamContextFlow(..., responsive: true)` | **148.2s** / **157.4s** |

**Critical structural finding:** Every high-resolution scenario is implemented by passing `responsive: true` to an ordinary scenario (`Program.cs:157–159`). That means **all three high-resolution scenarios completely re-execute their entire ordinary counterparts (`search-favorites` ~130s, `draft-navigation` ~31s, `team-context-history` ~66s = ~227s of pure duplicated execution)** and then multiply UIA calls across huge size/state matrices:

1. **`responsive-workspace` (678.5–1,140.1s):**
   - **(a) Strictly native 1920×1080 / DPI / pixel / physical input:**
     - Real `TransformPattern.Resize` & `WindowVisualState.Maximized` across compact (`700×500`), threshold (`959` vs `960`), and wide (`1920×1080` maximized) breakpoints.
     - `ScreenContrast` verifying compact overlay backdrop dims uncovered Person content (`AdaptiveWorkspace.cs:376–388, 535–570`) and real hover/outside-click dismissal.
     - Real `TextPattern` font check (`Segoe UI`, >= 10.5pt) and `600 DIP` prose width cap at maximized 1920×1080 (`AdaptiveWorkspace.cs:409–431`).
     - Real `ScrollPattern` anchored identity/photo during long-note scroll (`AdaptiveWorkspace.cs:433–452`).
     - Real physical `DragDivider` (`SetCursorPos`/`mouse_event` on `PeopleDivider`) + Left/Right keyboard `GridSplitter` nudge + percentage retention across resize & reopen (`AdaptiveWorkspace.cs:454–509`, `SearchFavorites.cs:486–515`).
     - Real `AssertPhotoVisible` / `AssertInitialsCircle` at compact + minimum Person allocation (`408 DIP`).
     - 1 compact + 1 wide `AssertReportingTreeMenu` right-click/Shift+F10/Apps-key test (**NOT 9 identical repetitions totaling 194s!**).
   - **(b) Lower-layer — ALREADY COVERED:** The entire base `search-favorites` journey (search ranking, favorites failed-save, archived/frozen history, Person history arrows).
   - **(c) Headless compiled-XAML / STA WPF:**
     - `AssertLongAndMissingFacts` slot-left alignment & neutral dashes (already testable via `Measure`/`Arrange` at 700/959/960/1100/1920 DIP).
     - `AssertResponsiveOwnedTeamName` 7-size editor clip matrix (only 1 native copy check needed; clipping/layout at 7 sizes is pure `Measure`/`Arrange`).
     - `AssertPeoplePaneHeaderless`, `AssertConstrainedReportingNames`, and `ReopenedPeopleAllocationFits` — **already partially duplicated** in `CompiledTreeGrowth.cs` (1,427L) & `IncomingSmokePublicationContracts.cs` (`VerifyReopenedPeoplePreference`)!
     - `AssertQueryKeyboardNavigation` 40-step Down-Arrow loop at both wide & compact sizes (80+ UIA polls; 3–4 steps natively + full 40-item boundary test headlessly/in `Core.Tests` is identical coverage).

2. **`responsive-draft-navigation` (605.5–662.5s):**
   - **(a) Strictly native 1920×1080:**
     - Compact (`700×500`) overlay rejection keeping owner/editor (`AssertProtectedPeopleOverlay`), plus 1 compact + 1 wide inline form Tab-through verifying `BringIntoView` keeps focused editor inside `ProfileScroll` without shifting anchored identity/Save/Cancel.
   - **(b) Lower-layer — ALREADY COVERED:** The entire base `draft-navigation` journey.
   - **(c) Headless compiled-XAML / STA WPF — MASSIVE OVER-TESTING:**
     - **`AssertResponsiveProfileForm` runs `AtSize` + `AssertReportingTreeMenu` 14 times** (`700×500`, `700×500-dirty`, all 6 `CompactIdentityStateCases` at `700×500`, `1100×900`, `959`, `960`, `961`, `maximized`, `narrow-person`) **plus 2 more `AssertReportingTreeMenu` runs** (`retained-person-and-profile`, `retained-team-and-profile`) = **16 full reporting-tree context-menu journeys consuming ~332 seconds (55% of the scenario!)**.
     - All 6 `CompactIdentityStateCases` heading-height (`<= 33 DIP`), badge placement, and archived-marker narrow-pane geometry are **pure WPF layout checks** provable in `<1s` via headless `Measure`/`Arrange` (and `CompactIdentityContracts.cs` already exists!).

3. **`responsive-team-history` (148.2–157.4s):**
   - **(a) Strictly native 1920×1080:** Only ~15–20s of genuinely visual/scrolling layout checks (collapsed inherited warning & `Capture details` expand/collapse at `700×500` and `1100×900` with long 32-paragraph notes).
   - **(b) Lower-layer — ALREADY COVERED:** 100% of the base `team-context-history` journey is already executed in `desktop (people)` AND in `TeamNoteTests`/`HistoricalTeamContextTests`/`WorkspaceStartupTests`.
   - **(c) Headless compiled-XAML / STA WPF:** Collapsed-section visibility & `Missing-exact-recovery` notice layout at 700/1100 (`HistoricalTeamContext.cs:370–376`).

### 3.4 Non-PR Explicit Scale & Installer Scenarios (`UiScaleScenarios.json`, `InstallerLifecycle.cs`)
- `scale-navigation-rendering`, `scale-mutation-save-prefix`, `scale-mutation-delivery-tail` (`ScaleFlow.cs`, `RichScaleSynchronization.cs`, 1,067 lines): **Not run on PRs** (only in `main-validation.yml` / manual `scale-verification.yml`). Genuinely requires live WPF virtualization (`ItemContainerPattern`/`VirtualizedItemPattern`), real 10,000-Person tree realization, and native latency sampling — keep in separate scale validation, out of PRs.
- `InstallerLifecycle.cs` + `InstalledAutomaticUpdate.cs` (238 lines): **Not run on PRs** (only in `installer-verification.yml` / release workflows). Genuinely requires packaged Velopack install + real process restart — keep out of PRs.

---

## 4. Empirical Runtime Breakdown: Where the 15–35 Minutes Actually Go

### 4.1 Recent GitHub Actions `ci.yml` Wall-Clock Durations (5 Consecutive Passing Runs)

| Run ID | `core` | `filesystem` | `desktop (people)` | `desktop (workspace)` | `high-res (reading)` | `high-res (context)` | **4 Native Runner-Min** | **Critical-Path Wall Clock** |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `49353325603` (main) | 5.9m | 4.0m | 8.5m *(att. 2; att. 1 timed out at 15.0m)* | 10.1m | 12.7m *(att. 2; att. 1 failed at 2.9m)* | 14.3m | **45.6m** *(+17.9m retries)* | **14.3m** *(29.8m w/ retries)* |
| `49348880818` (PR) | 7.0m | 3.0m | 8.4m | 13.2m | **20.6m** | 15.2m | **57.4m** | **20.6m** |
| `49348833885` (main) | 7.1m | 3.2m | **14.8m** | 10.3m | 17.7m | 15.4m | **58.2m** | **17.7m** |
| `49243911530` (PR) | 6.3m | 2.4m | 8.4m | **14.4m** | 15.6m | 13.8m | **52.2m** | **15.6m** |
| `49241967536` (PR) | 6.0m | 2.6m | 13.8m | 14.2m | **20.1m** | 15.7m | **63.8m** | **20.1m** |

### 4.2 Inside the 4 Native Jobs (`timing.json` + `HarnessRuntime` Logs, Run `49353325603`)

| Job & Step / Scenario | Elapsed | `UiaDiscovery` calls / time | `NativeWait` calls / time | `Capture` (PNGs) | `Pixels` | Primary bottleneck |
|---|---:|---:|---:|---:|---:|---|
| **Setup + Build + Display Prep (×4 VMs)** | **~60–88s each (~280s sum)** | — | — | — | — | `checkout` 6s + `setup-dotnet` 25–47s + `restore` 10–18s + `build-app` 6–13s + `display-prerequisite` 8–20s repeated on 4 VMs |
| **`desktop (people)` `desktop-flows`** | **439.0s** *(att. 1: 820.8s timeout)* | **2,866× / 174.1s** | **2,319× / 264.0s** | 92 PNGs / 3.4s | 13× / 0.3s | `profile-journey` (172.8s; `native-copy` alone 39.8s w/ 8× `FeedbackExpiry` 12.9s), `search-favorites` (130.5s; 1,049 `UiaDiscovery` calls + 40-step arrow loop), `team-context-history` (66.4s) |
| **`desktop (workspace)` `desktop-flows`** | **428.9s** *(49348880818: 581.0s)* | **2,891× / 160.5s** | **2,407× / 302.1s** | 53 PNGs / 2.2s | — | `compatibility-settings` (**297.3s** / 402.3s): embeds **`native-sqlite` (235.6s)** w/ 11 `WorkspaceExit` launches (58.8s) + `sqlite-notes` (51.8s) + `sqlite-profile` (42.4s) + `sqlite-snapshots` (28.8s) + `local-recovery` (17.7s) + `reviewed-import` (16.9s) + `workspace-opening` (16.4s) + 6 compat launches (~45s) |
| **`desktop (workspace)` `profile-note-refresh` + `update-yield` + `release-isolation`** | **89.0s** *(49348880818: 102.5s)* | 0 (headless!) | 1× / **20.1s** (`VerifyProfileSubmissionDeadline`) | 0 | 0 | 8 parallel headless compiled-XAML shards (longest: `cutover-reading-ack` 49.0s, `layout-tree` 45.5s) + 8 invisible exit procs (6.6s) + `compiled-update-yield` (8.2s) |
| **`high-res (reading)` `responsive-workspace`** | **678.5s** *(49348880818: **1,140.1s**)* | **2,371× / 190.3s** | **1,971× / 340.5s** | 66 PNGs / 2.9s | 39× / 0.8s | Re-runs full `search-favorites` (~130s) + **9× `AssertReportingTreeMenu` (~194s)** + 9-size `AtSize` w/ `PhotoAndInitials` at every size + 7-size `AssertResponsiveOwnedTeamName` (`FeedbackExpiry` 18× / 26.3s) + 80× search arrow-key UIA polls |
| **`high-res (context)` `desktop-flows`** | **755.0s** *(49348880818: **821.4s**)* | **2,440× / 434.4s** | **2,664× / 521.4s** | 84 PNGs / 4.8s | — | `responsive-draft-navigation` (**605.5s**): **16× `AssertReportingTreeMenu` (~332s, 55% of scenario!)** + 14-state `AssertResponsiveProfileForm` 10-field Tab traversal; `responsive-team-history` (148.2s): re-runs full `team-context-history` |

### 4.3 Ranked Root Causes of the 15–35 Minute Wall-Clock Time

1. **Combinatorial UIA matrices & duplicated journeys (~1,000+ runner-seconds):**
   - `AssertReportingTreeMenu` runs **25 times per PR** (9× in `responsive-workspace` = ~194s; 16× in `responsive-draft-navigation` = ~332s = **~526s / 8.8 runner-minutes** testing the exact same context menu!).
   - All 3 high-resolution scenarios re-run their entire ordinary counterparts (~227s duplicated).
   - `AssertResponsiveProfileForm` tabs through 10 fields × 14 states; `AtSize` runs `PhotoAndInitials` × 9 sizes; `AssertResponsiveOwnedTeamName` runs copy gestures × 7 sizes.
2. **Expensive UIA descendant scans + `Thread.Sleep(100)` polling (`Program.cs:669, 837–851`):**
   - Every `Program.Find(window, id)` performs an uncached `window.FindFirst(TreeScope.Descendants, ...)` across the full WPF automation tree (**50–500ms, up to 745ms per call** on hosted `windows-latest` VMs), wrapped inside `Program.Await` (`Thread.Sleep(100)` per miss).
   - Across a clean run, the 4 jobs execute **>10,500 `UiaDiscovery` calls** and **>9,300 `NativeWait` loops**, explaining **~70–85%** of active test time — AND explaining why VM CPU jitter doubles runtime (`profile-journey` 173s vs 291s; `responsive-workspace` 678s vs 1,140s) and triggers 15-minute timeouts!
3. **27 process launches hidden inside `compatibility-settings` (~297–402s):**
   - Each `Launch()` + `FindWindow()` + `MaximizeWindow()` + `ClosePublishedWorkspace()` cycle costs ~4–8s of process/UIA overhead; `native-sqlite-exit` alone launches **11 separate WPF processes** (58.8s) duplicating 8 modes already run in `owned-workspace-exit` (6.6s) and `WorkspaceExit.cs` (1.8s).
4. **Headless compiled-XAML running inside a native desktop VM (~89–103s):**
   - `--verify-profile-refresh` (76–84s) and `--verify-update-yield` (9–10s) never show a window, yet run sequentially after `desktop-flows` in `desktop (workspace)`.
   - `VerifyProfileSubmissionDeadline` (`CompiledXaml.cs:54–78`) deliberately sleeps **20.1s** testing `Program.Await`'s 20s timeout against an in-memory mock delegate.
5. **Per-VM setup/restore/build/display duplication (~280s across 4 VMs):**
   - Splitting into 4 native VMs pays `checkout` + `setup-dotnet` + `restore-app` + `restore-tests` + `build-app` + `display-prerequisite` four separate times (~60–88s each).
6. **Built-in timer & sleep waits (~50–65s):**
   - `AwaitCopyFeedbackGone` waits for the real UI timer to expire (~1.5–2.0s each) **30+ times** (`12× / 17.4s` in `profile-journey` + `18× / 26.3s` in `responsive-workspace` = **~43.7s**).
   - Explicit `Thread.Sleep`: `650ms` (preferred name blur, `ProfileJourney.cs:264`), `700ms` × 5 (`AssertMissingCopy`, `ProfileJourney.cs:1194`), `200ms` × 25 (`AssertNoMenu`, `AdaptiveWorkspace.cs:1098`), `200ms` per `DragDivider` (`AdaptiveWorkspace.cs:156–158`), `1200ms` (`SnapshotSynchronization.cs`).
7. **What is *NOT* a bottleneck:**
   - **Visual evidence PNG captures (`CaptureVisualEvidence`)** — 295 PNGs across all 4 jobs took only **~13.3s total** (~45ms/capture).
   - **GDI pixel reads (`ReadPhotoPixels` / `ScreenContrast`)** — 52 calls took only **~1.1s total** (~21ms/call).

---

## 5. Duplication Matrix: `Desktop.Smoke` vs. Existing Lower-Layer Suites

| Domain / Risk | Currently asserted in `Desktop.Smoke` | Already covered in `Core.Tests` / `Persistence.Tests`? | Genuine gap if trimmed from UIA? |
|---|---|---|---|
| Import preview / apply / replay / unchanged / invalid / locked-store rollback | `ProfileJourney.cs`, `LocalSqliteImports.cs`, `ImportReview.cs` | **Yes:** `ReportingImportTests.cs` (24), `WorkflowTests.cs` (10), `PersistenceTests.cs` (8), `ReportingPersistenceTests.cs` (5), `SqliteWorkspaceTests.cs` (44) | None — keep 1 happy-path UI import in thin smoke; keep `ImportPreviewSynchronization.cs` headless. |
| Profile fields, Preferred name defaults/clear/validation, Profile timeline | `ProfileJourney.cs` | **Yes:** `PersonAttributeTests.cs` (18), `PersonAttributePersistenceTests.cs` (11), `ProfileHistoryTests.cs` (5), `ProfileHistoryPersistenceTests.cs` (4) | Only popup Esc/Save keyboard focus (1 thin native check) + compiled-XAML `PreferredNameRetention.cs`. |
| Person category (`V-`), reporting counts, owned/inherited/duplicate/dormant Team names | `ProfileJourney.cs`, `AdaptiveWorkspace.cs` | **Yes:** `ProfileSessionTests.cs` (24), `ProfileSessionPersistenceTests.cs` (20) | None for domain math; 1 thin native check for heading Tab order & segment copy; layout checks move headless. |
| Dirty-profile Save/Discard/Stay, failed leave-save, independent failed Person/Team notes | `NavigationFeedback.cs`, `PersonArchival.cs` | **Yes:** `PersonNoteTests.cs` (14), `NoteDraftPersistenceTests.cs` (9), `IncrementalProfileStorageTests.cs` (5), `PersonArchivalTests.cs` (14) | 1 thin native `ProfileLeaveDecision` + 1 locked-store autosave/retry/discard check. |
| Person & Team notes Read/Edit, ongoing vs. Other, designation failure, archive/restore, ancestor inheritance, frozen captures & provenance | `PersonNotes.cs`, `HistoricalTeamContext.cs`, `responsive-team-history` | **Yes:** `PersonNotePersistenceTests.cs` (6), `TeamNoteTests.cs` (10), `TeamNotePersistenceTests.cs` (3), `HistoricalTeamContextTests.cs` (5), `HistoricalTeamContextPersistenceTests.cs` (4), `WorkspaceStartupTests.cs` (36) | Keep 1 native `FlowDocument` Markdown + loopback no-fetch check; move entity-decoding & collapsed-warning checks to headless compiled-XAML. |
| Grouped search, Favorites ordering/persistence/failed-save, Person history stack | `SearchFavorites.cs`, `responsive-workspace` | **Yes:** `SearchFavoriteTests.cs` (59), `SearchFavoritePersistenceTests.cs` (22), `ExternalRefreshTests.cs` (14) | Keep physical Ctrl+F/K, XBUTTON/Alt+Arrow, Favorites handle drag-and-drop, and 1 keyboard+mouse search activation in thin smoke. |
| Archival confirmation, Manager no-cascade rejection, filtering, reactivation, Manager clear | `PersonArchival.cs` | **Yes:** `PersonArchivalTests.cs` (14), `PersonArchivalPersistenceTests.cs` (6) | Keep 1 `PersonMore` -> confirm -> filter -> reopen check in thin smoke; drop duplicate dirty-draft matrix. |
| Compatibility v1/v99 nonmutation, startup recovery, Opening cancel/safe-stop | `WorkspaceCompatibilityFlow.cs`, `WorkspaceOpening.Native.cs` | **Yes:** `WorkspaceCompatibilityTests.cs` (3), `WorkspaceVersionTests.cs` (4), `WorkspaceStartupTests.cs` (36), `WorkspaceOpeningTests.cs` (14) + `CompiledWorkspaceOpening.cs` (headless) | Keep 1 unsupported refusal + 1 missing-folder Retry + 1 native `OpeningPanel` cancel in thin smoke. |
| SQLite held-commit non-blocking notes/profile/import/snapshots/automatic-sync/divergence/recovery | `LocalSqliteWorkspace.cs` + 6 files (**235.6s**) | **Yes:** `SqliteWorkspaceTests.cs` (44), `WorkspaceSnapshotTests.cs` (**71**), `SqliteRecoveryTests.cs` (16), `SqliteShmRecoveryTests.cs` (4), `WalWorkspaceTests.cs` (5) + `compiled-sqlite*` (headless) | **100% redundant at live UIA layer** once 1 live peer refresh + 1 locked-SQLite autosave retry + 1 native `ExitDecision` are in thin smoke. |
| Native `ExitDecision` across 11 modes (`ExitProcessCases` + 3) | `WorkspaceExit.Native.cs` (**58.8s**, 11 launches) | **Yes:** `SqliteRecoveryTests.cs` (16, with `Storage.ProcessFixture`) + `WorkspaceExit.cs` (headless) + `owned-workspace-exit` (8 procs) | Keep **1** native `CloseMainWindow` -> Cancel -> `ExitAnyway` termination check; keep 8-mode risk copy in headless `WorkspaceExit.cs` (remove duplicate 8-process `owned-workspace-exit` or limit to 1–2 crash boundaries). |
| Update trust, 429/offline/bad-sig/beta/Velopack-bad-bytes, locked-draft safe point | `UpdateSettingsFlow.cs` (5 launches) | **Yes:** `ReleaseUpdateTests.cs` (16), `UpdateSettingsTests.cs` (8), `AutomaticUpdateTests.cs` (10), `VelopackRestartTests.cs` (1) + `UpdateYieldReproduction.cs` (headless) | Reduce from 5 launches to **2 launches** (1: held startup check + local edit + bad-sig notice + opt-out toggle; 2: opt-out verified + manual valid signed controlled handoff). |
| Responsive layout, 6 compact identity states, 10-field Tab form, 25× reporting-tree context menu | `AdaptiveWorkspace.cs` (2 jobs, **25–35m runner-time**) | Partially in `CompiledTreeGrowth.cs` (1,427L), `CompactIdentityContracts.cs` (352L) | **Add a small headless compiled-XAML layout test** for the 6 `CompactIdentityStateCases` & 7-size `TeamNameEditor` bounds before collapsing native responsive checks to 3 breakpoints + 2 tree-menu runs. |

---

## 6. Candidate Thin PR Desktop Smoke Set (<5 Minutes Total)

### 6.1 Architectural Split (3 Clean Layers Instead of 1 Monolithic `Desktop.Smoke`)

1. **Lower-layer tests (`OrgExplorer.Core.Tests` + `OrgExplorer.Persistence.Tests`):** Own all domain, view-model, import, draft-retention, inheritance, history, archival, compatibility, snapshot, SQLite recovery, and update-protocol permutations.
   - **Follow-on win for #262:** Once `Desktop.Smoke` drops its complex multi-phase polling/readiness machinery (`ControlReadiness.cs`, `TreeItemRealization.cs`, `LocalWorkObservation.cs`, `InitialsRejectionEvidence.cs`, `HeldSnapshotAdoption.cs`, `AutomaticHostLifecycle.cs`, etc.), **most of the 19 harness-self-test files (5,051 lines, 220 tests) in `OrgExplorer.Core.Tests` can be retired alongside them**, further speeding up the `core` lane (currently 5.9–7.1m).
2. **Fast headless compiled-XAML tests (non-UIA STA xUnit project or single headless runner, ~25–40s total, no display prep):**
   - Extract the genuinely WPF-binding/layout-specific subset of the 39 compiled-XAML files (BAML load, `MainWindow` structure, icon frames, `QuietSaveStatus`, `ContextualInfobar`, `KeyboardShortcuts`, `WorkspaceOpening`, `WorkspaceExit` risk strings, `CompiledTreeGrowth`, `CompactIdentity` 6-state geometry, `TeamNameEditor` bounds, `Markdown` entity/no-image rendering, `UpdateYield` notices).
   - **Delete `VerifyProfileSubmissionDeadline`'s 20-second real sleep** (`CompiledXaml.cs:54–78` — replace with a 10ms synthetic clock unit test if still needed) and prune point-in-time cutover duplicates (`Actual39*`, `ActualC38*`, `Current1eee*`, `HostedOrdinaryFixtureState*`) whose semantics are already covered by `Persistence.Tests` + core compiled contracts.
   - Run `release-isolation` (`dotnet publish` + `Update.Trust.Tests.ps1` + `ApplicationIcon.Tests.ps1` + leak check, ~5s) here — zero desktop VM needed.
3. **Thin Native PR Desktop Smoke (4 focused journeys covering 100% of truly-native WPF risks):**

| Thin Journey | Launches | Est. time | Truly-native WPF risks retained | Assertions migrated / retired |
|---|---:|---:|---|---|
| **1. `smoke-profile-and-pixels`** | 2 | **~55–65s** | Real EXE launch; `WM_GETICON` HICON pixel match; Settings keyboard focus; Win32 `Open Workspace` picker (cancel + accept); Import preview & apply; tree expand + Manager nav; Win32 `Choose photo` file picker; **3 marked photo pixel checks** (landscape `300×150`, portrait `150×300`, upscale `72×36`) + JPEG + clear → **144-DIP initials circle pixels**; OS clipboard primary/keyboard/menu copy + `GetCursorInfo` hand cursor + hover `ToolTip` + **`OpenClipboard` lock failure & retry** (2 `FeedbackExpiry` waits instead of 30+); Preferred-name popup Esc/Save; inline edit Save + close + reopen. | All import error/replay permutations (`ReportingImportTests`); all Team-name/category/reporting math (`ProfileSessionTests`); redundant 2nd/5th photo fixtures; repetitive copy loops across 10 fields × 3 gestures. |
| **2. `smoke-notes-search-and-refresh`** | 2 | **~50–60s** | Person note & owned/inherited Team note Read/Edit; live `FlowDocument` Markdown rendering + **loopback `TcpListener` no-fetch**; 1 locked-SQLite autosave rejection + retained writing across tree browse + Retry/Discard; grouped Search keyboard+mouse activation (4-step arrow check instead of 40-step loop); **`Ctrl+F`/`Ctrl+K` + `XBUTTON1/2` + `Alt+Left/Right` history arrows**; **Favorites mouse handle drag-and-drop** (cancel + reorder) + reopen; **`PersonMore` archival confirmation** + filter + reopen; **1 live peer snapshot refresh** updating open profile + **same-path green photo pixel cache-busting** + invalid snapshot warning/recovery. | Ambiguous-note / archived-remembered-note / frozen-provenance / Manager-no-cascade matrices (`PersonNote*`, `TeamNote*`, `HistoricalTeamContext*`, `PersonArchival*`, `WorkspaceStartupTests`); 40-row search arrow loop. |
| **3. `smoke-lifecycle-and-updates`** | 3 | **~45–55s** | 1 unsupported-version refusal (`v99`, nonmutation); 1 missing-folder startup recovery + Retry; **1 native `OpeningPanel` first-frame gate + diagnostics clipboard copy + Cancel/reopen**; **1 native `ExitDecision` Cancel + browsing + confirmed `ExitAnyway` process termination** & SQLite reopen; **loopback signed update check** (2 launches: held check with responsive local edit + bad-signature notice + opt-out toggle; reopen verifying opt-out + valid signed controlled handoff after flushing note draft). | All 20+ extra launches from `LocalSqliteWorkspace` / `WorkspaceExit.Native` (10 extra exit modes) / `UpdateSettingsFlow` (3 extra startup launches) / `WorkspaceCompatibilityFlow` (`v1` & failed-manual repeats) → already in `SqliteWorkspaceTests`, `WorkspaceSnapshotTests`, `SqliteRecoveryTests`, `ReleaseUpdateTests`, `AutomaticUpdateTests`, `UpdateSettingsTests`, & headless compiled-XAML. |
| **4. `smoke-responsive-layout`** *(1920×1080)* | 1 | **~45–55s** | **No duplicated base domain journeys!** Breakpoints: `700×500` (compact overlay + **`ScreenContrast` backdrop dimming** + dismiss focus + inline form viewport Tab-through), `959` vs `960` (exact compact/wide switch), `1920×1080` maximized (**`600 DIP` prose cap + `Segoe UI` `TextPattern`** + anchored identity/photo during long scroll + **`PeopleDivider` mouse drag & keyboard nudge** + percentage resize/reopen + 1 photo/initials check at `408 DIP` narrow pane); **2 `ReportingTreeView` context-menu runs** (1 compact + 1 wide, mouse + Shift+F10/Apps key) instead of 25! | 23 redundant `AssertReportingTreeMenu` runs (~480s saved!); 12 redundant `AssertResponsiveProfileForm` states & 6 `CompactIdentityStateCases` → headless compiled-XAML; 7-size `AssertResponsiveOwnedTeamName` → headless compiled-XAML; entire `responsive-team-history` duplicate scenario (~148s saved; add 1 collapsed-warning check at `700×500` inside `smoke-responsive-layout`). |

### 6.2 CI Topology Options & Expected Wall-Clock Budget

| Topology | Native PR Jobs | Setup + Build + Display | Active Flows | **Wall-Clock Total** | **Total Native Runner-Min** | **Savings vs. Current (45.6–63.8m)** |
|---|---:|---:|---:|---:|---:|---:|
| **Current (`ci.yml`)** | 4 (`people`, `workspace`, `reading`, `context`) | ~280s (4× ~70s) | ~2,300–3,300s | **14.3 – 20.6 min** | **45.6 – 63.8 min** | Baseline |
| **Option A (Recommended): 1 Unified Native PR Job** (1920×1080; includes 1024×768 normal-window sizing) | **1** (`desktop-smoke`) | ~65s (1×) | ~195–235s | **~4.3 – 5.0 min** | **~4.5 – 5.0 min** | **~90–92% fewer runner-min; ~3–4× faster wall clock** |
| **Option B: 2 Parallel Native PR Jobs** (preserves separate 1024×768 ordinary + 1920×1080 high-res VMs) | **2** (`desktop-smoke` [journeys 1–3] + `desktop-responsive` [journey 4]) | ~130s (2× ~65s) | ~160s + ~55s | **~3.6 – 3.9 min** | **~5.7 – 6.0 min** | **~88–91% fewer runner-min; ~4–5× faster wall clock** |

*Plus one quick harness optimization:* Replacing `Find(window, id)`'s repeated `TreeScope.Descendants` walks with cached `ControlObservation.Capture` batches and tightening `Program.Await`'s `Thread.Sleep(100)` to an adaptive `20ms → 50ms → 100ms` backoff will trim another **20–30%** off the remaining UIA wall-clock time without weakening any assertion.

### 6.3 Scale & Installer Suites Remain Untouched
- `UiScaleScenarios.json` (`ScaleFlow.cs`, `RichScaleSynchronization.cs`) stays in `main-validation.yml` / manual `scale-verification.yml`.
- `InstallerLifecycle.cs` and `InstalledAutomaticUpdate.cs` stay in `installer-verification.yml` / release workflows.
