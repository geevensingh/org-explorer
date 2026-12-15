# CI, local checks and artifacts

[Return to Testing](../testing.md).

For required CI jobs, non-UI local commands, product-output isolation, and
diagnostic artifacts, use this reference. Read
[desktop harness operation](desktop-harness.md) before native or Layer 3
execution, and [scale verification](scale-verification.md) for the explicit
10,000-Person suite.

## Required PR/main execution

Every PR and `main` push—including documentation-only and test-only changes—runs
all eight parallel worker jobs plus the trivial `CI` aggregator on
`windows-latest` in `.github/workflows/ci.yml` with **zero PR path filtering**,
no custom whole-lane wall-clock self-kill cutoffs, and generous native GitHub
Actions `timeout-minutes` watchdogs (see
[ADR 0010](../adr/0010-native-github-actions-ci-and-scale-gates.md)):

| Job name | ID | Watchdog | Command / scope |
|---|---|---|---|
| `Core and view models` | `core` | 20 min | `dotnet test tests\OrgExplorer.Core.Tests -c Release --no-restore --filter Category!=HigherTierGraph` |
| `Real filesystem persistence` | `filesystem` | 20 min | `dotnet test tests\OrgExplorer.Persistence.Tests -c Release --no-restore --filter Category!=Performance` |
| `Release, packaging, and repo contracts` | `contracts` | 20 min | `fetch-depth: 0`; on `pull_request`, `Assert-ReleasePrGuardrail -FromCiEnvironment`; then `.\eng\Test-Contracts.ps1` |
| `Desktop XAML and layout` | `desktop-xaml` | 20 min | `dotnet test tests\OrgExplorer.Desktop.Tests -c Release --no-restore` |
| `Desktop smoke (profile)` | `desktop-smoke` | 25 min | `.\eng\Invoke-DesktopSmoke.ps1 -Scenario smoke-profile-and-pixels` (1024 x 768) |
| `Desktop smoke (notes-search)` | `desktop-smoke` | 25 min | `.\eng\Invoke-DesktopSmoke.ps1 -Scenario smoke-notes-search-and-refresh` (1024 x 768) |
| `Desktop smoke (lifecycle-updates)` | `desktop-smoke` | 25 min | `.\eng\Invoke-DesktopSmoke.ps1 -Scenario smoke-lifecycle-and-updates -ControlledUpdates` (1024 x 768) |
| `Desktop smoke (responsive)` | `desktop-smoke` | 25 min | `.\eng\Invoke-DesktopSmoke.ps1 -Scenario smoke-responsive-layout -HighResolution` (1920 x 1080) |
| `CI` | `ci` | 5 min | Trivial `${{ needs.*.result }}` aggregator; sole required ruleset check (`eng\Configure-Repository.ps1`) |

Each native smoke job runs one journey on its own disposable Windows runner;
UI Automation never shares a desktop. `CI` fails closed if any worker is
failed, skipped, cancelled, or timed out. Native GitHub Actions reruns work
directly without custom retry-receipt composition.

## Local contract checks

Default non-UI local verification runs the three C# test projects directly plus
sequential contract verification:

```powershell
dotnet test tests\OrgExplorer.Core.Tests -c Release --filter Category!=HigherTierGraph
dotnet test tests\OrgExplorer.Persistence.Tests -c Release --filter Category!=Performance
dotnet test tests\OrgExplorer.Desktop.Tests -c Release
.\eng\Test-Contracts.ps1
```

`eng\Test-Contracts.ps1` runs with `$ErrorActionPreference = 'Stop'` and
executes eight sequential PowerShell suites followed by production Release
packaging checks:

1. `tests\Release.Tests.ps1` (ADR `0009` planning, Release intents, Compatibility contracts)
2. `tests\Release.Gates.Tests.ps1` (`Assert-TrustedCi`, mainline ancestry, scale/hotfix/renewal gates)
3. `tests\Release.Publication.Tests.ps1` (draft promotion, commit-history descriptions, SHA-256 checks)
4. `tests\Release.Renewal.Tests.ps1` (14-day signed manifest validity, `<= 7`-day renewal, Actions-API verification)
5. `tests\Release.Workflow.Tests.ps1` (workflow graph and trigger invariants)
6. `tests\Release.Payload.Tests.ps1` (signed manifest and package inventory rules)
7. `tests\Update.TrustLifetime.Tests.ps1` (byte-based trust inspection without file-mapping locks)
8. `tests\ApplicationIcon.Tests.ps1` (all 10 transparent 32-bit ICO frames)
9. Fresh `dotnet publish src\OrgExplorer.Desktop -c Release`, `tests\Update.Trust.Tests.ps1`, `tests\ApplicationIcon.Tests.ps1 -Executable`, and `product-output-isolation`.

For a narrow change, run focused `dotnet test --filter` selectors against the
owning test project instead of rerunning unrelated suites. Workflow helpers
`eng\Test-ImplementationBaseline.ps1` and `eng\Verify-DocumentationHandoff.ps1`
remain available for agent preflight and documentation-handoff verification.

## Product output and native resource contracts

Dependency lock files (`packages.lock.json`) are authoritative; CI restores
with `--locked-mode`. `product-output-isolation` in `eng\Test-Contracts.ps1`
rejects any published product directory containing fixtures, `.test-workspaces`,
test assemblies (`Core.Tests`, `Persistence.Tests`, `Desktop.Tests`,
`Desktop.Smoke`, `Installer.*`), `ScaleFixture`, `ControlledUpdateEffects`, or
Roslyn analyzer DLLs (`BannedApiAnalyzers`, `*\analyzers\*`).

`ApplicationIcon.Tests.ps1` decodes all 10 ICO frames (`16`–`256` px) and, with
`-Executable`, compares every PE default icon-group frame without executing the
app. `Update.TrustLifetime.Tests.ps1` verifies byte-based trust inspection so
temporary assemblies delete cleanly without Windows DLL-mapping locks.
`UninstallProcessTests` exercises deferred uninstall child-process completion
using an owned non-UI fixture without running Setup or WPF.

## Artifacts and desktop scenario results

`ci.yml` uploads diagnostic artifacts **only on failure** (`if: ${{ failure() }}`,
14-day retention):

- `core-attempt-<attempt>`, `filesystem-attempt-<attempt>`, `desktop-xaml-attempt-<attempt>`: TRX files.
- `contracts-attempt-<attempt>`: `contracts.log` and JSON diagnostics.
- `desktop-smoke-<journey>-attempt-<attempt>`: `scenarios.json`, `*-ui.log`, and failure-frame PNGs.

`scenarios.json` (`schemaVersion: 1`) records `NotRun` -> `Running` ->
`Passed`/`Failed`, timestamps, fixture paths, and error details. Each smoke
scenario runs in an isolated `.test-workspaces\desktop-*` folder that is deleted
on success and preserved on failure alongside `*-ui.log`.