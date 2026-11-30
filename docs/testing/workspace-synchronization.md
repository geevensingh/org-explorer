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
published revisions instead. `--verify-incoming-smoke-publication` drives that
same helper through actual compiled Sync controls and two real stores, verifies
new incoming profile/note data and matching current/published revisions, and
separately requires close-only preparation to reject an unexpectedly advanced
head without losing the adopted version. It is also in the full compiled selection.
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

The existing invisible `--verify-profile-refresh` selection also drives compiled
Settings folder/Join/Sync now against those actual artifacts and observes a clean
incoming continuation while preserving the selected Person. It never shows a
window or creates its native handle. The existing hosted `compatibility-settings`
tail adds native folder configuration, truthful publication/provider status,
fresh second-local-store joining and visible incoming adoption, without a new
scenario or a deadline/assertion change. `*-sqlite-snapshots.json` binds source
revision/run/attempt/product hash, process, independent stores, Workspace/version
IDs, actual artifact hashes and exact photo/Team/history evidence. Captures are
`sqlite-sync-folder-published`, `sqlite-sync-joined-person-history`,
`sqlite-sync-normal-incoming-continuation`, `sqlite-sync-held-adoption-draft` and
`sqlite-sync-incoming-continuation`, with the shared actual-pixel metadata.
Normal-EXE fresh Join and an unpaused incoming continuation remain native checks.
Only the forced held-adoption segment relaunches at an independently verified
clean setup seam into a controlled actual-WPF host, using the identified production
Desktop DLL/MainWindow and normal FileBacked/WAL/FULL store. It uses no production
startup flag or replacement save path. Saved Workspace/revision/Person/exact-note
preferences, empty query and actual size must survive; no intent is implicitly
saved, discarded or recreated to make the seam clean. The normal EXE resumes
before the original conflict/restoration tail.
The existing observer gates the real admitted `snapshot.adopt-commit` operation
after its transaction/seal, **before** invoking SQLite Commit. It is not an
engine waiting behind an external reader. The same unique operation and live
phase are required through native post-seal input, selection and capture, then
explicit release and actual Commit completion. The exact owner
draft must survive success before its explicit Cancel exposes the new committed
reading. `heldAdoption` records the real phase/action timestamps and boundaries;
no busy-time extension or new latency claim is used.
The native driver prepares only actual control/pattern references before starting
Sync now. It does not cache ready values: post-request adoption phase and disabled
Sync now are observed first. Its one Edit-profile request follows that admission;
the editable provider is discovered only after the real editor opens. A clean
pre-request session is not the post-seal draft being proved and must not stand in
for it. Editor discovery and all later actions remain inside the same unchanged
one-second held-Commit horizon. Before the one input, fresh exact Avery identity and
heading must both be visible with finite positive bounds; JobTitle must be enabled,
onscreen, finite positive size and expose a supported writable ValuePattern with
actual `IsReadOnly=false`. Fresh post-input owner/heading/editor/value observations
must agree before the one selection. The destination then requires fresh exact
Morgan identity/heading with visible positive bounds, not visibility of Avery's
now-hidden editor. These are bounded element-cache observations. A fixed-size
same-host named mapping transfers only primitive phase/identity/clock fields.
Two bounded slots keep the last complete record readable while its successor
is assembled; publication changes the committed sequence only after the full
payload. Missing/faulted/incomplete state cannot pass.
`--verify-snapshot-adoption` is a narrow invisible compiled replay of this driver;
its fixed 1.2-second preparation delay precedes admission. The controlled hold
retains the original one-second observation horizon, explicitly as a fixture
maximum rather than an engine busy-time guarantee. Delaying the actual action
by 1.2 seconds must reject the expired/ended phase even when the real WAL adoption
has successfully completed; neither late success nor failure proves a held phase.
`*-sqlite-held-adoption-observation.json` is written on success or failure, even
when the later main snapshot marker is absent. It binds candidate/run/attempt,
separate controlled-host EXE/PID and production DLL hashes, raw Stopwatch
timestamps/frequency, bounded preparation/request/observation/capture/release
milestones, unique actual operation/lifetime, attempted input/selection counts
and non-atomic window feedback before host cleanup. The controlled host is never
labelled normal EXE. Preparation time is not subtracted from any acceptance
clock. An observation `Passed` proves only this held interval; the existing later
commit, immutable draft/base, data/revision, original-Workspace restoration, close
and complete scenario results remain independently required.
`--verify-rich-host-restoration` independently replays **both** actual factories:
the rich automatic factory with its injected clock, and the held-adoption factory.
Each raises actual Loaded, waits for current/Ready/enabled Open, restores exact
remembered Read note/Person and reaches normal Closed without Show/Hwnd.
Advancing the rich factory's real supplied 60-second clock must reach an actual
periodic snapshot-local-read, so the two-argument held factory cannot satisfy
that contract accidentally. The held factory additionally executes its Ready/
remembered-view/normal-close path in an owned no-window child. This is startup/
IPC evidence, not the hosted native segment.
`nativeUsability` retains accepted before-input, after-input and destination
readbacks plus the last actual person/editor frames when a predicate rejects.
Unavailable/nonfinite bounds remain invalid (named floating values are serialized
as diagnostic strings rather than normalized into usable rectangles).
`SnapshotNativeUsabilityTests` rejects recorded enabled/correct-text observations
which are offscreen, zero-sized, read-only or lack a ValuePattern, and incorrect/
hidden/zero-sized identities or headings. These helper cases are not native UI
evidence. The actual artifact serializer is also exercised with NaN, Infinity and
negative Infinity frames, retaining those invalid named values and the original
failure type/message in valid JSON. The invisible compiled replay keeps its real control/draft/base checks
without manufacturing native IsOffscreen, focus or provider geometry.
These are not periodic synchronization, conflict-resolution/retention, redesigned
exit, native latency or 10,000-Person background-export proof.

### Branch-only held-adoption diagnostic protocol

`geevensingh-held-adoption-fixture` carries temporary, **nonaccepting**
instrumentation against integration `3bfff2af66ab289fe79f1bd9c629bc893d93d42c`.
Do not merge this diagnostic source or workflow into integration or `main`.
The original `46376057722/1` Failed/incomplete verdict and the distinct
`46375082362/1` native pass with filesystem failure are unchanged.
After coordinator review/push, the one authorized hosted dispatch selects
`held_adoption_diagnostic=true`, `held_adoption_revision=<reviewed full SHA>`,
and leaves `core_capacity_diagnostic`, `run_scale_verification` and
`run_release_verification` false. Preparation is not dispatch authorization.

The default-off route checks exact input/GitHub/checkout SHA, run/attempt,
diagnostic branch, clean actual source root, hosted Windows and unchanged
product/runner/selection/policy paths before admitting any runner invocation.
It calls the original `Run-CiLane.ps1 desktop -DesktopPartition workspace`
once, in that source root: all four native scenarios, original three subsequent
compiled/publish commands and their existing companion assertions remain
selected. A functional failure still fails and can prevent later companions
from being reached. The original before-setup clock, 900-second execution,
15-minute watchdog, 20-second observers and one-second real adoption hold remain.
Other lanes, optional suites and the accepting aggregate are excluded only for
this explicit diagnostic selection.

Artifact `held-adoption-diagnostic-<run>-<attempt>` retains the untouched original
scenario/execution/log/capture outputs plus `held-adoption-diagnostic.json`.
That separate receipt always has `diagnosticOnly=true`, `complete=false`,
source/run/attempt, actual invocation/root, precheck/admission/return/postcheck
state and the original error. A successful job or functional result is not
candidate acceptance, a reference or a baseline.

The native held segment additionally writes
`*-sqlite-held-adoption-costs-after-held-driver.json` after the original release/
report path. Only if the existing later completion read is reached does a
separate `*-costs-after-existing-completion-read.json` include that read's actual
terminal state. Neither report adds a transport/provider query. Schema 1 binds
expected/actual diagnostic revision, run/attempt, actual harness PID/assembly
hash/framework/runtime, product EXE/DLL hashes and expected producer PID; the
original observation separately identifies the controlled host EXE/PID/hash.
These are identities, not binary-equivalence claims.

Component sidecars are published only after the original held/release/report
path. Each writes exact UTF-8 bytes to a unique same-directory `.stage` file,
durably flushes the real file (`Flush(true)`) and closes it before one no-overwrite
rename to its boundary's authoritative `.json` name. There is no publication
retry or overwrite. Failed/interrupted pre-publication leaves no authoritative
final; an uncommitted stage is retained, is not selected by uploaded `*.json`,
and cannot advertise complete evidence. The two boundary names remain distinct.
The original observation/PNG files and functional outcomes are not republished
or modified. Refused output still records the original diagnostic failure marker.
Real-file contracts read complete success-shaped bytes before forcing an actual
durable-flush failure by closing the handle. An owned non-UI child additionally
holds the real writer immediately before its durable flush: termination leaves
no final, while release permits flush/close and publication. This controls the
pre-flush boundary, not a claim that the OS flush itself is blocked.

`report.costs.records` holds at most 2048 primitive records:
sequence, component ordinal (see `componentNames`), raw start/end Stopwatch
ticks, outcome ordinal (`outcomeNames`) and fault HResult. Each call/predicate/
existing wait is invoked once by its wrapper; nested intervals overlap and
are not additive. Existing fresh provider/pattern requests, post-seal input/
selection, the same full public reopen and disposal, and capture subcalls are
measured without new UIA reads, cached ready values or actions. Screenshot
acquisition, bitmap/frame preparation, File.Create, **combined** PNG encoding/
write via the unchanged `Save(FileStream)`, executable hashing and metadata
write are distinct boundaries. Pure encoding versus individual writes is not
observed. Original capture and both through-capture held guards remain.

At most 256 samples of existing gate reads retain unique operation, producer
PID, actual phase-admission/hold-end/phase-end ticks, phase kind, expiry,
frequency, committed transport sequence, bounded read attempts and corresponding
read-cost sequence (zero for the original later read outside the cost scope).
The deadline is derived from the true admission plus its unchanged one-second
frequency interval, not from driver milestones. Shared-memory layout, producer
wait/publication and reader validation are unchanged. Invalid binding, transport
fault, uncommitted/backward sequence, missing terminal state, unfinished call or
overflow cannot claim `diagnosticsComplete`; loss counters remain explicit.
The top-level flag also requires the original completed-capture milestone;
`report.recordedEvidenceComplete` only describes the closed, bound journal and
terminal transport evidence, not execution of an unattempted native component.
Missing components are unknown, never zero. A missing final report does not
establish at-kill state. Diagnostic output failure emits an explicit marker and
cannot replace a functional result/exception.

Stopwatch calls, delegates, bounded primitive writes and larger post-release
outputs perturb this instrumented run; no latency is subtracted or treated as a
production Commit measurement. Post-run receipt work remains outside the
original runner's reported clock, inside the unchanged job watchdog. Non-UI
`AdoptionCostsTests`, the linked actual adoption driver/transport cases and
`HeldAdoptionDiagnostic.Tests.ps1` check recording/binding/loss, preserved faults,
source admission and unchanged source calls; they are not native equivalence.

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

Clean incoming-version portions of the migrated external-refresh journey
request actual Sync now instead of expecting a retired immediate file watcher
inside a twenty-second observation. The compiled regression separately proves
no automatic check at synchronization-clock second 59, adoption at 60, and
immediate manual reception of the next complete version. Save-request and
three-second clocks remain real; the existing automatic hosted journey remains.
These are focused causal regressions, not hosted/native or rich-scale acceptance.

## Native automatic-publication usability and historical geometry

The existing `compatibility-settings` journey adds an owned hosted process running
the actual compiled MainWindow with real SQLite and `.oesnapshot` artifacts.
Only its public clock and external publication boundary are controlled. No Sync
now action triggers its periodic cycles. Native controls must show actual export
status and remain writable/navigable while that same export is held; independent
reopen proves newer owner writing before release. Older completion must leave it
unpublished until a later tick. Actual delivered continuations update visible
reading without changing the selected owner, and an unavailable folder reports
an error while native writing still commits and later publishes.
The incoming observation waits for the same exact note GUID and writing as
well as the updated Person heading inside its original 20-second observation;
an updated heading alone does not establish that the editor provider is ready.
The invisible continuation also follows the actual Settings round trip and
requires the current attached, enabled editor with the unchanged owner/title/
writing. It does not treat a cached headless Read peer subtree as native proof.
The native automatic tail uses the shared snapshot usability predicate, extended
with complete clipping to the actual scroll viewport and window. Before its one
held-export SetValue, fresh Morgan identity/heading, original Team-note ID/title,
finite-positive visible editor, supported ValuePattern and exactly-false
IsReadOnly must agree. The pattern used for that one input comes from the same
updated-cache element as its accepted frame. Immediate fresh post-input owner,
note GUID/title metadata with valid finite geometry, fully viewport-contained
enabled/nonoffscreen supported explicitly nonreadonly editor and exact value
must agree too. `NoteWritingObserved` permits only the note title to move outside
the scrolling viewport after input; it does not relax owner/editor/lifetime
checks or turn metadata into rendered-reading evidence. Strict `NoteReady`
still requires the full title and body before input and for returned captures.
Avery and Morgan destinations require fresh usable identities/headings; returning
to Morgan intentionally
reveals the same note before fresh value/usability checks and capture.
References and initial reveal setup precede the hold where possible. Each reveal
uses ordinary actual-geometry navigation, at most one centering scroll, followed
by read-only observation; failed readiness never retries input or selection.
No pre-request geometry/value/readiness is reused. Publishing feedback and the
disabled Sync now button must both fit the visible Settings viewport when
observed and captured. Returned note heading/editor must both fit the profile
viewport. Captures bracket fresh accepted frames, not offscreen property reads.

The recorded post-input frame from native run `43940045839/1` is replayed through
both predicates: exact owner/note/new writing and the complete writable body fit
the viewport, while only the title is above it. It must pass AfterInput and fail
strict capture-context readiness. The invisible compiled provider replay uses
actual BAML, SQLite, `IValueProvider.SetValue` and a deliberately planned public
`BringIntoView` during pending feedback. At the matched 416-DIP viewport, feedback
temporarily leaves 328.38 DIPs for a 381.7-DIP title/body group; ordinary editor
visibility settlement moves content about 70.47 DIPs and the offset persists
after durable save. This quantitatively reproduces the captured geometry without
changing product layout or manufacturing native focus/visibility. It does not
identify the unlogged historical native focus/caret event. The correction is
phase-specific harness acceptance, not a storage fix or a new latency target;
native post-input observation never scrolls/focuses to repair failed readiness.

## Held publisher lifetime, artifacts and owned-host cleanup

The actual held publisher callback signals entry and signals completion in its
own finally, including timeout/failure. Completion is never reset, so a later
invocation cannot impersonate the first. Input, post-input, destinations, returned
note and both held captures require that same invocation to remain in flight and
unreleased. The existing 30-second hold, 20-second observation and 900-second lane
budgets are unchanged; no UI time is subtracted. One held input, two selections,
independent durable reopen, old-versus-new publication, outage/local-writing/
retry and actual close checks remain required.
`*-sqlite-automatic-snapshots.json` schema 2 binds candidate/run/attempt, host/product hashes,
process, independent stores, exact revisions/owner/note/writing, raw monotonic
request/continued-editing timestamps, actual artifact hashes and named actual-pixel
captures. It also names `*-sqlite-automatic-native-observation.json` (schema 1),
written on success or failure with accepted/last-rejected native frames, last
actual reveal geometry, bounded action/capture/lifetime observations and the
original failure. Both use the shared diagnostic serializer, preserving NaN and
infinities as named invalid values rather than masking failure or normalizing
geometry into usability. Focused shared-predicate cases reject hidden/clipped/
zero/nonfinite, readonly/unsupported, wrong owner/note/value and ended-operation
observations; they do not manufacture native flags in invisible checks.
The main JSON is still pre-close; the sidecar precedes final process cleanup.
Normal close/process exit, terminal hosted PASS, successful phase completion and
the complete scenario/lane results remain required.
The automatic host owns a scoped output/cleanup lifecycle rather than the shared
desktop StopApplication path. Sidecar output, held-work release and abnormal-exit
diagnostics are attempted independently; diagnostic I/O cannot prevent the owned
PID's termination/wait attempt. Secondary reporting follows termination, with
explicit fallback reporting and structured stage/error attribution on the final
exception. An original body failure is rethrown with its original identity/stack;
without one, any output/cleanup failure still fails the scenario. The automatic
terminal PASS is emitted only after that lifecycle returns successfully.
`AutomaticHostLifecycleTests` uses the existing real non-UI deferred-process
fixture and actual missing-directory writes: successful normal exit plus output
failure cannot pass the scenario; primary plus sidecar/cleanup/reporting failures
must preserve attribution and confirm actual owned-child termination before test
safety cleanup. These are runner/process checks, not visible WPF reproduction.
This controlled owned-host evidence is not normal-EXE latency, provider delivery
or the rich 10,000-Person/background-export proof retained by #100. All previous
assertions/size matrices and all p95 targets remain unchanged. Ordinary desktop
retains900s; high-resolution reading retains upstream2000s and context has
temporary1800s headroom under the
[source-bound CI policy](ci-and-artifacts.md). Compiling the tail is not hosted acceptance.

## Deliberate whole-version choice and retained recovery data

The #97 cases extend the same two-store public workflow/view-model seam with
deliberate complete-version selection, exact review/new-arrival refusal,
publication of a new resolution revision and later recovery of either retained
version. Recovery after ordinary rotation preserves independently decoded photos,
accepted Import replay, complete frozen note versions/provenance and Profile
changes. Both note scopes hold a real successful save return, with newer writing
and optionally a lost acknowledgment: choosing a whole Workspace must not bypass
that VM-owned admission lifetime or unknown outcome. This structural handoff
uses the existing unadvanced public request clock, not a new wall-clock save SLA.
The first normal save return is observed asynchronously within the unchanged
five-second entry bound, including a refused/null return rather than signalling
only success. Failure context records monotonic public call/return observations
and actual workflow/view-model status. Newer writing must be observable immediately
with its same immutable base before synchronization/choice I/O; the exact writing,
owner and accepted-or-unknown base remain asserted after the released handoff.
Separate both-scope real-store cases advance that clock to exactly three seconds
at the same held successful return and require truthful paused-input refusal,
not admission or silent loss of writing. The ten-second held-return bound,
production stall policy and ordinary latency gates are unchanged. A real incoming-file lock
after the actual selection Commit proves failed arrival validation leaves the
committed state browseable but read-only across reopen. Routine current/previous
rotation preserves unknown files and provider-named snapshot copies; explicit
fresh recovery deletion cannot erase the current version or unresolved conflicts.

The existing invisible compiled snapshot selection additionally drives the actual
Settings review/list/Continue controls with no default choice, requiring edit
pause, usable Person selection and retained unchosen data without showing or
creating a native window. The existing hosted `compatibility-settings` journey
keeps every prior assertion/capture and appends native conflict visibility,
disabled edit actions, continued Person browsing and deliberate exact-version
selection, followed by independent full-resource/history reopening.
`*-sqlite-workspace-conflicts.json` binds candidate/run/attempt/product hash,
process, independent stores, presented local/incoming versions, resulting revision
and retained recovery IDs to `sqlite-conflict-visible`,
`sqlite-conflict-browsing-paused`, `sqlite-conflict-deliberate-choice` and
`sqlite-conflict-selected-complete` actual-pixel captures. Compiling or invisibly
replaying that tail is not hosted interaction acceptance, redesigned exit or
rich 10,000-Person/background-export latency evidence. All existing lane budgets,
latency targets, scenario manifests and size/assertion matrices remain unchanged.
