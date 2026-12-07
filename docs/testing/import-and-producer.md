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
preview again (`--verify-import-preview-sync`, also in `--verify-profile-refresh`).
The same held `PreviewImport` contract (and `--verify-quiet-save-status`) also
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
The compiled Import contract also checks the counted collapsed end section,
identity-only recycling list, accessible warnings above counts and invalid-batch
suppression without changing saved bytes. Its narrow `--verify-import-review`
selector also drives
the actual compiled controls through 1100/700/1100 widths, checking native text
layout, inline/count/restoration, long/multiline/many differences and explicit
Add/Archive/Reactivate fallback. It uses the same public preview and compiled
contract as the full profile-refresh selection; it does not open a native window.
The hosted profile journey separately checks every collapsed identity/summary
character's actual TextPattern rectangle on one line, complete expanded text,
unchanged typography, Space-key disclosure and 1000/700/1000 width transitions
on the established 96-DPI disposable desktop. Long/multiline values, many fields
and lifecycle fallback retain full details and unchanged saved bytes. Native
read-only text providers support those character checks; a one-line outer box
alone is not evidence. The hosted journey also checks impact counts, identity-only
unchanged expansion, independent warnings/error/replay status and ordinary
zero-change explanation. Neither in-memory nor compiled checks are hosted WPF evidence.

The same compiled Import selector checks an 81-line valid value taller than the
700x700 review viewport: scrolling to the end must expose its final character
and the subsequent Office number and Office state fields. Ten real wrapping
older-evidence warnings must remain complete and independently scrollable at
700x700 and 700x500, with visible impact and at least three ordinary row-heights
(72 DIPs) of Person review space. The hosted profile journey adds actual
per-character TextPattern rectangles for the tall value's final line and both
following fields. It also uses single Ctrl+Home/Ctrl+End actions on sixteen
wrapping diagnostics to observe complete first/last warnings, visible counts
and usable review space at both compact heights, followed by Space-key Person
expansion/collapse. These assertions and their named captures need the existing
isolated hosted desktop; compiled checks do not prove native input or pixels.
The shared disclosure helper makes one focus request and one Space action per
transition and only observes afterward; it does not retry actions.

Import detail discovery matches the real `ImportDetail` Edit control and exact
full value, not only its Name: the enclosing ItemsControl data-item peer exposes
the same Name but no TextPattern. The compiled review walks that actual nested
automation peer tree and requires the selected text provider's complete
payload. `--verify-import-review-reused` provides a tight non-UI loop through the
full profile-refresh fixture's Settings/folder rejection and Import path, including
its retained `Juniper` building baseline. It uses the same assertions as the full
`--verify-profile-refresh` command, rather than recreating a fresh shallow window.
Expected before-values distinguish that known fixture from the standalone fixture's
absent building; exact full before/after, wrapping and final-character assertions
remain. The diagnostics cap leaves room for nonzero action counts at 700x500 as
well as the existing 72-DIP minimum review-space check.

Adaptive disclosure acceptance intentionally reveals a requested detail in the
outer Person review list before checking its glyphs. One focus request first
establishes the actual read-only detail as the keyboard reading destination.
A partially visible control
or completed ExpandCollapse state does not prove its text is reached. When the
detail is outside the current viewport, one scroll-percent request centers its
actual bounds using the observed viewport and vertical view size; no action is
retried. Fresh complete document/typography and every character rectangle must
then pass within the existing 20-second observation budget. Collapsed one-line
checks also observe actual settled glyphs, without relaxing their geometry.
Timeout diagnostics retain the selected ID/type/name, offscreen state, control
and viewport bounds, scroll percent/view size and last missing/clipped character.
The tight Import selectors and full profile-refresh contract include a real
six-entry compact fixture, sequential long/multiline/Archive disclosures and
actual complete glyph geometry after outer scrolling. The text provider's
own ScrollIntoView did not move this enclosing list in the observed regression;
compiled success is still not a hosted physical-input or screen-rectangle pass.

Those selectors and the full profile-refresh contract also replay the accepted
ProfileJourney history before the actual adaptive, tall and many-warning inputs:
the shared initial photo import, copied-profile Save/restore evidence, owned
Team-name changes, the shared Morgan-to-Rowan import, inherited-owner edits,
Preferred name and LinkedIn Save. The shared initial import retains the distant
branching Manager's single-report ancestor and 24 earlier roots used by automatic
Person-selection acceptance, plus the import-review archived reference: 30
initial People and 31 after adding Rowan. The replay pins local recording time and checks
the independently known restored values and Manager evidence. It retains the
separate 700x500 glyph regression; the complete-history adaptive phase uses the
hosted journey's 700-DIP height, followed by tall review and sixteen complete
diagnostics at 700x700/500. Preview diagnostics record CanApply, errors, warnings,
exact impact and per-Person changes. Sixteen genuine older warnings must produce
only Avery's `007B` to `FINAL-0099` Office-number change, with four unchanged
People and every action count zero: Morgan's supplied Manager remains Rowan.
The entire preview sequence preserves saved bytes. Native keyboard, all required
character rectangles and captures remain separate hosted acceptance.

Read-only diagnostics retain a visible reading caret: WPF disables document
navigation commands when a read-only TextBox hides its caret. The complete-history
loop executes the actual document-start/end commands, requires the collapsed
selection at the exact endpoint, and observes every first/last warning character.
Its invisible window cannot activate native keyboard focus, so it explicitly
reveals the command's actual caret rectangle through the public scrolling surface.
That is not evidence of automatic scrolling or physical keyboard input.
The hosted loop confirms focus before one Ctrl+Home/End action, then requires the
exact native caret endpoint, complete document/typography and every requested
warning glyph within the existing 20-second observation budget. Scroll percentage
is diagnostic, not a substitute for visible content. State records include the
actual focused element, selection/caret, native scrollbar offset/range and
derived extent/viewport, outer review geometry and first/last glyph bounds.
The tall disclosure's closing focus and the intervening Person disclosure are
retained across both compact heights, with usable counts/list and saved bytes.
Neither input nor scroll actions are retried; native glyph tolerances are unchanged.

At that final many-warning disclosure, the shared rendered expectation is the
complete `Office number: 007B → FINAL-0099` difference, distinct from the semantic
`1 change` count. The full-history compiled loop checks the actual text-provider
document and Segoe UI/10.5-point attributes, every identity/summary character and
one-line geometry at both compact heights before expanding the Person. Hosted
checks retain the same exact text, typography and complete glyph requirements;
text/typography failures report expected and actual text and both font attributes.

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

`--verify-import-apply-observation` (also in `--verify-profile-refresh`) drives
actual invisible compiled Preview/Apply controls against an isolated SQLite
Workspace and its real 60-second synchronization clock. Preview, in-flight and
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
The rich native tail uses the same observer after its single Apply invocation,
retaining the full 10,000-Person review/final identity, subsequent native Manager
readback, 180-second wait and 660-second tail budget. Its unapplied full-store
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

The invisible `--verify-profile-refresh` contract additionally exercises compiled
Back to People, search, Person switches and writable retained Team-note controls
while the same actual SQLite writer holds Apply, then independently reopens the
coherent update/photo/history and exact owner writing. The `compatibility-settings`
hosted tail adds representative reviewed update/photo Apply, held-transaction
native browsing/writing, original/later no-op replay and separate-process reopen.
Its `*-sqlite-reviewed-import.json` schema 2 records candidate/run/attempt/product hash,
distinct editing/reopened process IDs, exact batch/capture/note/version/resource
identities and complete reopened-state digest. It retains raw native Back/Person
navigation samples as diagnostics and a separately labelled bulk duration
with no ordinary-edit one-second budget. Named `sqlite-reviewed-import-preview`,
`sqlite-reviewed-import-retained-owner`, `sqlite-reviewed-import-history` and
`sqlite-reviewed-import-reopened` captures carry actual desktop pixels/metadata.
Compiling this tail or running invisible controls is not hosted interaction
acceptance. All existing note workloads, native sample counts/targets, required
scenario manifests and deadlines remain unchanged; combined rich 10,000-Person
and background-publication proof remains #100.

The held-Import JSON also retains bounded `heldApplyBrowsing.decomposition`:
three samples (Back, Avery Select, Morgan Select), request start/return offsets,
the original unadjusted total, poll count, and started/completed/total/max time
for each fresh email/heading query. Queries retain the original short-circuit
predicate and run only after the actual native request; no pre-request cache
warming or extra Select is introduced. Retained-writing SetValue start/return
offsets use the bulk Apply clock; each sample uses its original Back/Select clock.
Exception evidence contains type/HResult, never writing or error messages.
This decomposition is emitted with the existing final JSON, not before a failed
earlier lifecycle step. Native request time includes provider/dispatcher work,
and a fresh query can wait for product work; neither duration alone establishes
pure observer overhead or a product root cause. No component is subtracted.
The existing invisible compiled selection additionally records handler/layout
durations and requires the same Apply/writer held before and after each existing
Person switch. Those are structural no-save-wait diagnostics, not native proof.
The owner approved aligning this extra held-bulk check with the agreed contract:
both selections must reach the exact usable Person while the same actual Apply
transaction remains held and unpublished, without losing retained owner writing.
The two unadjusted times remain diagnostic, not a per-selection deadline or a p95
estimate. Schema 2 marks `heldApplyBrowsing.timingUse` as `diagnostic` and removes
the old per-case `budgetMs` field. The original 42 native navigation samples are
informational; ordinary durability, continued typing and functional checks remain.
