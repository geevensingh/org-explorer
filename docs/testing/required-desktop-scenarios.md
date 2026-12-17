# Required desktop scenario selections

[Return to Testing](../testing.md).

For the four required PR/main native WPF journeys in `tests\DesktopScenarios.json`,
use this reference. Read
[harness setup and permission](desktop-harness.md#running-required-desktop-suites)
before execution and
[CI job topology](ci-and-artifacts.md#required-prmain-execution) for required
gates. Exhaustive compiled-XAML, binding, focus, chrome, exit-copy, and
responsive-layout matrices live in Layer 3 `OrgExplorer.Desktop.Tests`
([invisible compiled checks](desktop-harness.md#invisible-compiled-checks)).

## Ordinary required scenarios

Three required journeys run in parallel on separate 1024 x 768 / 32-bpp /
96-DPI GitHub-hosted Windows runners (`--verify-standard-display` verifies
native display capacity without changing it):

- **`smoke-profile-and-pixels`** (`Desktop smoke (profile)`, untouched product
  build): live window small/large `WM_GETICON` (`HICON`) comparison plus one
  application-monitor taskbar screenshot; native Win32 folder/file pickers
  (including Cancel nonmutation); actual copied JPEG and three marked PNG
  photo crops plus circular initials pixel assertions (`BitBlt` /
  `ReadPhotoPixels`, 144 x 144 DIP viewport); primary/keyboard/context-menu
  Copy with physical hand-cursor hover, tooltip discovery, OS `OpenClipboard`
  lock rejection, and transient confirmation; anchored Preferred-name popup
  and inline Edit profile save + process reopen.
- **`smoke-notes-search-and-refresh`** (`Desktop smoke (notes-search)`,
  untouched product build): Read-first Person/Team notes with Markdown
  rendering and loopback zero-remote-fetch verification; locked-SQLite autosave
  refusal with retained writing and explicit Retry/Discard; grouped Search
  4-step keyboard arrow traversal (`Up`/`Down`/`Down`/`Up` + `Enter`) and
  grouped multi-field row activation on active profiles (archived, inherited,
  and Historical team-context search is covered in `OrgExplorer.Core.Tests` and
  `OrgExplorer.Desktop.Tests`);
  physical keyboard shortcuts, mouse `XBUTTON` / `Alt+Arrow` Person navigation
  history, and Favorites drag reordering; real second-store snapshot publication
  and live peer refresh (including green photo cache-busting); Person archival
  and reopen.
- **`smoke-lifecycle-and-updates`** (`Desktop smoke (lifecycle-updates)`, the
  **only** PR smoke job built with `-ControlledUpdates`, injecting ephemeral
  `-p:UpdateTrustFile` and `-p:UpdateEffectsFile`): unsupported `v99` Workspace
  refusal without mutation; three-launch native main-window normal/maximized
  placement round-trip, immutable first-`ContentRendered` native geometry/state
  observations of the actual executable on both relaunches, unmaximize bounds
  and work-area reachability;
  missing-folder startup recovery (Retry/Choose);
  native opening-fixture first frame, diagnostics clipboard copy, and
  cancellation; real-EXE `ExitDecision` (`Exit anyway`) process termination and
  independent reopen; two-launch controlled loopback signed update download,
  safe-point drain, and installer-boundary handoff (see
  [controlled verification](../update-protocol.md#controlled-verification)).

## High-resolution required scenarios

One required journey runs on a separate disposable 1920 x 1080 / 32-bpp /
96-DPI GitHub-hosted Windows runner (`Desktop smoke (responsive)`, untouched
product build, `-HighResolution` / `--prepare-high-resolution`):

- **`smoke-responsive-layout`**: 700 x 500 compact People overlay dismissal
  backdrop contrast (`ScreenContrast`), collapsed attributed Team-note warning,
  and inline-editor Tab traversal; 959 vs 960 DIP breakpoint switch; 1920 x 1080
  600-DIP prose cap, Segoe UI text, anchored identity during long scroll,
  physical/keyboard `PeopleDivider` drag, narrow photo + initials 144-DIP circle
  preservation, percentage resize + process reopen, and native reporting-tree
  context-menu targeting (mouse and keyboard).

`tests\DesktopScenarios.json` (4 PR journeys) and `tests\UiScaleScenarios.json`
(3 explicit 10,000-Person journeys) are nonempty, unique, and disjoint. Every
job requires its own clean `scenarios.json` `Passed` entry; an ordinary run
never substitutes for `smoke-responsive-layout` or explicit UI scale.
