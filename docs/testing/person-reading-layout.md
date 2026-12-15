# Person reading and responsive layout

[Testing index](../testing.md)

Read this for anchored Person reading, responsive People/Person allocation, search-clear restoration, retained-draft geometry and native versus invisible layout evidence.

Related guidance: [Profile/editor assertions](person-profiles.md), [Person search](person-search-navigation.md), [current/frozen note reading](note-reading-context.md), and [required size matrices](required-desktop-scenarios.md#high-resolution-required-scenarios).

## Browsing restoration

The responsive reading journey also hovers the compact People dismissal
backdrop on the hosted desktop. It samples actual uncovered Person pixels
before opening and after the hover, requiring readable content contrast to
survive the dimming; a uniform opaque button-hover fill fails. The backdrop
has its own translucent template, not ordinary button hover/pressed chrome.
The existing viewport, dismissal, focus and full size-matrix checks remain.

Browsing-restoration acceptance compares every originally visible Person's exact
identity and viewport-relative horizontal/vertical position within one rendered
pixel, together with the existing Favorites, expansion and guarded-destination
checks. A larger viewport may expose additional bottom rows; it cannot move or
replace any original row when no intentional pane-width change occurs.
Spec #221 explicitly supersedes horizontal-scroll-dependent restoration:
reporting browsing has no horizontal range, and deliberate divider changes use
the sizing contract rather than requiring unchanged horizontal row positions.
Identity, exact vertical position, expansion, selection and protected navigation
remain required. Scroll percentages and view sizes remain diagnostics,
not proxies for restored content: a horizontal scrollbar disappearing increases
the vertical viewport and changes the percentage even at an unchanged offset.
The owner approved this assertion correction after the hosted #71 captures.
The original 20-second observation budget and full fixture/size matrix remain.
Fixture preparation still makes one end-measurement request and one interior
scroll request, without replaying either. If virtualization remeasures the extent
after that request, a genuinely interior position establishes the recorded row
baseline; an unchanged endpoint still fails. The later exact-row restoration
check, not the requested percentage, proves that browsing was preserved.

## Automatic selection and deferred reveal

Existing hosted profile/reopen, archival and search/responsive journeys observe
the actual profile identity, selected row's rendered text and clickable point
inside the tree viewport, expanded ancestors and deferred reveal after Import
or search. The search/responsive journeys also deliver a cross-branch candidate
while an archived match is highlighted and Import input remains open, then
observe the matching profile and deferred selected row behind offscreen context.
This accepted-refresh fixture does not create an unapplied Preview: that is
protected pending work and must defer snapshot adoption. The existing invisible
automatic-opening selection also drives these actual compiled 700/1100 refresh
paths and a separate reviewed-Import refusal, checking the exact delivered
revision before matching profile/row assertions. Neither path retries, selects
a corrective destination or discards a review to make refresh succeed.
The original Import journey and full responsive matrices remain intact.
The profile fixture places a qualifying Manager behind offscreen
single-report ancestor context. These assertions do not realize, expand or scroll
the expected row themselves. Existing scenario selections, full responsive
matrices and budgets remain; compiled invisible checks are not hosted evidence.
The clickable target is the rendered header text, not an expanded TreeViewItem's
whole-subtree centre. The latter can lie below the viewport while the entire
selected header is visible. The compiled automatic-opening case exercises this
same late-branch layout and actual named/selected header without a native window;
the hosted check remains responsible for screen coordinates and clickable points.
Logical TreeViewItem `IsOffscreen` metadata is not an additional visibility
requirement for its selected header. The shared observation still requires the
actual selected row, an available named header whose own provider is onscreen,
the original viewport geometry and a real in-viewport clickable point.
Missing/unselected rows, missing/offscreen headers and rejected geometry/points
retain the same bounded failure. The compiled case also exercises this selection
and header observation through actual BAML/provider state, not only a fake identity.
The real-folder compiled opening case also replays failed Apply, Import discard,
local reconciliation, accepted re-preview/Apply and Back to People at the ordinary
viewport width. It compares the remembered browse offset with the settled actual
TreeView offset, alongside the exact profile, selected header and expanded ancestor.
BringIntoView requests are asynchronous: the adapter records browsing at context
idle after queued scroll/layout effects, guarded by the accepted request and owner.
It does not issue a second reveal, restore an earlier offset, change any deadline
or bypass active search/Import or retained writing.
Cold virtualization coverage observes the extent at the one actual reveal request
and compares it with the settled real TreeView extent. The adapter first realizes
and expands the path, then defers that original request to guarded context idle
so pending layout/scroll-extent publication can finish before MakeVisible clamps
the offset. It never repairs a clamped request with a second scroll.
The compiled fixture services the staged request and its existing post-scroll
snapshot before asserting exact selected-header geometry and browsing position.
The compiled opening case also changes the workflow-selected owner after the
single actual reveal request but before its queued browsing snapshot. The
accepted-request guard rejects that stale snapshot, retaining the new owner's
browsing; all three phases share current-Workspace, owner and browsing-context
checks. The original header/extent geometry and one-request assertions remain.
After Import, the search journey deliberately resumes compact People and focuses
the unchanged query before its existing highlight/geometry/focus assertions.
It does not assume that clicking Back to People is a query-field focus gesture.
Reading checks retain the successful text observation for both required and
forbidden writing, rather than making an unguarded second UIA lookup after
readiness. Runner cases preserve the same bounded missing/wrong-text failures.

## Responsive reading and retained drafts

The 1920 x 1080 `smoke-responsive-layout` journey (`Desktop smoke (responsive)`)
verifies native adaptive rendering on hosted Windows (700 x 500 compact People
overlay backdrop contrast, collapsed attributed Team-note warning, inline-editor
Tab traversal, 959 vs 960 DIP breakpoint switch, 1920 x 1080 600-DIP prose cap,
Segoe UI text, anchored identity during long scroll, physical/keyboard
`PeopleDivider` drag, narrow photo + initials 144-DIP circle preservation,
resize + process reopen, and native context-menu targeting). Exhaustive
700 x 500 / 959–961 / 1100 x 900 `Measure`/`Arrange` layout, search-restoration,
retained-draft viewport stability, live-name refresh, and splitter-sizing
matrices run in Layer 3 `OrgExplorer.Desktop.Tests`
(`ResponsiveLayoutAndSearchTests` and `ReportingTreePresentationTests`).
Wide browsing setup expands its fixture branch only if needed. Compact setup
only observes the already-restored expanded state: it never reissues Expand or
repairs lost expansion before measuring scroll/search restoration. Runner
regressions replay the observed external provider's redundant-expansion side
effect and require collapsed restored state to fail, not be silently repaired.
Before capturing each 70% browsing baseline, one explicit scroll to the fixture
end measures cold virtualized rows, followed by the single target scroll.
Neither action is retried, and neither occurs after search/clear restoration.
The cold-cache compiled replay first reproduces percentage drift caused by a
changing measured extent, then exercises this same preparation and the exact-row
restoration criterion [in Browsing restoration](#browsing-restoration). Hosted logs retain unmeasured/measured
view sizes, focus and owner, plus the original/failure diagnostics: calibration
must not conceal later extent drift or change the selected Person.
These are harness-action contracts, not a local reproduction of native WPF focus.
Post-resize collapsed-context assertions wait only for read-only UIA discovery
within the existing bounded wait. An expanded section still fails immediately;
the helper never collapses it, and permanently missing sections still fail.
Runner coverage replays the observed missing-then-present context provider.
People-browsing preparation also observes the query value inside the existing
bounded readiness wait before any conditional Clear or overlay-open action.
Its runner replay covers missing-then-present query discovery after Clear,
without repeating either action; a permanently missing query still fails.
The later exact-row restoration assertion and its 20-second bound are unchanged.
The invisible compiled replay additionally drives the 70-Person/long-note
fixture through real tree scrolling with cold virtualization and recorded
available viewport geometry, grouped-result highlighting/manual clear and wide/compact
restoration, including recycled tree-item load events. Wide and compact replay require zero
horizontal offset and range instead of the superseded 39-DIP horizontal setup.
Compact replay drops the container cache and invalidates measure while browsing
is hidden, retaining all People and expansion. The manual-clear fixture preserves the original selected Person while
expanding its Manager, verifies that People is open before recording the baseline,
and invokes the real clear action. Every original row must return to the same horizontal and vertical
position at unchanged pane width; offset-only restoration goes red. Reporting
rows no longer reserve a remembered horizontal extent. It does not reproduce
native focus or establish that a hosted UIA timeout is fixed. Hosted browsing
failures retain the exact-row/visibility assertion and capture the
before/failure pixels, viewport percentages, bounds and focus without corrective
actions or a longer deadline.
`ResponsiveLayoutAndSearchTests` in `OrgExplorer.Desktop.Tests` additionally
verifies compact People navigation with exact failed Person-note writing
retained (recording post-resize, settled, overlay-open, and owner-return
viewport/notice geometry). A failed note's
already reported guard does not add another global notice line and move the
underlay; new pending work, retries and independent errors remain distinct.
The same real-control probe continues through query entry, highlighted-Person
Enter, accepted query clearing and retained-owner return. Its grouped query can
also match a report's Manager field, so it deliberately highlights the intended
Person instead of assuming they are the first match. It records toolbar,
search/clear desired and arranged bounds, logical focus and the original
absolute Person viewport. Empty-query Clear is hidden while retaining its
measured footprint, so its appearance cannot grow the toolbar or move the
underlay. The native exact-rectangle equality has no pixel tolerance.
The full guard stays available in the local editor, accessible operation status
and Details. Hosted failures retain exact geometry/owner/title/document checks
and add before/after metrics plus a failure frame, without layout repair.
Selection helpers deliberately open compact browsing when needed; they do not
treat a hidden tree or a closed panel as successful navigation. Existing exact
current/archived/frozen destinations and independent draft assertions remain.
Only hosted Windows execution supplies this presentation evidence; the size
matrix belongs to its separate required smoke suite, not a substitute for complete explicit UI-scale work.

The responsive reporting-name journey also saves a real long Preferred name and
accepts a second client's file-backed name change while manual overflow is paused.
It checks unchanged Person identity, complete accessible heading, no horizontal
range and current constrained manual allocation at compact, ordinary wide,
959/960/961 host widths and maximized geometry, then restores the fixture name and
manual percentage before the original browsing-restoration journey continues.
The final reopen check distinguishes unchanged durable manual percentages from
fresh, content-driven allocation after startup. It independently measures the
fixture's known exposed root text with `FormattedText` and the root chrome budget,
requires only its bounded accommodation (not an arbitrary value below 50%),
and rejects horizontal range or changed Workspace bytes. The original measured
preference must still match manual restoration within the original tolerance.
The native root-context guard requires the complete accessible name, including
email and Directory-name metadata, not equality with the plain displayed heading.
The compiled replay checks that same full identity through the actual row's
automation peer. Width budgeting still uses displayed text only; accessible
metadata must not enlarge the pane. Context failure diagnostics distinguish the
actual name from the deep branch's expansion state.
The journey retains read-only, source-bound
`people-width-*` JSON boundaries around the original measured preference, manual
restoration, publication, close, unavailable startup view and Favorite selection.
These record exact isolated settings bytes, decoded durable proportions, Workspace
file hashes and available native pane/identity/expansion geometry. A timeout first
captures the failure PNG, then its state, without corrective input or extending
the 20-second observation. File/provider observations are non-atomic; provider
rows do not establish complete virtualized realization or private timer state.
The Layer 3 `ResponsiveLayoutAndSearchTests` live-refresh replay retains the full
ordinary responsive tree, archived Favorite/writing, and real publication. Normal
Loaded startup must begin at the saved percentage. After 150 ms (driven by
`FakeTimeProvider`), the long-root
case requires independently budgeted content fit; a differential changing only
that root's heading to short text must remain at the preference. A narrower wide
startup caps the same long root at 50% without a horizontal range. Navigation and
20 seconds do not alter either allocation, durable percentages or Workspace bytes.
Missing accommodation and unnecessary ceiling growth remain negative observations.
This is the owner's clarified startup policy, not a product lifecycle change;
the exact-candidate hosted full journey is still required for native acceptance.
The fixed-96-DPI hosted harness records its actual DPI; it does not supply dynamic
monitor/font changes or claim that invisible DPI propagation proves native display
transitions. Existing long/deep clipped-name hover, controls, physical/keyboard
divider, exact-row restoration and the complete reading/retained-writing matrices
remain required.

Run `48693213787` failed at the new live-name heading wait. Its teardown retained
the exact Avery identity and locally saved long heading, but explicitly reported
no synchronization folder. A second reader had edited the same SQLite store;
that is neither snapshot publication nor automatic incoming adoption.
The fixture now publishes the native Save first, joins an independent real store,
publishes its newer Preferred-name revision, and requests the existing Settings
Sync workflow before observing the unchanged complete heading. Restoration uses
the same publication/adoption path. Exact Workspace/revision/Person checks reject
local-only or mismatched delivery. No corrective Sync follows a rejected observation.
`ResponsiveLayoutAndSearchTests` replays this shared action through actual compiled
Save, divider, and Settings controls without showing a window. With the original
same-store action it reproduces the old heading and unpublished revision; with
real peer publication it requires matching live/durable/published revisions,
unchanged Person and Read writing, manual overflow pause, and name restoration.
Native pixels and physical input remain verified by hosted
`smoke-responsive-layout`.

## Compiled layout and divider assertions

The adaptive sizing probe runs in Layer 3 `ReportingTreePresentationTests` and
`ResponsiveLayoutAndSearchTests` (`OrgExplorer.Desktop.Tests`). It uses the
actual compiled tree, routed splitter mouse/keyboard events, isolated real
Workspace preferences, and `FakeTimeProvider`. It checks the 149/150-ms settling
boundary, an exposed unrealized long row, moderate content fitting below the
automatic ceiling, tooltip-only text exclusion, partial-collapse holding,
interrupted 1999/2000-ms return/re-arm, day-long overflow pauses, bulk
completion/cancellation, queued old-Workspace work, manual percentages above
50%, compact/constraint recovery, and rejected real preference writes. It never
shows a window or creates a native handle. The existing
browse/identity/expansion and no-horizontal-range checks remain required.

Unchanged divider gestures preserve temporary growth without saving or pausing;
canceled and unchanged gestures resume pending sizing after the normal settling
interval. Completed manual movement retains the fit-only re-arm path. A wide-to-
narrow resize while search hides the reporting tree must still reserve the
declared pane gutter and fit the same complete row after Clear, without making
Clear an independent sizing trigger.

The default-clock selection regression runs in `ReportingTreePresentationTests`
using two managers and one ordinary
long report name. After both branches collapse and return to the preference (or
re-arm after manual resizing), it expands the parent and selects the child
manager, reaching the same reporting-path expansion as successive Right keys; it
also collapses the current manager and re-accepts it from search. Newly exposed
content must request settled sizing without persisting automatic growth, while
selection that exposes no new branches is not an independent growth trigger.
This compiled check observes the real selection/expansion handlers, not physical
keyboard input or native pixels.

Wheel input at either vertical boundary and in a non-scrollable tree restarts
pending quiet return/re-arm without moving the divider. Repeated input must not
remeasure exposed rows: the compiled key-burst allocation check permits timer
rescheduling overhead within four times the same idle-input baseline. Complete
fit is still revalidated when the quiet timer expires; renewed content overflow
must retain the manual pause.

Settled fit while temporarily widened or manually paused reuses its computed
widths instead of measuring all exposed rows twice. The compiled collapse check
compares allocations with the same exposed rows at the preference, allowing
25% scheduling/layout overhead while retaining the exact quiet-period boundaries.

The same probe saves displayed names through actual compiled entry/Save controls,
accepts real second-client refreshes of an exposed unrealized row, excludes
tooltip-only changes, and checks short/long changes interrupting quiet return.
Inherited live typography and actual DPI propagation from the unshown visual root
are measured through complete compiled headers with independent `FormattedText`
fit assertions. Compact edits, same-width round trips with already queued callbacks,
returning space, new content/display states and mouse/keyboard precedence use the
same external clock and policy, not a second timer. Live-content re-arm never moves
the divider; only manual percentages survive real reopen and failed writes.
These checks establish actual binding/layout behavior, not native focus, physical
display input, screen pixels or complete hosted acceptance.

The upstream combined Preferred-name/cleaned-Directory-name heading participates
in required row width wherever its suffix is displayed. Deep-row clipping checks
retain that complete combined text in both header and accessible identity. The
tooltip-only sizing fixture encloses its Directory name in a balanced
parenthetical group, so current heading cleanup legitimately omits that suffix.
The headerless People pane keeps the same sizing policy; compiled compact menu
replays dismiss with Escape or the People toggle, not an internal Close button.

The responsive photo/initials check deliberately exposes its Manager in the tree,
expands only if needed and scrolls to its report before acquiring the current
visible header and selecting once. Preparation precedes selection; it never
retries a failed selection or substitutes search. The compiled real-photo replay
uses the same preparation boundary for cold initialization and six return sizes:
the initially collapsed Manager expands once and retained expansion is not
replayed. Existing expansion survives before the deep-row journey. Actual
native header visibility, clickable points, photo pixels and navigation remain
hosted evidence; an invisible pass does not establish acceptance.

Run `48666282735` stopped earlier in that journey on Morgan's initials. Its
original rejected PNG shows the native `No local photo` tooltip covering the
right circle probe; the JSON records `anchor-background-right`, expected
`214B79`, actual `9FCFF7`, with correct Morgan identity and 144-DIP viewport.
Initials observation now sends one absolute pointer move to the actual window's
title area before the original bounded pixel observation, preventing a retained
photo hover from obstructing it. No tooltip, pixel, circle, identity, size or
deadline requirement is removed, and no movement is retried after rejection.
The complete compiled Import/history/photo/menu replay checks that preparation
at all six return sizes against the real anchored photo, preserves both tooltip
bindings and exact identity/query, and rejects missing geometry/refused input.
It cannot prove native tooltip dismissal or screen pixels; those still require
the coordinator's exact-candidate hosted run.

The hosted responsive journey additionally observes bulk growth to the 50%
ceiling, scrolling invariance and physical/keyboard manual narrowing while deep
content remains expanded, with growth and manual-pause captures. The subsequent
bounded-name hover/accessibility and original browsing matrices remain intact.
Run `48659768417` failed on immediate `PeopleDivider` discovery before the
second drag after bulk growth/end-scroll. Its growth frame shows the wide divider,
and its later abnormal-exit UIA capture includes that divider and the unchanged
owner/deep expansion. Drag preparation now reacquires the divider, Person
viewport and adaptive host together inside the existing 20-second observation
bound, requiring enabled/onscreen divider geometry and the original reachable
start/target predicates before sending mouse input once. Permanent absence or
unreachable geometry still fails without input; no scroll, reveal or drag is
retried. The compiled photo/menu/growth journey replays the captured initial
missing provider observation followed by actual named divider/provider geometry,
then performs the second routed drag and keyboard adjustment. Missing, disabled,
offscreen, empty and outside-host controls remain failing preparation cases.
This locks down the discovery protocol, not the external UIA timing cause or
hosted physical input; the coordinator's exact-candidate native run remains
required.
These hosted checks must run on the exact integration candidate; a local
compiled pass is not rendered acceptance. Automatic edit/refresh/display-change
triggers from #224 are now integrated with #221; the compiled probe above covers
current content/geometry and rejection of obsolete sizing work. Native #224
live-change acceptance remains unverified until the coordinator's exact-candidate
hosted run; invisible typography/DPI checks do not prove physical display changes.

It also measures/arranges the actual compiled content and drives its real
People splitter DragStarted/DragDelta/DragCompleted events through minimum/maximum
drags, 27% balance recovery and a narrower wide viewport. Facts and notes must
remain full-width and ordered inside the actual ScrollViewer viewport while
held and after completion. A long document must size to content, move with facts
under the main scroll, and leave identity fixed. Compact layout uses fewer fact
columns, and opening its overlay must not move the Person viewport. The actual
clear-search action returns to browsing without replacing the selected Person.
The same compiled layout check saves a genuinely long LinkedIn URL through the
profile form and measures four/three/two-column reading. Each facts row must fit
its own content with a compact 12-DIP inter-row gap; a wrapped URL and its action
in a later row must not enlarge an earlier row. Full URL text and wrapped height
remain intact within the viewport. The check restores the original empty URL.

Paired proportional columns keep both opposing People/Person minimums in WPF's
shared resize constraint. This does not replace
hosted physical gesture/hit-target or rendered-pixel acceptance.
The same real control also receives routed Left/Right keys after the maximum
drag, requiring the exact 10-DIP change to survive layout and preference
publication. Its unshown input source has no rendering target: this tests the
actual key handler, not physical focus or native input delivery. Pane layout
callbacks must not restore the previous ratio during the key's layout/save
transaction.

The larger healthy reading viewport also keeps the Person scroll gutter reserved:
switching to shorter content must not shift labelled fact slots by 17 DIP.
The reporting-tree compiled check also uses full long Preferred/Directory names
at constrained wide and compact widths, checking the actual trimmed header
bounds, complete hover content and accessible email/name identity. A 24-Person
reporting chain exercises its depth-22 disclosure and name after one end-scroll
request per size. Indentation compresses before consuming the remaining name
and disclosure area; ordinary shallow indentation remains bounded by 18 DIP.
The actual tree selection, routed actions, recycled expansion and protected
profile/note writing assertions remain intact.

The hosted `smoke-responsive-layout` fixture carries the same deep/long-name risk.
Run `47605166381` failed before any menu input: scrolling to the top hid Morgan
after 40 browse roots, and the later paired Alex/Morgan target predicate could
not fit that ordering in a compact viewport. The owner chose rearrangement
rather than a new outside identity or separate fixtures. Alex, its original
outside subtree, and Morgan retain their leading context; the same 40 browse
roots and deep subtree follow. Alex/Morgan names, relationships, automatic Alex selection,
Favorite identity and all original menu targets remain unchanged.
Photo navigation exposes that leading Manager once before its current-row
selection. After the independent deep-header end-scroll, browsing preparation
makes one top request before acquiring Morgan, then retains the existing
end-measurement/interior-scroll and exact-row restoration checks. It never
repairs a failed selection, command retention or search-clear observation.
The actual compiled replay reproduces the initial menu failure before correction
and continues through all six photo/overlay/long-reading/query sizes, real menu
placement/routed-command bindings, outside and nested resets, protected paths
and search-clear. Its tree is capped at 184 DIP for those menu checks, preserving
the captured compact risk rather than accepting a taller invisible viewport.
Each command freshly checks exact note identity/heading/document and both original
manager/command-target headers. Physical popups and Apps/Shift+F10 focus remain
hosted-only evidence; the unchanged native journeys still assert them.
The subsequent full growth/manual/deep-header and leading-manager preparation
retains the selected owner and complete deep expansion. Cold selection/search
replays keep the same ordering and independent exact-row restoration contract.
Before its unchanged browsing baselines, it expands the deep subtree once in
wide mode and observes the retained expansion in compact mode. It requires
bounded accessible header/disclosure geometry, no horizontal Scroll provider,
full hover identity and before/hover captures. Native ellipsis pixels, pointer
hover, physical gestures and accessibility remain hosted evidence; compiled
property/layout observations cannot establish rendered acceptance.

Cold invisible browsing logs retain each requested scroll and its actual
extent/viewport. Exact-row/both-axis assertions and deadlines remain unchanged;
there is no corrective action after restoration.
