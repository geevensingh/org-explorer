# Explicit scale verification

[Return to Testing](../testing.md).

For the unified 10,000-Person workflow, single-pass C# hard p95 gates,
isolated prefix/tail WPF workers, and logical handoff contract, use this
reference. These workloads are distinct from
[required PR/main smoke](ci-and-artifacts.md#required-prmain-execution). Read
[release and manual verification](release-and-manual.md) for dispatch and
publication integration, and [historical performance validation](../performance-validation.md)
for older fixture notes and archived measurements.

## Separate scale commands and results

`.github/workflows/scale-verification.yml` (**Scale verification**) is the sole
10,000-Person workflow (see
[ADR 0010](../adr/0010-native-github-actions-ci-and-scale-gates.md)). It runs
one clean pass with `permissions: { contents: read }` and zero signing secrets
under three triggers:

1. **`workflow_call`** from `release.yml` (inline before every product release
   unless the owner explicitly invokes an emergency `skip_scale` hotfix).
2. **Nightly `schedule`** (`17 7 * * *` UTC on `main`, never publishes;
   failures surface natively).
3. **Manual `workflow_dispatch`** on any pushed branch or exact 40-character
   `candidate` SHA (never publishes).

| Job | Command | Selection | Blocking gate |
|---|---|---|---|
| `Higher-tier reporting graph` (`higher-tier-graph`) | `dotnet test tests\OrgExplorer.Core.Tests -c Release --filter Category=HigherTierGraph` | 10,001-Person reporting-chain `Import batch` (`Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap`) | Exact TRX pass (1 passed, 0 failed) |
| `Non-UI 10K performance` (`non-ui-performance`) | `.\eng\Run-Performance.ps1 -ExpectedRevision <sha>` | `OrgExplorer.Persistence.Tests` `Category=Performance` (10,000-Person durable SQLite workload) | C# hard `p95 <= 1,000 ms` (21 ordinary profile saves) + full semantic/reopen checks |
| `UI 10K scale (prefix)` (`ui-scale-prefix`) | `.\eng\Run-UiScale.ps1 -Worker prefix -ExpectedRevision <sha> -RunId <id>` | `scale-mutation-save-prefix` on 1920 x 1080 runner | C# hard `p95 <= 1,500 ms` (normal-EXE and held-export phases) + logical handoff upload |
| `UI 10K scale (tail)` (`ui-scale-tail`, `needs: [ui-scale-prefix]`) | `.\eng\Run-UiScale.ps1 -Worker tail -ExpectedRevision <sha> -RunId <id> -PrefixHandoffDirectory <dir>` | `scale-mutation-delivery-tail` + `scale-navigation-rendering` on isolated 1920 x 1080 runner | Minimal `candidate + runId` handoff check + C# hard `p95 <= 1,500 ms` + full navigation/rendering |

Each job runs with a native 25-minute `timeout-minutes` watchdog, writes a
concise latency/scenario table to `$GITHUB_STEP_SUMMARY`, and always uploads
14-day diagnostic artifacts (`scale-higher-tier-graph-*`,
`scale-non-ui-performance-*`, `scale-ui-prefix-*`, `scale-ui-tail-*`).

## UI scale workers and logical handoff

Both non-UI and UI scale share `ScaleFixture`: 9,900 active + 100 Archived
people, a 42-edge deep reporting chain, 2,500 photo references, 1,000 Person
notes, 111 Team notes, and 200 frozen Historical team context captures.
`tests\UiScaleScenarios.json` and `tests\UiScaleWorkers.json` partition the
three native scenarios across two isolated 1920 x 1080 workers:

- **`scale-mutation-save-prefix` (`prefix`):** exercises 20 Team-editor,
  42 Person-navigation, and 21 durable save samples (12 predetermined inputs at
  250 ms spacing per note) in both the normal WPF executable and a real
  held-export WPF host (controlling only the 60 s synchronization clock and
  snapshot export hold), plus a held profile Commit proving Settings and Person
  browsing remain responsive. Publishes the complete `.oesnapshot` and uploads
  a 1-day `ui-scale-prefix-handoff-<run_id>` artifact.
- **`scale-mutation-delivery-tail` (`tail`):** publicly Joins the prefix
  worker's actual `.oesnapshot` (never reseeding with `ScaleFixture.Build`),
  verifies complete reopened state, runs 21 normal-EXE profile Save samples,
  Favorite mutation, reviewed 10,000-Person Import, and two-store external
  snapshot delivery (`SyncNow` readiness guarded via `AwaitScale` so an
  in-flight 60 s periodic sync never triggers a premature UIA timeout), then
  independently reopens profile, Manager, Favorite, note, and photo state.
- **`scale-navigation-rendering` (`tail`):** observes the pending Opening
  workspace details view during real 10K load, runs full 9,900-Person /
  150-manager `Expand subtree` with live search, cancellation, partial-state
  retention, and resumption, realizes/scrolls a distant virtualized row, and
  checks current/archived/frozen search, Manager navigation, photo pixels, and
  rendered Markdown.

`handoff.json` carries minimal `revision` (`candidate`) and `runId` binding
checked by `Run-UiScale.ps1 -Worker tail` alongside only the immutable
`.oesnapshot`, preferences, and metadata (never raw SQLite, WAL, or SHM files).
The obsolete combined `--ui-scale` selector is rejected; local investigation on
an authorized isolated desktop must run `-Worker prefix` then `-Worker tail`.

## Latency boundaries and execution watchdogs

- **Blocking C# p95 gates (10K scale only):** Non-UI SQLite ordinary profile
  Save enforces nearest-rank `p95 <= 1,000 ms`; native WPF rich Person/Team-note
  and profile saves enforce `p95 <= 1,500 ms` while retaining the 1,000-ms goal
  in JSON artifacts and `$GITHUB_STEP_SUMMARY`. Editor-open and
  Person-navigation p95 timings remain informational (owner decision 2026-11-20)
  with every raw sample and functional usability check retained.
- **Request-scoped acknowledgment and independent reopen:** Rich note saves
  measure from native input through WPF delivery of the request-scoped
  accepted-writing receipt (`NoteDraft.AcceptedWritingFingerprint`), never
  optimistic editor text. Every sample also performs a fresh public
  `ExistingOnly` reopen (timed separately) to confirm exact owner/writing
  durability.
- **Watchdogs & observation bounds:** Native GitHub Actions `timeout-minutes: 25`
  bounds every job (no custom whole-lane self-kill cutoffs or multi-sample
  cohorts; see [ADR 0010](../adr/0010-native-github-actions-ci-and-scale-gates.md)).
  `SCALE_DEADLINE_AT` bounds the held-export fixture to the 25-minute worker
  window; general scale UIA waits use `AwaitScale` (180 s) and 10K tree
  realization/expansion uses `AwaitScaleTree` (360 s). Sub-ceiling latency
  drift is reviewed from `$GITHUB_STEP_SUMMARY` and 14-day JSON/TRX artifacts.