# Workspace publication, adoption and divergence

[Return to Testing](../testing.md).

Open this reference when changing complete logical snapshots, publication truth, incoming adoption, periodic/manual synchronization or deliberate whole-version recovery.

For local Commit and unresolved receipts, read [storage and recovery](workspace-storage-recovery.md). For latest-publication close guards, read [opening and exit](workspace-opening-exit.md). For held reviewed Apply, read [Import and producer verification](import-and-producer.md). For explicit rich-scale selection and budgets, read [scale contracts](scale-verification.md#separate-scale-commands-and-results).

## Favorites ordering in complete snapshots

`WorkspaceSnapshotTests` supplies #143's exact-order interchange-2
publication/adoption/reopen, initialized-empty and supported unordered
interchange-1 initialization (including equal-name input ties), pre-transport
local continuation, pristine Join and unresolved-receipt recovery. It retains
independently expected private notes, Team names, photos, history and Import
replay alongside exact unsorted identity sequences. Whole-version choice
selects and later restores complete competing arrangements; malformed, changed
and future delivery retains the previous order/content and provider bytes before
deliberate repair/retry. Existing retained-writing, actual adoption Commit failure
and provider-outage cases also observe ordered Favorites. Cold read-only WAL cases
cover deferred pre-transport initialization and explicit recovery.
Future local publication metadata refuses both reopen and commit-time downgrade.
The pristine Join regression covers both an initialized empty ordering table and
`Fixtures\workspace-sqlite-v3-pristine-87c6ade.zip`, the unchanged, cleanly closed
empty store created through `ApplicationWorkflow.CreateFileBacked().OpenWorkspace`
at pinned main `87c6adeacaef6de440fcf344900e8f23a8571f10`. The original fixture
has no Favorites-order or synchronization tables and independently reopened and
Joined a complete snapshot on that revision. It is not a modern store with
ordering removed or a main-database-only copy of active WAL state. Its original
seed revision is `1f32abe5-7cc4-4d72-8722-b3edf1c564a3`. Both cases retain that
revision through initialization/reopen, then publicly Join and adopt the exact
ordered snapshot and private writing without changing provider bytes. Pending
Join cases also reopen supported old seeds with a configured folder and retain
their original revision through reconfiguration and adoption.
The existing complete-state handoff hashes the unsorted Favorites identity
sequence as well as Person/private content, and its ordinary fictitious-file cases
retain a nonalphabetical arrangement after independent public Join/reopen.

For local refusal and initialization evidence, read [Favorites storage](workspace-storage-recovery.md#favorites-ordering-and-initialization).
For preview invalidation during Sync, read [stale Import previews](import-and-producer.md#favorites-and-stale-preview-rejection).

## Fresh publication validation and close-preparation boundaries

Only the normal-close preparation wrapper requires the pre-operation head to
remain unchanged. The shared refresh/publication helper permits legitimate
incoming adoption and independently checks the post-operation current and
published revisions instead. Layer 3 `ImportReviewAndSyncTests` and
`WorkspaceExitTests` (`OrgExplorer.Desktop.Tests`) drive that same helper
through actual compiled Sync controls and two real stores, verifying new
incoming profile/note data and matching current/published revisions, and
requiring close-only preparation to reject an unexpectedly advanced head
without losing the adopted version.
The normal-close preparation replay observes the same enabled Sync now and
locally-saved-and-published text predicate as native publication preparation,
not only the underlying model's completion.
Real-store synchronization coverage requires three full semantic validations
when two retained incoming versions precede a genuinely newer outgoing version,
not repeated reconstruction of the same content during retention.
Retention still rereads and integrity-checks
actual artifacts; changed bytes must receive fresh semantic validation, even
during that same publication. No validation result survives into a later pass.
The rich no-window diagnosis reproduced the original 20-second readiness
predicate failure with two retained snapshots; reusing exact-content validation
within that pass removes repeated SQLite reconstruction without changing the
native observation, workload, close guard or scale budgets. This is not complete
hosted rich-scale acceptance or attribution of the historical runner's exact phase.

## Complete snapshots, retained writing and adoption admission

The incoming-adoption draft-retention fixture holds the existing actual validation
phase until the Preferred-name/profile/note draft is retained, rather than racing
a competing SQLite writer's busy failure after a directory-watcher signal.
Immediate and delayed continuations require validation still active and editing
available before retention, then the original refusal, revision and exact-draft
assertions. Natural scheduling delay counts toward the controlled delay; the
five-second entry and ten-second completion waits and production clocks remain.

`WorkspaceSnapshotTests` covers #96 through two independent real SQLite
workflow/view-model stores and controlled copying of actual `.oesnapshot`
artifacts. It observes complete logical publication/fresh identity join, selected
Person/query preservation, private dormant Team labels and derived owner paths,
current/retained decoded photos, accepted Import replay and complete frozen
capture provenance/note versions/review. Hash-valid missing-resource delivery,
truncation, incompatible envelopes, bad schema/ancestry/identity and missing
accepted evidence retain the last valid local state with explicit errors.
Actual local writer locks and filesystem staging observations admit Preferred-name,
profile and note drafts during validation; adoption must refuse them without
losing writing. An actual publication-boundary hold allows another local commit
and proves that publication of the older snapshot cannot acknowledge it.
Reviewed partial/photo Imports use that same ancestry/commit proof, including
accepted later replay after current photo clearing and full two-store frozen
history/resources. An Import accepted during held export must remain separately
unpublished until its own complete revision is exported.
Both note scopes also hold the actual successful SaveNoteDraft return, retain a
newer generation, independently publish that committed revision and deliver its
real child. The non-base admission lease must prevent adoption through that VM
handoff even when core saving is complete. After clean admission/seal and actual
transaction writes, the existing observer waits at `snapshot.adopt-commit`
**before** invoking SQLite Commit; it is not an engine blocked by a reader.
Explicit release permits that same operation's real Commit, and the fixture's
failure/expiry state cannot stand in for a live phase. Browsing and later profile draft
admission must return while the same commit is still held, and installation
must preserve that later draft. Both note scopes additionally retain their exact
owner/writing/immutable base after that seal, then commit/reopen and publish a
valid child which the first store must accept. A failed/timed-out commit cannot
satisfy this structural nonblocking proof.
The joint #95 cases create a real committed-but-lost note return in both scopes,
with and without newer generations. The observer gates the actual public reader
at `local-sqlite-read-snapshot`, after its committed identity/revision read under
the explicit deferred transaction, while reconciliation reaches its real core
draft acknowledgment. This is a known-held snapshot, not an outer phase or
`BEGIN EXCLUSIVE` assumed to exclude WAL readers. Browsing must return before
that same identified read is released and disposed; a read
failure or merely pending task is not sufficient. Committed-ack removal must
release adoption admission, whereas newer writing must survive, retry/reopen and
refuse a truly divergent child. Explicit buffer discard cannot erase an unknown
outcome or authorize adoption. A published Person save held at its real return
uses an unadvanced injected request clock to isolate the pre-timeout lifetime,
not manufacture a timeout or claim latency. A real rejected SQLite adoption
Commit must retain the old root and enter actual local recovery before safe retry.
Recovery also invalidates only an already-ended save worker's epoch before
clearing its paused state. The queued-request regression holds that exact worker's
public completion notification (not a timer callback), then requires the explicit
recovered retry to enter while the old notification is still held. A stale worker
cannot veto the new worker or silently resume queued writing after reconciliation.
The first-edit cadence, actual active transaction and oldest-request clocks are
unchanged.
Interruption before/after real immutable publication reopens and retries without
replaying edits; duplicates/reordering cannot roll back; divergence preserves
complete versions and pauses editing across restart. No private-table assertions
or fake hosted provider are used.

## Compiled and hosted incoming-adoption evidence

Layer 3 `OrgExplorer.Desktop.Tests` (`ImportReviewAndSyncTests`,
`QuietSaveStatusTests`, `WorkspaceExitTests`) drives compiled Settings
folder/Join/Sync now controls against real `.oesnapshot` artifacts, observing
clean incoming continuation, retained selected Person, and held
`snapshot.adopt-commit` draft preservation without showing a window or creating
a native HWND. `WorkspaceSnapshotTests` (`OrgExplorer.Persistence.Tests`) owns
the full two-store SQLite publication, adoption, held-commit, and divergence
matrix with `FakeTimeProvider` and `SnapshotAdoptionCommitControl`. Hosted
`smoke-notes-search-and-refresh` verifies live second-store snapshot publication
and peer adoption (including green photo cache-busting) in the normal WPF
executable, while `scale-verification.yml` (`scale-mutation-save-prefix` and
`scale-mutation-delivery-tail`) verifies 10,000-Person held-export writing,
public `.oesnapshot` Join, and external delivery on hosted 1920 x 1080 runners.

## Periodic/manual cycles and unknown-outcome refusal

The #98 cases extend the same public real-storage/view-model seam with a
controlled `TimeProvider`: fixed 60-second checks during repeated edits, shared
manual/periodic export, both owner-note scopes committing/reopening within the
existing bounded publication window while actual immutable publication is held,
older-export/latest-revision truth, corrupt delivery, unavailable folders, lost
synchronization returns and reopening pending publication without replay.
Periodic delivery also refuses unacknowledged newer note generations and actual
unknown outcomes after buffer discard. The held accepted-return case advances
only the scheduling clock while its request timestamp stays unadvanced,
preserving its pre-timeout lifetime.
An already-admitted timer/manual cycle also encounters an actual later lost
committed note return: refused recovery, independent profile/field Cancel and a
held unrelated successful return cannot release the unknown-outcome lease, even
after the note buffer is discarded. Actual successful reconciliation then permits
the delivered child; neither path replays the note.
The periodic/manual coalescing case uses the existing ten-second publication
hold/observation bound, not an additional one-second deadline for each Flush.
It independently reopens the exact latest owner writing before release and
requires the original publisher callback to remain active. Its elapsed local
commit observations are diagnostic; the ordinary and rich background-export
native percentile targets remain unchanged.
Busy-periodic regressions hold the real snapshot publisher in both note scopes,
commit newer owner writing independently, and require the original manual
request to finish after one actual synchronization pass. Its older publication
cannot acknowledge the newer head. The original next 60-second tick still
publishes and independently delivers that writing without an inactivity reset.
Separate explicit-during-active cases retain the needed second pass even when
a later busy periodic tick arrives; real reopen/Join verifies the exact newer
owner/note data. Only the timer callback coalesces busy ticks: explicit requests
keep their existing follow-up flag and no concurrent worker is introduced.
The full-rich compiled 20-second publication predicate reproduces the duplicate
pass failure path when an ordinary periodic tick arrives during manual
publication. Eliminating that demonstrated path is not attribution of the
historical native E9 Publishing-text timeout or complete hosted acceptance.
The combined #97/#98 case admits an exact-version choice while clean, then waits
at the real isolated candidate's `snapshot.validate-commit` observer phase after
its writes and **before** SQLite Commit invocation. Both note scopes
commit locally and lose their real return while that same validation remains
held; explicit buffer discard cannot authorize installation or replace the newly
committed child. Reconciliation and a fresh review allow deliberate selection;
the complete local child, note and photo remain recoverable afterwards.
This is a combined stale-authorization/Unknown refusal proof, not an isolated
causal proof of the fault lease: the later commit independently invalidates the
shown review. The admitted timer/manual cases above isolate that lease.
`snapshot.validate-write` controls preparation and `snapshot.validate-commit`
holds/releases that real candidate transaction; neither substitutes a pending
task or a WAL reader lock for the phase. The original owner/generation/error/
revision and cleanup assertions remain. Their bounded fixture hold is not a
claim about an engine busy-wait duration, and no transaction timeout changes.
The invisible compiled snapshot selection additionally observes automatic
publication/status, writable exact owner notes and Person switches during a real
export, later publication and selected-Person incoming refresh. It never shows a
window or creates its native handle.
It prepares a real selectable whole-version review before held automatic export
and requires Sync now and all Review/Continue/Delete readiness to be disabled
during that export. Automatic proof precedes the retained deliberate-choice proof;
neither proof or native tail substitutes for the other.

Clean incoming-version portions of `smoke-notes-search-and-refresh`
request actual Sync now instead of expecting a retired immediate file watcher
inside a twenty-second observation. The compiled regression separately proves
no automatic check at synchronization-clock second 59, adoption at 60, and
immediate manual reception of the next complete version under
`FakeTimeProvider`.

## Toolbar synchronization status indicator and divergence ownership (#236)

`WorkspaceSnapshotTests` verifies observable `WorkspaceViewModel.SynchronizationTrigger`
(`None`, `Automatic`, `Explicit`) under `FakeTimeProvider`, including immediate
promotion when an explicit `SynchronizeAsync()` joins an in-flight automatic check,
idle already-published automatic checks remaining in `Checking` rather than
spuriously entering `Publishing`, and `ChooseWorkspaceVersion` resetting
`Synchronization.Phase` to `Idle`.

Layer 3 `OrgExplorer.Desktop.Tests` (`QuietSaveStatusTests`,
`UnifiedInfobarNoticesTests`, `ContextualInfobarTests`,
`MainWindowStructureAndBindingsTests`) verifies the adjacent 20x20
non-interactive `WorkspaceSaveStatus` and `WorkspaceSyncStatus` controls at
wide (1100x900) and compact (700x500) layouts without a native window: all six
Synchronization states (`Published`, `WaitingToPublish` including pending Join,
`Syncing`, `NotConfigured` including failed Configure/Join with `Folder` null,
`Warning`, and `Blank` for no, unavailable, or unsupported Workspace), exact
hover tooltips and accessible `Name`/`ItemStatus`/`HelpText`, `FakeTimeProvider`
1-second grace suppression on automatic idle `Checking` versus immediate
spinning for `Publishing`, `Adopting`, manual `Sync now`, and
`Configure`/`Join`, explicit draft independence (Local save blanks only),
problem-only infobar admission, and divergence warning ownership on
`WorkspaceSyncStatus` (keeping `WorkspaceSaveStatus` healthy when locally
healthy while the non-dismissible amber infobar retains `Review versions`). The
hosted `smoke-profile-and-pixels`, `smoke-notes-search-and-refresh`,
`smoke-lifecycle-and-updates`, and `smoke-responsive-layout` journeys verify
rendered toolbar chrome on hosted Windows.

## Held publisher lifetime and owned-host cleanup

`scale-mutation-save-prefix` (`scale-verification.yml`) runs the controlled
actual-WPF held-export host at 10,000-Person scale (controlling only the 60 s
synchronization clock and snapshot export hold) to prove native controls stay
writable and navigable while publication is held, independent reopen confirms
newer owner writing before release, and older completion leaves the newer head
unpublished until a subsequent cycle. Its held publisher callback signals entry
and completion in `finally` (never reset) under `SCALE_DEADLINE_AT` and the
25-minute `ui-scale-prefix` job watchdog. `AutomaticHostLifecycleTests`
(`OrgExplorer.Core.Tests`, `[Collection("RealOsProcessAndFilesystem")]`) covers
owned-child termination, sidecar/cleanup failure attribution, and primary
exception preservation without launching WPF.

## Deliberate whole-version choice and retained recovery data

The #97 cases extend the same two-store public workflow/view-model seam in
`WorkspaceSnapshotTests` with deliberate complete-version selection, exact
review/new-arrival refusal, publication of a new resolution revision, and later
recovery of either retained version. Recovery after ordinary rotation preserves
independently decoded photos, accepted Import replay, complete frozen note
versions/provenance, and Profile changes. Both note scopes hold a real
successful save return, with newer writing and optionally a lost
acknowledgment: choosing a whole Workspace must not bypass that VM-owned
admission lifetime or unknown outcome. This structural handoff uses
`FakeTimeProvider`, not a wall-clock save SLA. Separate both-scope real-store
cases advance `FakeTimeProvider` to exactly three seconds at the same held
successful return and require truthful paused-input refusal, not admission or
silent loss of writing. A real incoming-file lock after the actual selection
Commit proves failed arrival validation leaves the committed state browseable
but read-only across reopen. Routine current/previous rotation preserves
unknown files and provider-named snapshot copies; explicit fresh recovery
deletion cannot erase the current version or unresolved conflicts.

Layer 3 `OrgExplorer.Desktop.Tests` (`ContextualInfobarTests`,
`QuietSaveStatusTests`, and `WorkspaceExitTests`) drives the actual compiled
Settings divergence Review/Continue controls (`ReviewWorkspaceVersionsButton`,
`WorkspaceVersionChoices`, and `ChooseWorkspaceVersionButton`) with no default
choice, verifies toolbar divergence ownership (`WorkspaceSyncStatus` Warning
while `WorkspaceSaveStatus` stays healthy and the non-dismissible infobar keeps
`NoticeReviewVersions`), and asserts divergence exit-risk copy without showing
or creating a native window.
