# Reviewed Import and producer verification

[Return to Testing](../testing.md).

Open this reference when changing reviewed Import, failed-Apply reentry/discard, producer capture, collector leasing or resumable collection policy.

For local Commit/refusal and recovery, read [storage and recovery](workspace-storage-recovery.md). For publication/adoption of accepted batches and complete resources, read [synchronization](workspace-synchronization.md). The [Import format](../import-format.md) and [local collection protocol](../../.github/skills/update-org/collection.md) supply supporting format/source rules. For independent writing, read [Person profiles](person-profiles.md) and [note writing](note-writing.md).

## Favorites and stale-preview rejection

Local reloads, including Favorite-triggered refresh and `SyncNow`, must invalidate
an Import preview built from an older revision before Apply can overwrite its
population/order. All three paths preserve same-revision previews;
changed-revision cases reject stale Apply,
reopen the complete incoming Favorites and accept a fresh preview.
Periodic and manual synchronization status/phase/same-revision publication
notifications (including deferred incoming adoption) preserve an open Import
preview and enabled Apply control before, during and after `PreviewImport`,
while genuine changed-revision refreshes and preserved divergence invalidate the
preview and replace stale rendered review controls with explicit guidance to
preview again (`ImportReviewAndSyncTests` in `OrgExplorer.Desktop.Tests`).
The same held `PreviewImport` contract (and `QuietSaveStatusTests`) also
verifies that preview validation shows both the Local save toolbar activity
spinner (`"Validating Import preview..."`) and the inline Import view status
without opening the top operational infobar, clearing both cleanly on preview
completion, stale invalidation, invalid JSON, and unreadable-file read errors.
For local membership/order and exact saved state, read [Favorites storage](workspace-storage-recovery.md#favorites-ordering-and-initialization).
For complete-snapshot transport, read [Favorites snapshots](workspace-synchronization.md#favorites-ordering-in-complete-snapshots).

## Producer process, collector policy and fictitious inputs

`OrgExportTests` also run in the core lane with isolated fictitious files. They
exercise the shared `ExportSession` and the actual compiled producer CLI through
a project reference: mixed profile outcomes, corrected-input recovery, retained
evidence, publication rejection, earlier-success rejection, identity correction,
JSON array cardinality and process exit status.
No live M365 connection or desktop automation is involved.

The collector workflow cases cross the same public helper/compiled-CLI seam:
atomic standing-policy startup, serial/two-worker leasing, exact prepared
requests, original lookup timestamps, stopped-worker handoff, compact sampled
estimates and complete/degraded publication. Versioned-state cases retain exact
legacy snapshots, attempts and policy through an explicit resumable upgrade,
and reject future/unknown policy formats, active work and sealed exports.
All source responses, native event streams, identities and images are fictitious.

## Captured source evidence and photo verification

`OrgExportTests` covers the local producer's public capture and
Ingest/Profile/Photo seams using fictitious session events and synthetic PNG bytes.
The required core lane builds the bundled producer through the same project reference;
it verifies exact ordered request correlation, native/MCP/error-wrapped
payloads, shared-stream worker isolation, retained partial successes, explicit
incomplete-result blockers, rejection of unverified host-saved references
(including files replaced after completion), and unchanged photo
length/content/hash validation.
It performs no live WorkIQ reads or desktop automation.

## Person-first preview and batch impact

Grouped import review uses the public import-preview/Apply seam in
`ReportingImportTests`: ordered per-Person differences, addition baselines,
distinct lifecycle/preference actions, full long values, clears and exact replay.
Existing history and photo cases retain same-value Observations and meaningful
Photo-clear outcomes. The invisible compiled Import-path Enter contract checks
one initially collapsed native disclosure and complete inline expansion without
changing saved bytes. Batch-impact cases at that same public preview/Apply seam
cover zero-inclusive Person totals, overlapping existing-person actions, Add
baselines, interleaved unchanged identities, email-only versus supplied
Observations, invalid whole batches and exact replay. Real-photo cases include
replacement and clear counts without treating a new Person's photo as a transition.
The compiled Import contract (`ImportReviewAndSyncTests` in
`OrgExplorer.Desktop.Tests`) also checks the counted collapsed end section,
identity-only recycling list, accessible warnings above counts and invalid-batch
suppression without changing saved bytes. It also drives
the actual compiled controls through 1100/700/1100 widths, checking native text
layout, inline/count/restoration, long/multiline/many differences and explicit
Add/Archive/Reactivate fallback without opening a native window.
The hosted `smoke-profile-and-pixels` journey separately checks the native
Import preview and Apply flow (`SmokeProfileJourney.cs:70-77`, plus photo-update
Import preview/Apply and returning to People) on the 96-DPI disposable desktop.
Neither in-memory nor Layer 3 compiled checks are hosted WPF pixel/input evidence.

Layer 3 `ImportReviewAndSyncTests` (`OrgExplorer.Desktop.Tests` —
`Import_review_disclosures_expose_long_multiline_archive_and_tall_details_to_ui_automation_and_scrolling`)
owns all disclosure, tall-value `TextPattern`/scrollability, and warning
overflow assertions without opening a native window:
- Adaptive `1100`/`700`/`1100` summary transitions (inline to `2 changes` and
  back) with per-character glyph bounds on `ImportIdentity` and `ImportSummary`.
- Compact `700x500` six-entry disclosures expanding long, multiline, and Archive
  rows via `IToggleProvider`, matching the nested `ImportDetail` Edit control
  peer (distinct from the enclosing `ItemsControl` data-item peer that exposes
  the same Name without `ITextProvider`), verifying complete `ITextProvider`
  text with `Segoe UI` / `10.5`-point font attributes, centering offscreen
  details in the outer `ScrollViewer` via one `IScrollProvider.SetScrollPercent`
  request (the text provider's own `ScrollIntoView` did not move the enclosing
  list in the observed regression), and checking every character glyph falls
  inside the visible viewport.
- An 81-line multiline value taller than the `700x700` review viewport:
  `ScrollToEnd()` must expose its final character and the subsequent
  `Office number: 007B → FINAL-0099` and `Office state: (none) → WA` fields.
- Ten wrapping older-evidence warnings in `ImportDiagnostics` (a read-only
  `TextBox` keeping `IsReadOnlyCaretVisible="True"` so WPF document navigation
  commands remain enabled) at both `700x700` and `700x500`: `IScrollProvider`
  scrolling to 100% must expose the final warning character while keeping
  `ImportImpactText` visible without overlap and `PreviewText` at least three
  ordinary row-heights (72 DIPs) of Person review space, with
  `avery@example.com — 1 change` expanding to the complete
  `Office number: 007B → FINAL-0099` detail and all preview steps preserving
  saved Workspace bytes.

## Failed Apply, explicit discard and scoped reentry

The invisible compiled recovery/Import probe admits one preview from the actual
ready-control event and pumps a nested dispatcher while that original handler
is still active. Recovery finishes its refresh before exposing Ready controls,
without a duplicate caller refresh invalidating the next applicable review.
Status-only finalization keeps a failed retry visibly failed, retryable and
read-only with its exact profile draft while the original file remains held.
Ordinary Preview/Apply refresh remains deferred. The existing twenty-second
observations, one request and genuinely changed-revision invalidation case remain.
The automatic-opening recovery fixture requests its one new Preview at the
actual reenabled Open control boundary, then requires Apply to remain enabled
after queued recovery presentation settles within the same 20-second observation.
Recovery drains its pending refresh before returning, rather than leaving an old
invalidation behind the new applicable review. An independent real-folder case
adopts a genuinely different revision after that review and still requires Apply
to become disabled; no stale review is accepted or replayed.

Import navigation permits returning to its own failed Apply recovery view without
clearing the retained Import error or claiming safe close. Independent note,
quick-action and dirty-profile writing still block entry. A real-folder case holds
the publication lock, rejects Apply, returns to People, releases the lock, reenters
Import and explicitly previews/applies again before checking durable values.
The compiled replay also awaits the actual reenabled Open control after each
foreground operation: its view-model outcome can precede WPF work cleanup and
does not yet authorize a competing Settings/Import action.
The explicit Import-only discard clears the rejected batch and review without
clearing independent Person/Team-note errors, Preferred-name errors or profile
drafts. Real-folder cases prove unchanged saved bytes, retained writing, and
safe-close/restart becoming available only when no other writing remains.

Import's own failed Apply is different from independent writing: its picker,
entry, Preview and Apply reuse the workflow's existing scoped `CanEnterImport`
admission. The actual compiled Apply-failure/reconcile/People/reentry/Preview/
Apply loop retains the original error until successful explicit retry and
independently reopens the reviewed result. A separate invalid note still
prevents that admission; no fault is cleared to enter Import.

## Reviewed SQLite batches and held-Apply evidence

`ImportReviewAndSyncTests` in `OrgExplorer.Desktop.Tests` drives
actual headless compiled Preview/Apply controls against an isolated SQLite
Workspace and its controlled synchronization clock. Preview, in-flight and
physically refused Apply cannot satisfy completion. Successful completion
requires Ready/reenabled controls, non-Pending feedback and a fresh public reader
of the exact reviewed Manager change: old/new emails, Import source, batch ID
and Observation time. Periodic publication may replace global HelpText without
erasing that proof; unrelated/preexisting evidence cannot satisfy it.
Successful verification awaits the actual invisible window's `Closed` event
through normal exit before returning; that event owns model disposal.
The window/model has sole workflow ownership after construction. A controlled
real periodic publisher also holds synchronization while the probe raises an
error: normal exit must be requested during that same hold, then join actual
work and dispose once before removing the independently owned fixture.
The same selector checks normal close and a real file-lease cleanup refusal.
Cleanup keeps the existing bounded observation, preserves the initiating
exception, explicitly attaches/reports secondary faults and retains an unsafe
or refused fixture rather than deleting it under unfinished work. Passive
public-workflow forwarding observes lifetime without replacing business results.
Setup/DataContext faults are inside that same protected ownership scope. The
failure-cleanup selector also raises an error only after the actual refused
Apply, failed local-save state, original lease, owner/batch and single Apply
request are witnessed. Failed normal exit is canceled and owned work drained;
only that error path may use a scoped harness Closing override. Actual Closed
remains the sole model/workflow disposal owner, and backend completion is checked
again afterward within the original20s close/join observation. Its fixture is
retained and forced cleanup is never normal-exit or Import acceptance. Success
and held-publication normal close require zero forced closures.
Captured secondary stderr is forwarded in primary-preserving cleanup immediately
after restoring its destination, even when later assertions or reporting fail.
The rich native tail (`scale-mutation-delivery-tail` in `scale-verification.yml`)
uses the same observer after its single Apply invocation,
retaining the full 10,000-Person review/final identity, subsequent native Manager
readback, 180-second `AwaitScale` observation, and 25-minute job watchdog. Its unapplied full-store
baseline is prepared before the refresh/Apply operation clocks, still charged
to the whole tail budget. Batch identity and Observation time come from the
actual reviewed Import file rather than duplicated fixture-format constants.
The fresh committed-state observation remains inside Apply's completion wait.
Invisible checks are not
hosted native acceptance or attribution of historical timeouts.
Native activity comes from the window-bound ItemStatus, not the TextBlock under
collapsed operational Details. A compiled real-adapter regression controls only
the external read provider and omits that child; fresh Apply/Preview/path gates
and exact durable Import evidence remain separate requirements.

The #94 reviewed-Import path uses that same SQLite commit boundary for partial
multi-Person updates, photos, accepted evidence, Profile changes, reporting
transitions, Team-note review and frozen context. `SqliteWorkspaceTests` compares
complete public reading state across original/later replay and reopen, checks
older observations/confirmations, stale reviews and changed source resources,
and proves rollback after a real SQLite trigger refuses the final revision write.
The trigger controls only storage refusal; retained data is asserted through the
public workflow, never by inspecting private tables. Reopening the failed batch
must still offer a non-no-op review before retry. Private Team-name set/null/operation
rejections, duplicate owner paths, unnamed gaps, dormant archival/restoration and
absence from frozen profiles/evidence remain covered. Both note scopes retain
newer owner writing and an unsubmitted profile during a real held bulk Apply;
changed profile bases still reject explicit Save rather than silently merging.

The Layer 3 `OrgExplorer.Desktop.Tests` contract (`ImportReviewAndSyncTests`)
additionally exercises compiled Back to People, search, Person switches, and
writable retained Team-note controls while the same actual SQLite writer holds
Apply, then independently reopens the coherent update/photo/history and exact
owner writing. Native reviewed Import, photo application, and process reopening
run in `smoke-profile-and-pixels`, while full 10,000-Person reviewed Import
and delivery run in `scale-verification.yml`. Lower-tier PR suites assert
deterministic causality (browsing and writing while Apply is held) rather than
per-case millisecond budgets; blocking product-latency p95 gates live
exclusively at 10,000-Person scale.
