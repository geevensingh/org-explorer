# Opening, restoring and exiting a Workspace

[Return to Testing](../testing.md).

Open this reference when changing Create/Open, compatibility, startup preferences, Settings feedback, normal close or Exit anyway.

For real local Commit, reader locks and unknown outcomes, read [storage and recovery](workspace-storage-recovery.md). For publication, adoption or divergent versions, read [synchronization](workspace-synchronization.md). For safe updater handoff, read [application updates](application-updates.md). For retained writing, read [Person profiles](person-profiles.md) and [note writing](note-writing.md).

## Dedicated opening gate (#171)

`WorkspaceOpeningTests` observes real Create/Open through `IApplicationWorkflow`
and `WorkspaceViewModel`, including actual completed stages, terminal results,
overlap rejection, remembered preferences and draft guards. Its held actual
SQLite reader proves unfinished reading cannot become completed progress.
The framework `TimeProvider` controls the presentation immediately below, at
and above ten seconds without wall-clock sleeps. `WalWorkspaceTests` retains
the genuine WAL-refusal matrix and additionally requires read-only browsing
to reach the same Ready result.

The invisible `--verify-workspace-opening` contract loads the actual BAML,
replays normal Loaded startup with a held real read, and checks first-run
Settings, initial automatic-reopen gating, current/completed progress outside
collapsed Details, the exact elapsed threshold, diagnostic Copy, logical focus,
manual reopen, chooser cancellation and explicit failure. It is included in
the existing full `--verify-profile-refresh` selection. Remembered-Workspace
compiled picker preparation now settles the actual Loaded lifecycle before
entering Settings; it does not set view state to bypass the gate.
These isolated fixtures disable startup update checks before replaying Loaded.
The first-run gesture contract explicitly closes the initially visible Settings
before testing its deliberate reopening and focus destination. The compiled
retained-note picker contract requires Explorer itself to be visible after a
rejected switch, not just unchanged text on collapsed controls.

The existing hosted `compatibility-settings` journey also requires first-run
Settings and a representative native opening host using the same compiled
MainWindow and real SQLite workflow. It holds the actual read while checking
the first rendered frame, pointer/keyboard exclusion, Details/Copy, focus and
normal restored browsing. First-frame JSON and named opening captures are
hosted evidence only; invisible success does not attest to them. Scenario
selections, ordinary fixtures and whole-execution budgets are unchanged.
`OpeningWindowDiscoveryTests` replays the failed hosted opening window's captured
control IDs through the real runner readiness predicate. Only the held-opening
host opts into loading-window discovery; ordinary callers still require Settings
chrome before interacting with Explorer.

This first unmerged slice intentionally has no Cancel control. Cooperative
cancellation and full Settings recovery remain later slices of #170, not
capabilities claimed by these checks.

### Temporary forensic focus collection (DEBUG-171-focus)

This fixture-only collection is for one coordinator-inspected hosted run against
the preserved failing functional source base
`d104c6bc3d2149f871c17a8f8833d2c02de046e3`, not newer main or shipping acceptance.
It investigates the Search `HasKeyboardFocus` timeout in hosted run
[46203586218, attempt 1](https://github.com/geevensingh/org-explorer/actions/runs/46203586218).
Preparation does not authorize push, dispatch, integration merge or local native
execution. The coordinator selects the exact diagnostic revision and dispatches
the existing `compatibility-settings` scenario once; all original assertions,
selections, the 20-second focus wait and whole-lane safety budgets remain intact.

The original native predicate executes once per existing poll and retains its
exceptions. Additional fresh Search enabled/focusable/offscreen/bounds reads are
diagnostic only. The owned fixture observes public WPF activation, logical and
keyboard focus, opening visibility and existing phase boundaries without another
focus/activation/input action or synchronous cross-thread WPF query per poll.
Subjects are only Search, Copy, other-owned or outside; no unrelated names,
Person/note content, exception messages or diagnostic paths are retained.

Each producer stores at most 256 samples and explicit overflow/fault counts.
The single owned WPF publisher uses immutable 2,048-byte slots in a
526,400-byte shared-section view; OS mapping alignment is not payload capacity.
No capture lock spans provider reads, WPF work, hashing, transport or output.
Producers record QPC frequency/timestamps, UTC anchors, thread/process identity,
hash duration, predicate/additional-read/recording costs, transport probe costs
and outcome reader/output costs. Probe costs are inclusive (nested measurements
overlap) and exclude final measurement-publication bookkeeping; do not add these
overlapping clocks or deduct any cost from functional deadlines.

The parent begins an asynchronous owned-child stderr drain at launch. Its fixed
128-character read buffer and 2,048-character terminal-line buffer retain only a
validated `DEBUG-171-focus-terminal` record; other/raw/private, oversized,
duplicate or malformed output is counted, not forwarded. Child terminal output
is attempted once **after** all collector mapped resources are disposed, and
includes sanitized late fault/overflow counters and the full producer binding.
The owned fixture uses diagnostic exit code 171 if this terminal write fails,
even after delivering a full line; this is collection evidence, not a replacement
for the parent's original functional verdict. Original nonzero app exits remain.

After the original release/stop/close operations, the parent reads one mapped
prefix and performs its original disposal; it adds no poll, retry, stream wait
or extended deadline. Final emission snapshots the terminal observer after
collector disposal. Schema-2 completeness requires observed EOF, an actual owned
child exit code zero and matching terminal/prefix producer bindings. Unavailable,
pending, faulted, unpublished, nonzero-exit or discarded output stays incomplete;
forced termination or a reader not yet finished within original cleanup can
therefore leave a useful trace explicitly incomplete. Reader elapsed ticks
include asynchronous pipe waiting; parsing ticks are separate observation cost.

The parent attempts one `*-DEBUG-171-focus.json` result beside the existing
scenario diagnostics, never in product output. Require that JSON **and**
its `DEBUG-171-focus` emission confirmation with matching functional verdict;
missing confirmation or any later output/disposal fault makes collection
incomplete. Inspect its actual `GITHUB_SHA`, run/attempt, owned fixture identity
and matching parent/loaded-product-assembly SHA-256 binding against the dispatched
candidate. Source-base preservation does not imply bitwise-identical builds.
Samples and bindings require explicit schema clock/thread/provenance fields;
zero/invalid timestamps or thread IDs and missing/invalid enum or provenance
fields are rejected.
Substantive parent polls require native Search properties or the original
provider/read fault, and substantive fixture observations require a non-phase
WPF signal with activation/visibility/logical/keyboard/source state. Phase-only
or partial/null state without a fault is not complete evidence.
Missing/mismatched provenance, absent focus/fixture observations, overflow,
diagnostic faults, malformed transport or a detected in-flight/raced read are incomplete,
not passing capture. The original functional verdict is independent.

The trace is non-atomic and perturbing; a stable prefix does not prove a stable
UI, complete event history after the outcome read, or a focus failure's cause.
Non-UI recorder/transport contracts and compilation do not reproduce native
focus or waive earlier compiled-save/storage/reading failures. Remove all
three collector sources, their core source links/tests, this protocol and native
instrumentation before shipping acceptance or final repair handoff.

## Create/Open and current-format compatibility

`SqliteWorkspaceTests` observes the normal shipping path through the same real-storage
`IApplicationWorkflow` / `WorkspaceViewModel` seams. It covers ordinary Create/Open,
reviewed People-only Import, all supplied attributes, exact accepted evidence and
replay, startup reopening, stale review, actual file-access failure, unavailable
or corrupt local storage, explicit unsupported actions and preservation of an
existing retired Workspace. It does not inspect private tables as a business seam or substitute an
in-memory success. The existing `compatibility-settings` hosted journey also
creates the app-managed local format without an opt-in, previews/applies, browses rendered Person facts and reporting
navigation, closes and reopens the same population, and checks the old Workspace
bytes. All prior scenario steps remain.
Compiling this journey or passing filesystem cases does not establish hosted
WPF interaction evidence or any 10,000-Person responsiveness claim.
The existing invisible `--verify-profile-refresh` contract also drives the
compiled ordinary Open Workspace and SQLite Create actions, requiring both to
return from Settings to the browsing/start view. It then invokes normal Settings
Import and previews real initial People without accepting them before Apply.
It never sets presentation state to bypass navigation or shows a native window.
This guards the hosted helper's required starting view; the unchanged hosted
journey still establishes actual create/import/browse/close/reopen interaction.

## Startup preferences and exact remembered destinations

`WorkspaceStartupTests` uses app-local `WorkspaceSettings` and the real
workflow/view-model with isolated folders. It covers first run, preference/app
reopen, missing-folder noncreation and Retry, locked/invalid Workspace rejection,
alternate-folder recovery, intentional manual creation, failed attempts retaining
the previous default, and visible corrupt/unwritable preference errors. These
cases also prove that both manual and existing-only settings opens retain a
dirty profile, independent quick changes, saved bytes and the successful
preference until an explicit leave decision. These are filesystem/settings
assertions, not WPF evidence or a second profile-mode policy.

Exact startup view uses the same observable People/owned-note state and real
settings/files in `WorkspaceStartupTests`. Cases close/reopen secondary Person
and owned Team notes by GUID after rename, retain Read mode and ongoing choices,
preserve same-Person Team selection and interleaved per-Workspace percentages,
and resolve inherited/frozen note ownership without substituting current writing.
Unavailable/archived Persons/notes, failed Workspace validation and missing
folders preserve preferences and writing. Corrupt/unsupported/invalid preferences
and locked publication are explicit; a failed view write retains valid in-session
reading without creating a designation. Settings-driven existing-only reopen
cannot replace retained independent drafts or enable unsafe close/restart.

Opening and accepted-Import selection cases use the real WorkspaceViewModel
People-navigation seam. Independent graphs cover current Direct-report
eligibility, cross-branch depth, displayed Preferred-name/email ties, input-order
independence, both fallback levels, current/Archived selection precedence and
non-activating search with Import retained. Real-folder startup cases independently
compare preference and Workspace bytes, exact secondary notes, unavailable-Person
recovery and failed-reopen clearing. A valid remembered Person with an unavailable
exact owned, inherited or frozen note now opens its normal profile with explicit
recovery and neither owned-note default selected. Missing/archived Person and
owned-note cases, unavailable inherited/frozen contexts, deliberate same-Person
reselection and explicit ongoing access retain independent preference/Workspace
byte checks. Exact secondary/owned-Team/inherited/frozen restoration and retained
writing guards remain.
Real-folder accepted Import and local-refresh cases additionally reopen an
all-archived Workspace, then reactivate its remembered Person alongside a higher
qualifying Manager. Both note scopes prove remembered priority, exact secondary
Read restoration or missing-note suppression of both defaults, unchanged
preferences and non-activating search. The Import case also retains its screen;
navigation never creates replacement writing.
Installed reopening expects the fixture's independently remembered Person, rather
than incorrectly requiring the empty first-open destination for a populated reopen.
If isolated app preferences are absent, the populated installer fixture instead
requires its known shallowest current Person, Casey; only the initial empty
creation requires no selection.

## Compiled startup lifecycle and readiness evidence

The exit host's one preparation Open waits for the actual compiled Ready activity
and enabled Open control inside its original bounded preparation observation.
Product Loaded performs asynchronous startup/update recovery even with startup
update checks opted out; a second Loaded handler cannot assume that work has
finished. `--verify-exit-host-startup`, also included in the existing compiled
profile/exit checks, replays both real Loaded handlers without Show or a native
handle. It requires observed pending startup, exactly one subsequent Ready Open,
the real populated/selected Workspace and actual owned process death/reopen.
It does not establish hosted startup/exit acceptance.
Native exit cases retain bounded `*-sqlite-exit-<case>-readiness.json` sidecars
even when window discovery or fixture readiness fails. They record the case,
parent/child stages, actual process exit/code, available child stderr/error and
observation-read failures; unknown live-host outcomes remain explicit. Child
stages are capped at 24 and error text at 8192 characters with paths redacted;
these observations contain no editor bodies or backing-store paths. Diagnostic
write/report failures cannot replace the original case failure.

Startup restore observation likewise accepts an absent/offscreen recovery label
only after the requested folder, Ready activity, current validation and exact
fixture-expected Person selection agree. No selection is expected only when the
fixture explicitly requires it; a different selection or visible recovery error
is not accepted. Its headless replay
covers the collapsed-label hosted failure and rejects wrong-folder, pending and
stale observations without retrying Open. Failed-startup smoke still requires
the actual visible error and enabled Retry/Choose recovery controls.
The exact opened folder is read from the quiet Workspace label's accessibility
description; the full copyable path is display text in Settings. Restore checks
still require the exact folder and live current-data/owner/recovery observations
within the same bounded wait, not just a successful folder-name match.

## Settings, truthful feedback and picker assertion boundaries

Hosted Workspace-path primary-click nonmutation observes the subsequent physical
right-click opening its Copy path menu before reading the sentinel, without invoking
Copy or reseeding the clipboard. That ordered input proves WPF processed the primary
click, rather than sampling early.

The compiled chrome contract keeps folder management and Import inside Settings,
the quiet Workspace name non-interactive, and search outside the People-only view.
Settings occupies the bounded main work area rather than growing above it;
operational feedback and startup recovery stay outside that scrolling view.
It requires one Open Workspace action and a focusable, copyable displayed path,
without a pending-path TextBox or separate Choose action. Healthy reading collapses
the operational notice rather than keeping Ready/validated/saved furniture.
The Window's accessible ItemStatus and HelpText expose the actual existing
workflow activity and operation feedback; the Workspace label's ItemStatus exposes
actual validation/freshness. These are bound to the same detailed status, not
test-only readiness or success flags.
Notice classification uses the workflow's operation error and actual retained
local-save/recovery state, not English success-message lists or maintenance substrings.
Preferred-name cancellation and successful profile/note saves leave healthy
reading quiet. Both note sections collapse routine operation feedback while
exposing that same feedback through their surface's accessible ItemStatus.
Pending/failed drafts remain visible; independent save and preference errors,
unavailable local data, synchronization divergence and committed cleanup remain actionable.
An idle failed operation is summarized once, without an additional generic
pending row or a second copy of its technical rejection. Real in-flight work
and distinct failures still appear. Preferred-name failure keeps a short local
retained-entry message, full diagnostic HelpText and a keyboard-accessible
Details disclosure inside the same popup; reading Details does not require
an outside click. The compiled check activates that real disclosure and retains
the failed input, original saved bytes and unsafe-close state.
Hosted note waits read the real accessible feedback rather than requiring a
permanent success TextBlock. Discard checks the restored saved reading and bytes.

It also drives the actual Settings button through the WPF dispatcher and checks
logical focus on Open Workspace, including closure before a queued focus request.
The focus request waits behind layout and the current input event; the unchanged
hosted Space-key/`HasKeyboardFocus` assertion remains the physical-focus proof.
The existing internal application-construction seam substitutes only the external
folder-picker result in invisible checks. Accept/cancel, rejected invalid delivery,
retained note writing, startup-preference bytes and explicit Import-path Enter
preview all run through the actual compiled handlers and real file-backed workflow.
This does not establish native picker discovery, input, selection or cancellation.
The ordinary profile and Person-note journeys use the actual native dialog once,
with explicit selectable-folder setup, exact accepted/cancelled outcomes and
unchanged preference/writing assertions. Installed, responsive and scale callers
use that same visible picker, never a hidden direct-path adapter.

Quiet status is read through the real accessible properties above, without
expanding Details as a hidden prerequisite. Retry observation subscribes to the
same actual activity on the Window, preserving saving-to-Pending completion.

## Normal close, Cancel and informed Exit anyway

The #99 close cases use that same real-storage workflow/observable view-model
seam: both note scopes commit/reopen current writing during an older held
publication, and close readiness requires the latest actual published revision.
Cancel preserves unsubmitted profile/Preferred-name drafts, selection, exact
stalled owner writing and the original local fault without waiting for the
admitted transaction/export. Missing folders and failed exports remain distinct
from local loss; a fresh close retries publication without mutation replay.
The existing exit-publication read observer also holds that actual provider read
while the same public Workspace saves and independently reopens newer note
writing. The old publication cannot acknowledge the new head. The blocked-folder
cases count calls at the public workflow proxy and require no repeated expensive
exit verification while publication is already known to be unavailable.
The invisible compiled `--verify-exit` check (also in the existing required
`--verify-profile-refresh` command) drives the real BAML close/Cancel controls,
repeated/canceled intents, newer writing and late exports. Nine owned non-UI
child processes invoke the compiled Exit anyway action with unconfigured/failed/
hung publication, pending/stalled precommit writes, postcommit lost acknowledgment,
failed local saving, an active explicit profile Save and real divergence.
The existing pending-save case also holds a real same-process public SQLite
reader at its known-held snapshot point; actual Exit anyway must terminate both
it and the admitted writer without waiting for either disposal.
It requires actual process death without returning through secondary Closed/
disposal guards, then independently reopens and reconciles committed versus
incomplete data, retained conflict versions and unpublished work. This never
shows a window, creates a native handle or substitutes a success flag for exit.
The existing ephemeral signed/effects `--verify-update-yield` command also requires
an owned process to terminate through Exit anyway while the real signed update
command waits at its safe point behind an admitted, held SQLite transaction.
Its ordinary safe-drain and unsubmitted-Preferred-name refusal proofs remain.

The existing hosted `compatibility-settings` journey adds the native counterpart
using those actual compiled WPF processes and real SQLite/snapshot artifacts.
It observes visible enabled exit choices, exact Cancel/owner writing and Person
browsing, then actual Exit anyway process death for the complete matrix.
A separate native signed-update case requires the same forced termination
without changing the updater's preexisting safe-point/edit-disable contract.
A separate held-export journey cancels normal close, enters newer native note
writing, independently reopens it before releasing the old export, requires the
canceled process to remain open/unpublished, then requests normal close once and
requires latest publication plus normal process death. Its candidate/run/attempt/
product-hash-bound `*-sqlite-exit-lifecycle.json` and named `sqlite-exit-*` captures
are hosted-only evidence. The normal creation/reopen fixture explicitly
chooses the saved-but-unpublished exit risk before folder configuration; it still
requires all local writing to finish first. Existing rejected-close journeys now
Cancel the decision before their original retry, preserving drafts/bytes and
profile navigation Save/Discard/Stay without leaving a latent close intent.
No scenario, sample, previous assertion scope, lane budget or latency target is
removed or extended. Local compiled/process success is not hosted UI acceptance.
The existing invisible Configure/Sync contract also queues both Configure and
Join at the public workflow boundary, replaces the Workspace through actual
compiled Open controls, and requires rejection without configuring the new
Workspace or creating the captured folder. The Manager-choice and independent
note-leave contracts pump through actual `Closed`; its normal handler owns model
disposal, so a canceled close cannot be reported as completed cleanup.
The compiled close contract also holds accepted folder configuration at that
queue boundary. Cached publication cannot close the window before the operation
finishes and its resulting folder is published; Exit anyway still bypasses waits.
Waiting for window-level update/configuration/version work does not repeatedly
read or hash its already published snapshot.

## Exact publication preconditions and normal cleanup close

Fixtures expecting ordinary process exit first establish its real publication
precondition through the existing Settings Configure/Sync controls and an
independently reopened exact local/published revision. Opening Settings for this
preparation must preserve an underlying Import view and its selected owner.
Publication/close preparation preserves an already configured transport by
default; the smoke sibling folder is only for an unconfigured Workspace.
Strict normal-close preparation additionally rejects a changed configured
folder, not just a changed head. Its two-store compiled close/reopen replay
performs both normal closes on the original incoming folder and observes a
delivered continuation entering/completing the actual adoption Commit phase.
The rich normal-note phase publishes to its existing isolated transport after
the unchanged latency samples and before its original 10-second close check;
the publication stage still counts toward the whole suite budget. A pending
publication is not a missing-folder error, and neither permits substituting
Exit anyway or bypassing the normal close guard. The compiled
Rich normal-close preparation avoids a redundant Sync now only when a fresh
independent Open confirms the exact current revision is published in the intended
folder, no unpublished changes remain, and safe close is available. Otherwise
the original synchronization and 20-second observation remain. The existing
before/after identity, revision, publication and configured-folder checks are
unchanged; general incoming synchronization is never skipped by this helper.
The compiled close-preparation contract covers both already-published nonmutation
and a genuinely newer unpublished revision that still synchronizes exactly once. The compiled
`--verify-normal-close-publication-preparation` regression drives
actual Configure/Sync, a genuinely
newer Import and normal Closed with an independent complete-snapshot receiver.
It remains in the full compiled selection. The complete later rich background
export and profile phases and all original hosted exit cases remain required.
After verifying and capturing the latest rich publication in Settings, the
driver returns to browsing before the unchanged note-idle/normal-close checks.
Those checks require the actual browsing note surfaces, not a Settings-only
automation subtree. Neither local-idle criteria nor normal exit is bypassed.

The compiled local-recovery fixture uses a separate synchronization scheduling
clock, releases and joins its own admitted local save, then publishes through
the shared real lifecycle and waits for actual normal Closed before returning.
`--verify-local-recovery-cleanup` and the full selection reject a leftover logical
window/exit intent. A bare Close on an unpublished fixture is not cleanup: normal
exit correctly remains pending and can keep reading its local head during
directory removal. Production timer/disposal and forced nonjoining exit semantics
are unchanged; actual save-request and three-second clocks remain real.
The close-publication selector drives actual Closing/Closed and decision/Cancel
controls. Fresh exact published heads avoid candidate-validation/export replay;
real sibling-advanced heads reload and publish, with independent joined-data
checks. Unavailable publication and persisted known divergence remain vetoed,
without clearing retained bytes or review authorization. The existing older
export/newer writing/repeated/canceled-intent compiled regression remains.
Public real-store tests additionally cover changed receipt bytes, locked/corrupt
artifacts, unavailable local storage and an actual pre-Commit sibling transaction
whose unresolved receipt must refuse cached Ready until explicit recovery.
