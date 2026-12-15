# Person-note and Team-note writing

[Testing index](../testing.md)

Read this for immutable note drafts, autosave, admitted/newer generations, failed saves, scoped discard and independent durable writing.

Related guidance: [Exact note reading and context](note-reading-context.md), [Person-text cancellation](person-text.md), [Workspace recovery](workspace-storage-recovery.md), [publication and adoption](workspace-synchronization.md), and [separate rich-scale contracts](scale-verification.md#separate-scale-commands-and-results).

## Immutable drafts and scoped cancellation

Both Person-note and Team-note public workflow/view-model draft-discard cases
run directly in `OrgExplorer.Core.Tests` (`PersonNoteTests` / `TeamNoteTests`),
using the real shared draft coordinator with `FakeTimeProvider` and explicit
synchronization gates (`WorkspaceSignals.WaitForAsync`). They prove
admitted-discard refusal, exact owner writing, and scoped idle discard
preserving independent unsubmitted input with zero wall-clock sleeps.
`OrgExplorer.Persistence.Tests` remains responsible for SQLite durability and
actual Commit barriers.

`BeginNoteDraft` captures an immutable Person/Team document base (or expected
absence) at the workflow/view-model seam. Editors display that snapshot and
`RetainNoteDraft` marks it dirty without waiting behind in-flight Workspace I/O.
Close/restart stays blocked through first autosave and retries; `SaveNoteDraft`
returns the next base on success, retained again for newer typing. Real-store
tests cover incoming adoption deferral before first save, stable pending
creations, stale bases, deliberate discard/intentional edits, and ordinary I/O
recovery/retry. Complete snapshot validation replaces retired frontmatter/parser
protocols; Team confirmation and format checks stay explicit.

All delayed continuation, stall-boundary, held-Commit, busy-discard,
inherited-secondary-navigation, and refresh/error-retention fixtures share
`FakeTimeProvider` (controlling `noteAutosaveTimeProvider` and workflow/request
clocks) and `WorkspaceSignals.WaitForAsync` instead of synthetic wall-clock
sleeps or temporary admission relaxations.
Dedicated 3-second stall tests explicitly advance `FakeTimeProvider` across the
queue-inclusive 3-second deadline (`Stalled`/unknown outcome while browsing
stays available and editing pauses until explicit reconciliation), while
non-timing fixtures leave the request clock unadvanced so held operations test
pure causality deterministically. Real-SQLite/process deadlock ceilings use
generous 15–20 s waits and serialized collection execution
(`"parallelizeTestCollections": false` in `xunit.runner.json`).

The small-fixture continuous-typing persistence test in `SqliteWorkspaceTests`
asserts deterministic causality (multiple independently reopened committed
values during sustained typing under `FakeTimeProvider` and exact final reopen)
rather than a 2-Person PR millisecond cutoff; blocking product-latency p95
gates live exclusively in 10,000-Person
[scale verification](scale-verification.md#separate-scale-commands-and-results).
Production autosave cadence (250 ms), SQLite busy handling, and the 3-second
stall timer remain unchanged.

The same normal SQLite format-3 authority retains Person/Team note identities,
ownership, complete Markdown, timestamps, archival, and Team confirmation/context
revisions. Earlier staged SQLite 1/2 and every readable-file format are refused
without mutation and with recreate/upgrade guidance; no schema upgrade or retired
engine fallback remains. Complete-snapshot synchronization is the shipping path.
The observable view model owns pending creations and latest drafts independently
of displayed controls. Its first-edit 250-ms cadence cannot be postponed by typing;
one worker serializes captured revisions, retains newer generations after completion,
and makes failed writing retryable without another creation identity. Local Person
and exact-note browsing do not use the legacy draft veto. Safe close still requires
all retained writing to commit. The focused stalled/recovery and informed-exit
[contracts](workspace-opening-exit.md#normal-close-cancel-and-informed-exit-anyway)
cover the remaining failure/close behavior.

The failed-note case also opens Settings and attempts Close once. Rejection must
reveal the retained work area instead of leaving Settings over the failed editor,
including after queued focus work settles. Owner, title, Markdown, actionable
failure text, and saved file bytes must remain intact. Layer 3
`OrgExplorer.Desktop.Tests` (`NoteControlsAndMarkdownTests`,
`QuietSaveStatusTests`, `WorkspaceExitTests`, `ImportReviewAndSyncTests`) owns
the headless compiled-XAML recovery, independent-note leave, Import-recovery
admission, Manager-choice demand, and accepted-writing receipt regressions,
while Layer 4 `smoke-notes-search-and-refresh` verifies native Read/Edit
rendering, loopback zero-fetch, locked-SQLite autosave refusal, and explicit
Retry/Discard.

## Durable typing and save handoffs

`SqliteWorkspaceTests` proves both scopes' durable creation/edit/archive/restore,
Ongoing selection, inherited Team context, actual Person switches during a real
SQLite writer lock, newer typing, failure/retry identity, and scoped discard.
Continued typing under `FakeTimeProvider` deterministically produces multiple
independently reopened committed values before idle and exact final writing
without small-fixture PR millisecond cutoffs.
Public workflow wrappers also hold an actual successful SQLite SaveNoteDraft
return after commit in both scopes. Typing in that gap must not reinstall the
old base; the coordinator installs its accepted successor before retaining newer
writing, which must then commit/reopen under the same owner/identity. While a
save is admitted, typing updates its generation without reclaiming workflow-base
retention from the writer. These cases keep safe close unavailable and browsing
usable through the gap. Separate admitted-call gates allow a real second local
workflow to commit/deliver a different base: that save must still be rejected,
retaining both the other committed writing and recoverable local draft. No
private-table assertions, production-only hooks, unconditional base replacement,
or storage-I/O locks around UI draft updates are used.

Layer 3 `OrgExplorer.Desktop.Tests` (`NoteControlsAndMarkdownTests`) drives
both compiled editors before a held commit and real selection events, retaining
exact newer writing and owner through late completion without showing a native
window. Its held-note navigation oracle requires the same admitted save/base to
remain saving without error before and after each selection/layout while the
SQLite writer stays held and safe close stays unavailable, then verifies exact
committed reopen after release. Deliberately held profile-save navigation has
the [structural causality policy](person-profiles.md#durable-saves-and-held-navigation).

Native 20-editor / 42-navigation / 21-durable-save p95 sampling lives
exclusively at 10,000-Person scale in `scale-verification.yml` (`p95 <= 1,500 ms`
inclusive ceiling in both normal-executable and held-export phases while
retaining the 1,000-ms goal and informational editor/navigation p95
observations; see [scale verification](scale-verification.md#separate-scale-commands-and-results)).
`NoteCommitObservation` (accepting an optional `TimeProvider?` in lower-tier
tests) independently reopens the real Workspace to verify durable coverage and
exact timestamp independence without polling loops.

Another real-file fixture rejects Person/Team-note creation with the publication
lock, then delivers an unrelated valid profile change. Note feedback keeps the
retained creation error without a refresh-success prefix; distinct current
failures remain alongside it, and deliberate resolution restores quiet feedback.

External-delivery retries use the same distinction for profile and Person/Team
note drafts: settled main-work controls plus concrete rejection and pending
writing, followed by unchanged owner/editor and delivered-byte assertions.
Before invoking Retry once, subscribe to actual activity changes and require that
retry's saving activity followed by retained-writing Pending completion.

## Commit acknowledgment and cancellation

For the rich 10,000-Person save clock, observation lifecycle, and exact
post-Commit acknowledgment, read
[scale verification](scale-verification.md#separate-scale-commands-and-results).

Layer 3 `NoteControlsAndMarkdownTests` proves the request-scoped
accepted-writing receipt (`NoteDraft.AcceptedWritingFingerprint`) for both note
scopes while a real SQLite Commit is held and newer writing remains Pending. It
rejects optimistic input before Commit, holds the actual successful public
`SaveNoteDraft` return and synchronization-context notifications, and proves
that independently committed writing or an accepted model Basis cannot
acknowledge before native metadata delivery. Missing/malformed/stale receipts,
wrong scope/owner/note/title/writing, unsubmitted covering payloads, disabled
editing, and failure feedback remain negatives. Unsaved creations and failed
first saves expose no receipt. Every case independently reopens exact latest
title/body and owner with wrong-owner absence after release, and verifies
single-entry presentation cache invalidation without rehashing unchanged notes.
These headless checks establish provenance/race semantics, not hosted rendering
or 10,000-Person latency acceptance.

The pending-observation cancellation fixture holds the actual admitted app
transaction before Commit through cancellation; a competing SQLite writer
would instead end the app attempt at the unchanged one-second busy limit.
Exit cancellation is observed through the caller's cancellation-aware `Task`
for the entire operation, including a completed-await/queued-continuation gap,
via owned non-UI `OrgExplorer.Storage.ProcessFixture` children holding real
Commit and snapshot-export boundaries. Periodic suppression is released by
cancellation itself while the held export, truthful unpublished/local-save
state, and browsing remain intact until publication settles.
