# Agreed adaptive UI redesign

Status: agreed design, delivery in progress. Recorded after the November 11, 2026
design interview and review of conceptual wide/compact mockups.

The [Person workspace visual refresh](visual-refresh-design.md) supersedes the
earlier composition where they differ. Its reading slice (#71) implements
facts above full-width notes, anchored identity, always-visible fact slots and
the single People divider; the remaining refresh is still in progress.
No whole-pass hosted or owner visual acceptance is claimed here.

The [reliable-save design](reliable-nonblocking-saves.md) refines storage and
draft/exit semantics: normal local SQLite, complete independent snapshots,
retained owner writing across browsing and an informed Exit anyway choice.
Old pending-navigation and non-overridable-close examples are superseded, not
reintroduced by this presentation design. Ongoing/exact-view preferences,
Team-name ownership and the complete Historical/responsive matrices remain.

This refines [the v1 design](design.md), not the product's identity, supported
platforms, or data-safety boundaries. Keep the native Windows .NET/WPF direction
in [ADR 0005](adr/0005-native-windows-dotnet.md). This is not a request for a web
dashboard, an org-chart canvas, or a new framework.

## Goal and visual direction

The primary workflow is finding a Person and immediately understanding their
profile and the owner's recorded context. Writing notes is directly accessible,
but opening a Person defaults to reading rather than editing.

Use the selected calm, modern Windows direction:

- Clear, consistent sans-serif typography, including rendered notes.
- Restrained accent colour, subtle surfaces and separators, and fewer heavy
  borders or boxed controls.
- Compact but comfortable spacing, not tiny type or a dense administrative UI.
- Strong identity and content hierarchy, with routine management and explanatory
  material secondary.

Better space usage does not mean filling every pixel. Avoid both today's long
single-column profile surrounded by unused width and excessively long lines of
note text in a maximized window.

## Everyday chrome and Settings

*December 5, 2026 amendment (implemented): removes the everyday toolbar's
Workspace folder-name label, relocates the fixed-footprint local save-status
icon beside `Settings` with hover tooltips on visible states, removes the
visible `People` pane heading in wide and compact modes, and removes the
compact overlay's `Close People` button.*

*December 7, 2026 amendment (approved design; implementation and hosted
verification pending): places a second fixed-footprint, non-interactive
Synchronization status icon immediately to the right of Local save (to the left
of `Settings`) so waiting-to-publish, active syncing, and unconfigured
local-only states remain visible before user actions or exit.*

Keep the everyday toolbar focused on search and Settings. Omit the Workspace
folder-name label from the everyday toolbar; full copyable path orientation
(including `No Workspace open`) belongs in Settings. Search fills the remaining
toolbar width after the small Back/Forward Person arrows (flush left in wide
mode, immediately beside the `People` trigger in compact mode). Immediately
to the left of `Settings` sit two adjacent
fixed-footprint, non-interactive status icons (**Local save** and
**Synchronization**) that never shift the toolbar or workspace layout and
provide concise hover tooltips whenever an icon is visible (see the December 7,
2026 amendment in
[visual-refresh-design.md](visual-refresh-design.md#everyday-toolbar)).

Display the full copyable current folder path in Settings. One **Open Workspace...**
action opens the native folder picker and immediately attempts the validated open
after acceptance; cancellation leaves writing, selection and startup preferences
unchanged. There is no editable pending path or separate Choose/Open sequence.
Workspace changes are expected to be very rare. Import is also infrequent,
roughly every week or two rather than daily, so put a clearly labelled Import
action in Settings instead of permanently occupying toolbar space. Import still
opens its dedicated preview/review/explicit-Apply workflow; opening Settings is
not applying an import. Enter in the Import path previews, never applies.
Keep Workspace, Import and Updates in a bounded scrollable in-app page, with
compatibility/recovery/technical material behind a disclosure.

Keep Settings accessible before opening a Workspace and during invalid,
incompatible, or unavailable Workspace states. Preserve existing opening,
validation/unsupported-format refusal, recovery, update, and draft-protection flows.

Healthy reading, healthy background saves, routine Workspace/Import operations,
and healthy explicit editing (`Edit profile`, `Preferred name`, Import path
changes) omit top-of-window notices and inactive recovery actions so the
workspace and note caret never shift. Dedicated Workspace opening progress and
failed/cancelled opening recovery remain owned by the opening view and Settings
(see [workspace-opening-design.md](workspace-opening-design.md)). A single
unified, in-flow infobar beneath the toolbar consolidates remaining main-window
notices—actionable problems, stalled (>3 s) or failed saves, stale/unavailable
open Workspace data, synchronization divergence or failures, blocked actions,
preference failures, active update installs, and remembered-view recovery—with
contextual direct actions only (no redundant `Settings` button) and zero extra
status strips stacking above it. Relevant Team-note review warnings remain
conspicuous beside their note surface. Moving management controls must not hide
operational problems or turn failed actions into success-shaped status. See
[Operational feedback and safety](visual-refresh-design.md#operational-feedback-and-safety)
for the complete notice-routing, tone, dismissal, and quiet-note-editor rules.

## Adaptive layout

### Wide windows

Use People navigation beside a Person workspace. A compact identity header
anchors that workspace outside the reading scroll. All ordinary facts sit above
the full-width notes/context area:

```text
Search local information          | Save icon | Settings
----------------------------------+----------------------------------------
Favorites                         | Compact anchored Person identity and actions
Reporting tree                    |----------------------------------------
                                  | All ordinary labelled facts
                                  |----------------------------------------
                                  | Person note reading / editing surface
                                  | Secondary Team context
                                  | History access
```

Keep the selected Person understandable while making their writing useful
without scrolling past the full profile and its provenance.

Use sensible adaptive pane proportions and a draggable People divider. Remember
user-chosen proportions as percentages, not absolute pixel widths. Apply minimum
usable widths rather than blindly shrinking panes to satisfy a ratio. Switching
to a compact layout must not overwrite remembered wide-layout proportions.

The notes pane may expand without stretching prose across its entire width.
Maintain comfortable reading line lengths; purposeful breathing room is allowed.

### Compact windows

When the wide arrangement no longer fits, replace persistent People navigation
with a clearly labelled People control opening a temporary panel. Keep search,
the fixed-footprint Local save and Synchronization status icons, and Settings
directly accessible.

Omit the visible `People` pane heading in both wide and compact modes while
retaining the accessible `"People"` landmark name for screen readers: browsing
starts directly at `Favorites` / the reporting tree, and search starts directly
at the match count. In compact mode, omit any `Close People` button inside the
overlay: dismiss the overlay by toggling the toolbar `People` button, clicking
anywhere outside the overlay, or pressing `Escape`. Opening the overlay in
browsing mode moves initial keyboard focus directly into `Favorites` (when
populated) or the reporting tree (search mode focuses results), and dismissing
via `Escape` or toggling returns focus to the toolbar `People` button.

Keep identity anchored above the shared facts-and-full-width-notes scroll.
Do not squeeze three columns into the window, shrink text to compensate, or use
horizontal scrolling as the normal way to read a profile.

The temporary People panel overlays the Person view; it does not compress or
shift that view into a narrow column. Selecting a destination returns to the
full-width Person view, subject to existing navigation/save protections.

The compact search mockup could visually suggest a shifted underlying view.
That is a drawing limitation, not the agreed behavior: use an overlay.

## Person profile and navigation

Emphasise name, role, department, Manager, location, and contact information.
Keep the photo/placeholder, identity, and principal actions together rather than
stacking each into a separate full-width row. Preserve Preferred name versus
Directory name and non-editable email identity.

Omit the Person category badge for the default `Employee` category—including on
archived profiles—visually, from keyboard tab order, and from the accessibility
tree, matching the unbadged non-archived convention. Show a compact, read-only
neutral pill badge beside the name in identity only for non-default categories
(initially `Vendor`), including on archived profiles alongside the existing
`Archived` indicator beside email. When shown, retain its existing placement,
tooltip, keyboard focusability, and accessible category label (for example
`Person category: Vendor`) rather than relying on badge color. Do not add
category badges to the reporting tree, search results, Favorites, or
direct-reports list. Keep the name primary and preserve the anchored header's
photo footprint, full accessible text, and narrow-window behavior.

The approved November 14 photo-size amendment (#81) specifies a permanent
144-logical-unit circular photo or initials placeholder at every supported
window size, with proportionally larger initials and the current centered
circular crop. This supersedes compact photo sizing, not the anchored header,
explicit profile Save/Cancel, or the 700-by-500 minimum window. See the
[anchored identity contract](visual-refresh-design.md#anchored-identity) for
the complete amendment and rendered acceptance requirements. The native control
implements this sizing; hosted rendered verification and owner visual acceptance
remain separate delivery gates.

Manager remains anchored in identity. Always show Team name as the first
scrolling fact immediately below that header, keeping the full wrapping path
out of the fixed-height identity band. Display the applicable names nearest-first,
including an eligible selected manager's own label, separated by ` > `. Each
segment identifies its owning manager on hover or keyboard focus; inherited
labels are read-only. An edit action changes only the eligible selected manager's
own label, never the displayed path. Preserve duplicate labels and skip unnamed
managers. Use `Not set` when no names apply, including on archived profiles;
unlike other missing facts, this row does not use a dash or disappear. Eligibility
requires at least one current, non-archived direct report in the workspace.
A retained label is hidden and not editable while that requirement is unmet.

Immediately after Team name, show a compact `Reporting structure` fact when the
selected Person has at least one current, non-archived direct report. Use the
ordinary facts grid, not a separate card, chart, or large-number tiles. Put
reporting counts in short inline text, omitting zero-count categories. Omit
the explicit total when exactly one category has descendants: `4 employees` or
`4 vendors`. For mixed categories, show the total followed by the nonzero
category counts: `4 total, 3 employees, 1 vendor`. Use lowercase category nouns,
singular forms for one (`1 employee`, `1 vendor`), comma separators, and
category-definition order, initially Employees before Vendors. Only the count
value uses a
borderless, read-only selectable text control: selection and Copy are available,
but the derived counts cannot be edited. Keep ordinary fact typography and
content-sized spacing. Let the text wrap at narrow widths
without reserving a separate row for each category. Add the scope hint
`Known current reports, all levels`: counts cover imported Reporting descendants,
exclude the selected manager, and do not establish company-directory completeness.
Hide this fact when there are no current reports; retain any applicable
non-default category badge.
The existing direct-reports list and its direct-only count remain distinct.
See [Person categories and reporting counts](design.md#person-categories-and-reporting-counts)
for classification and population rules.

All ordinary facts are exposed by default in a width-dependent, consistently
ordered grid. Missing facts retain a labelled dash; populated values do not
repack the grid. Role and email remain in identity, alongside labelled Manager navigation and a
compact Office line combining building and room with a middle dot. Show only
available Office parts, or a neutral dash if both are missing. Department is a
labelled fact, not an unlabelled identity value. Long header values retain their
full accessible text, Copy action and tooltip when ellipsized; the header must
not grow beyond the existing photo footprint for ordinary reading. Edit
profile still exposes all editable fields, including empty ones, and retains
its explicit Save/Cancel and stale-draft behavior. Preserve independent
Preferred-name and Favorite quick actions, Manager/report navigation, and
explicit external-link opening.

Outside search, People navigation provides Favorites, the reporting tree, and
(when Archived people exist) a collapsible `Archived people (N)` disclosure at
the bottom. During search, temporarily replace those regions with a full-height
results list instead of stacking several competing small lists. Clearing the
query without activating a result restores Favorites, the previous
reporting-tree position, and the archived-people disclosure state. Successful
activation instead reveals the chosen Person as described below.

**Favorites ordering:** keep one Favorites list with the saved sequence described
in [the product design](design.md#favorites-ordering).
Reordering uses drag-and-drop from a dedicated handle; ordinary row clicks still
open the Person's profile. Save each completed move immediately, preserving the
previous order and reporting an error if saving fails. Dragging does not itself
activate another profile.

An insertion line marks the intended destination, and the list scrolls when a
handle drag is held near its top or bottom. Escape or an outside drop cancels the
move. After a local-save failure, retain the old rows and existing recovery/error
surface; reconcile storage and deliberately drag again to retry. Native interaction
acceptance still requires the exact-candidate hosted journey.

Accepted complete-snapshot delivery uses this same ordered projection, not a
separately alphabetized desktop copy. Competing arrangements use Settings'
existing whole-Workspace choice, with no order-specific resolution controls.

There are no keyboard move commands, named groups, alphabetize/reset action,
confirmation dialog, separate editing mode or order Save button. Reordering is
available in the Favorites list, not in the search results that temporarily
replace it; People, search and reporting-tree ordering remain unchanged.

Search still covers existing profile and note information, including its
current/historical distinctions; it is not reduced to a name-only filter.
Secondary notes remain searchable: their matches lead to their Person, whose
notes remain available through the normal note surfaces. Preserve
archived-information access and the distinction between the Imported population
and a complete company directory.

### Archived people disclosure

Approved December 15, 2026; awaiting implementation. Keep this amendment
unmerged until delivered with its matching behavior.

Remove the `Show archived people` checkbox from above the reporting tree,
leaving the existing `Imported reporting population` heading as a single line
above the tree. Do not move archived-people visibility into Settings or add a
toolbar indicator.

- **Bottom disclosure:** Dock a collapsible `Archived people (N)` disclosure
  at the bottom of the People browsing pane beneath a subtle top separator
  (above any active subtree-expansion progress bar). Use the same quiet
  disclosure pattern as other secondary disclosures in the workspace.
- **Zero-count visibility:** Hide the disclosure completely when the Workspace
  has zero Archived people. Show it as soon as at least one Archived person
  exists, and hide it again if the last Archived person is reactivated.
- **Header copy and list styling:** Use a single-line `Archived people (N)`
  header and remove the separate `"Archived profiles: N — retained, not current
  org"` text line. Place `"Retained profiles, not part of the current reporting
  org"` in the header's tooltip and accessible help text. Style rows in the
  archived-people list with the same quiet navigation-row treatment and
  transparent background as Favorites.
- **Session-only state and reset:** Keep the expanded/collapsed state
  session-only and collapsed by default on app startup and Workspace switch
  (including an all-archived Workspace), without persisting a preference in
  `WorkspaceSettings`. Reset the state to collapsed whenever the Archived
  person count drops to zero so a later archival reappears collapsed rather
  than popping open automatically.
- **Navigation and reveal:** Navigating to an Archived person from any indirect
  path — Search activation, Back/Forward Person navigation history, Favorites
  (including re-selecting an already-selected Archived Favorite when collapsed),
  or the Manager link — automatically expands `Archived people (N)`, selects
  their row, runs comfortable upper-third reveal framing, and leaves the
  disclosure expanded afterward, without unarchiving them or inserting them into
  the current reporting tree, preserving each path's normal layout and focus
  behavior (for Search activation, focusing the row in wide layout and
  dismissing the People overlay with focus returned to the `People` button in
  compact layout; for Favorites, Manager link, and Back/Forward, preserving
  focus in wide layout). Selecting an active Person leaves the disclosure in its
  current collapsed/expanded state, and manual archival (`More → Archive`) does
  not auto-expand the disclosure. Selecting an Archived person directly from the
  expanded list obeys ordinary navigation/draft guards and preserves ordinary
  accepted-navigation dismissal of the temporary People overlay and focus return
  in compact layout (with deferred reveal in compact layout).
- **Responsive height:** Keep the expanded archived-people list bounded and
  independently scrollable (up to ~220 logical units on tall windows), with a
  responsive cap on short windows (down to the 700-by-500 minimum window) so
  the reporting tree retains usable visible height even when Favorites is also
  populated.

Expected Release version impact: `patch` (UI refinement; no Compatibility
contract changes).

### Reporting-tree context menu

Approved November 25, 2026; awaiting implementation. Keep this amendment
unmerged until delivered with its matching behavior.

Offer tree-specific actions through right-click and keyboard context-menu
invocation. Do not add a hover/More button or duplicate prominent or trivial
Person-profile actions, including copying, editing and archival. Ordinary row
selection and disclosure-arrow interaction remain the primary entry points.
Right-click targets the clicked row; keyboard invocation targets the focused
row. Opening or using the menu does not change the displayed Person profile.

Use these labels and scopes:

- **Expand subtree** reveals every available current reporting level beneath
  the target, leaving other branches unchanged. Use only the Imported
  population's current, non-archived People; do not fetch missing people or
  silently cap depth or count. Omit this action unless some available
  Reporting descendants remain hidden.
- **Collapse subtree** recursively clears expansion throughout the target's
  Reporting subtree, including hidden remembered descendant expansion, rather
  than merely hiding descendants behind the target's disclosure arrow. Omit
  it when that subtree has no expansion to reset.
- **Collapse other branches** recursively clears expansion outside the target's
  Reporting subtree and ancestor path, including hidden remembered expansion.
  Preserve expansion within the subtree and the visible ancestor path; neither
  reroot the tree nor automatically expand the target. Offer it only when
  outside branches have expansion to reset. It can apply to a Person without
  reports.

Omit no-op actions and do not open an empty menu. Do not add subtree rerooting,
depth-limited expansion, exports or a separate saved focus mode. Apply ordinary
tree-state persistence to the resulting expansion state.

Keep the target row in view without jumping to a descendant. A collapse may
hide the row for the open profile: preserve that profile and its writing. If an
action hides the keyboard-focused row, move keyboard focus to the target;
otherwise preserve it. This focus recovery is not profile navigation. In compact
layout, menu actions remain tree presentation changes, not Person destinations
that dismiss the temporary People panel.

Full-subtree expansion must keep the application responsive. If slow, expose
progress and cancellation in the common People area, including while a nonempty
query shows search results instead of the reporting tree. Search remains usable
without implicitly cancelling expansion. Cancellation retains expansion already completed
rather than rolling it back or claiming the whole subtree was expanded.

### Person-level search

This approved design supersedes the destination-level search behavior described
in the implemented slices below. The #107/#108 implementation covers grouped
Person results, distinct-Person counts, independent highlighting, query-field
keyboard interaction and guarded ordinary-profile activation with accepted
clear/reveal/focus. Exact-candidate hosted evidence is recorded in
[integration PR #109](https://github.com/geevensingh/org-explorer/pull/109);
deliver the combined implementation and this documentation together.

- Show one result per Person, using the existing email identity, across matching
  profile fields, Person/Team notes and history. Different people with the same
  display name remain separate. Show the Person's name and email with a compact
  explanation of matching fields/sources, retaining current, archived and
  historical attribution rather than repeating the Person for each match. Lead
  with the strongest matching field/source and its excerpt, not the first match
  encountered. Retain the other matching evidence through the existing
  presentation; do not add scores, explanatory prose or controls.
- Count distinct people, not individual matches. Preserve existing matching:
  trim surrounding query whitespace and use case-insensitive literal-substring
  inclusion. Ranking must not add or remove qualifying People. Do not introduce
  fuzzy, reordered-name, noncontiguous-word or accent-insensitive matching.
- Rank each Person by their strongest matching evidence, using these tiers from
  best to weakest:
  1. Exact match on their own Preferred name, Directory name, Alias or email.
  2. A whole word or contiguous whole-word phrase in their own Preferred name or
     Directory name.
  3. A word-prefix match in their own Preferred name or Directory name.
  4. Any other substring match on their own Preferred name, Directory name,
     Alias or email.
  5. Their other current profile fields, except Manager, or their owned current
     Person/Team notes.
  6. Their current Manager field or currently inherited Team-note context.
  7. Historical evidence, including former identity and reporting information
     and frozen Team notes, regardless of textual match quality.
- Give Preferred name and Directory name equal standing within those tiers.
  Whitespace and punctuation separate name words. A name-word-prefix match
  begins at a name-word boundary but can end partway through a word; a whole-word
  or whole-word-phrase match also ends at a boundary. This classification does
  not relax literal-substring inclusion. Treat Alias and email as identifiers,
  not collections of name words.
- For example, searching `sachin` places an exact Alias `sachin` in the first
  tier; names `Sachin Singh`, `Sachin-Singh` and `(Sachin)` in the second;
  `Sachindra Singh` in the third; and a name `JaySachin` or an email containing
  `sachintala` in the fourth. Typing a complete email produces an exact identity
  match. Searching `Sachin Sri` does not newly match `Sachin Kumar Srivastava`.
- Sort equal-tier People alphabetically by their displayed heading: Preferred
  name, falling back to Directory name and then email. Use email as the final
  tie-break for identical headings. Use the same relevance rules for current
  and archived People; archival alone does not make their latest profile
  historical. Additional weak matches do not boost a Person's rank. Retain
  existing evidence order when that Person has equally strong matches.
- Automatically highlight the first result and reset the highlight to the first
  result whenever the query changes. With no results, there is no highlighted
  result. Highlighting is not activation: typing or moving the highlight must
  not change the open Person/profile, load a preview, open notes or navigate
  History. No delayed profile-preview timer is needed.
- Up/Down in the search field move the result highlight while leaving keyboard
  focus in the field so typing can continue. Keep the highlighted result visible
  and stop at either end rather than wrapping.
- Enter in the search field or results activates the highlighted Person; the
  automatic initial highlight makes a single Enter choose the first result.
  Clicking a result activates that Person through the same navigation guards.
  Activation opens the normal Person profile, not a particular matching field,
  note or historical entry. Matching notes and history remain available through
  the Person's ordinary surfaces. With no results, Enter leaves search open.
- Only after successful activation, clear the query and return to People
  browsing. For a current Person, expand/reveal and select their reporting-tree
  row, scrolling to it instead of restoring an old offset that hides it. For an
  Archived person, expand the bottom `Archived people (N)` disclosure and
  select/reveal their row without unarchiving them or inserting them into the
  current tree.
  In the wide layout, focus the chosen tree or archived-list row. In the compact
  layout, preserve accepted-navigation dismissal of the People overlay and
  return focus to the People button.
- Preserve existing pending-edit, profile and navigation guards. Rejected
  activation retains the query, highlighted result, panel/owner and exact
  unsaved writing, with actionable feedback; it must not clear search or dismiss
  the overlay. Moving the search highlight alone does not navigate away from
  an editor.

For the normal SQLite Workspace, valid Person activation is browsing, not
permission to submit or discard writing. It remains available during local
saving, publication and retained failures, preserving each owner's exact draft,
generation and immutable base. Clean notes use ordinary ongoing Read; a selected
unsaved secondary note retains its exact Edit view when its owner is revisited.
Profile and Preferred-name drafts still require their own Save or Cancel.
Request/query/Workspace freshness and genuine unavailable or stale destination
rejections remain; protected mutations, Workspace replacement and safe updater
restart do not inherit this browse-only allowance.

### Person navigation history

Arrow and browser-style mouse navigation now share the existing guarded Person
browsing commands. Mouse press/release is consumed before child controls in People,
including note editors and unavailable endpoints, but not during modal interactions
or on non-People screens. Deliver these design and glossary changes together with
the full behavior; exact-candidate hosted mouse/focus evidence remains required.

Person navigation history provides browser-style Back and Forward through
successfully opened Person profiles. It is distinct from recorded Profile changes
and from a permanent activity log.

- Count every successful Person-opening path, including search activation,
  reporting-tree and relationship navigation, Favorites and archived-people
  browsing. Search highlighting, hovering, refreshes and edits do not count.
  Opening the already-current Person does not add a consecutive duplicate;
  returning to a Person after visiting another Person does add a visit.
- Seed a new history with the Person actually displayed when the Workspace opens,
  if any. Both commands are initially unavailable. Retain at most 100 visits;
  adding beyond that limit drops the oldest visit.
- Back and Forward move the current position without adding visits. Opening a
  different Person after going Back discards the forward branch: A -> B -> C,
  Back to B, then open D becomes A -> B -> D.
- Place two small, always-visible Back and Forward arrows immediately beside the
  People search field. Disable each when no eligible destination exists in its
  direction. Provide accessible labels and keyboard-focusable controls.
- Mouse Back and Forward buttons invoke the same commands throughout the main
  People view, including over a note editor. Do not navigate behind dialogs or
  while Import, Settings or another non-People screen is active. Consume these
  mouse actions within the People view without invoking unrelated navigation.
  No new keyboard shortcuts, history list or Clear History control are included.
- Use ordinary Person-navigation behavior and existing pending-edit/profile
  guards for both input methods. Preserve retained per-Person note drafts and
  normal profile/view restoration. A canceled or failed navigation changes
  neither the current Person nor the history position and preserves the existing
  navigation failure feedback. Do not bypass Save/Cancel requirements.
- Revisit the Person's current information, not a frozen snapshot of their data,
  old search query, reporting-tree expansion or scroll position. History records
  Person identity using the existing stable-email assumption, not display names.
- Archived people remain eligible destinations, whether opened while already
  archived or archived after an earlier visit. Reveal their ordinary archived
  profile without reactivating them. Skip genuinely unavailable entries in the
  requested direction; do not guess identity from a name or silently swallow
  other navigation errors.
- Preserve history across temporary non-People screens, successful Imports,
  canceled/failed Imports and manual archive/reactivate changes. Returning to
  People resumes the same history; if an Import genuinely changes the displayed
  Person, count that accepted profile opening as a normal new visit.
- Keep history only for the open Workspace browsing session. Reset it on app
  restart or Workspace switch, including a later return to the same Workspace.
  Do not persist or sync it, or reset it for changes to the current Person's data
  or archival status.

### Reporting-tree and archived-people selection reveal

Approved December 15, 2026; awaiting implementation. Keep this amendment
unmerged until delivered with its matching behavior.

Whenever a Person is selected through any indirect path—Favorites, the Manager
link, the Direct reports list, an inherited Team-note owner link, Search
activation, Person navigation history (`Back`/`Forward`), or automatic
selections (startup remembered view, hierarchy fallback, and accepted Import or
external-refresh auto-selection)—expand their Reporting chain (and own row when
they have current Direct reports) and reveal their row in the reporting tree or
Archived people list.

- **Re-selecting the current Person**: clicking an already-selected Favorite
  (outside its drag handle), invoking it with `Enter`/`Space`, or re-activating
  the already-open Person from Search or profile links re-expands their path if
  collapsed and runs the same comfortable reveal without adding a duplicate
  visit to Person navigation history or resetting note views or unsaved drafts.
- **Vertical framing and comfort zone**: keep the reporting tree free of
  horizontal scrolling and measure visibility and placement against the selected
  row's header rather than its entire expanded Reporting subtree. Define a top
  and bottom comfort margin of roughly two rows (~56 DIP, capped at 20% of the
  viewport height on short viewports). On an indirect reveal or structural move,
  leave the scroll offset unchanged when the selected header is already
  completely inside that comfort band; when it is off-screen, partially clipped,
  or inside either edge margin, scroll so the header lands in the **upper
  third** (~33% from the top of the viewport, clamped to top and bottom scroll
  bounds). This keeps ancestor context visible above while favoring newly
  expanded Direct reports below.
- **Direct reporting-tree interaction**: directly clicking a fully visible
  reporting-tree row keeps that row stationary under the pointer rather than
  jumping it away—even when clicking a collapsed Manager near the bottom edge
  expands Direct reports below the viewport; scroll minimally only if the
  clicked row's header itself is partially clipped. During keyboard navigation
  (`Up`/`Down`) inside the reporting tree, maintain a ~2-row lookahead buffer
  (scrolloff) using the same ~2-row / 20%-capped margin, advancing smoothly one
  row at a time instead of jumping to the upper third.
- **Archived people**: selecting an Archived person through any indirect
  path—including Favorites (including re-selecting an already-selected Archived
  Favorite when collapsed) and the Manager link, consistent with Search and
  `Back`/`Forward`—expands the bottom `Archived people (N)` disclosure, reveals
  the Archived people list, selects their row, and applies the same
  comfortable-reveal framing (stationary inside the comfort band; upper third,
  clamped to bounds, otherwise). Never unarchive the Person or insert them into
  the current reporting tree, and leave `Archived people (N)` expanded
  afterward. Manual archival (`More → Archive`) does not auto-expand the
  disclosure, and Workspace open/switch always starts collapsed.
- **Keyboard focus**: Search activation retains its documented focus behavior
  (wide mode focuses the revealed tree or archived-list row; compact mode
  dismisses the People overlay and focuses the toolbar `People` button).
  Favorites, Manager and Direct-report links, and inherited Team-note owner
  navigation reveal visually without stealing keyboard focus in wide mode
  (compact-overlay Favorites selection still dismisses the overlay and returns
  focus to the Person workspace). Person navigation history (`Back`/`Forward`)
  preserves current keyboard focus in wide mode rather than moving focus to the
  reporting tree, falling back cleanly only when the previously focused control
  becomes hidden (for example, collapsed search results) or disabled (for
  example, reaching a history endpoint on `Back`/`Forward`). Opening views still
  own focus while visible.
- **Compact deferral and active search**: in compact layout, all selection and
  structural-move paths record a deferred reveal while the temporary `People`
  overlay is closed (or closes on selection), so the next `People` opening or
  transition to wide mode reveals the selected Person comfortably instead of
  restoring an older scroll offset. Navigating via Manager, Direct reports, or
  an inherited Team-note owner link while a search query is open keeps search
  open and defers the tree reveal until ordinary People browsing resumes.
- **Structural moves**: when the already-selected Person's reporting-tree
  position changes because they are reactivated from Archived or their Manager
  changes (via Edit profile, an accepted Import, or an accepted synchronized
  Workspace external refresh), expand their new Reporting chain and comfortably
  reveal their row (deferred while Search, Import, or Settings is active).
- **Non-triggers**: never auto-scroll or re-expand for deliberate tree collapses
  (`Collapse subtree`, `Collapse other branches`, or manual chevron collapse),
  rejected or blocked navigation, non-activating search highlighting, Favorites
  handle drag-and-drop, manual search clearing without a pending navigation, or
  vertical reporting-tree height shrinks (such as shortening the window, adding
  Favorites, or showing an operational notice infobar; remove shrink-triggered
  re-reveal so layout height changes do not jitter or jump the tree).

## Ongoing notes and secondary notes

The interview exposed a difference between the existing multiple-note UI and
the owner's expectation of one ongoing document about a Person. Change the
default presentation, not the note cardinality or existing writing.

- Provide one designated ongoing Person note for ordinary continuing use.
- Apply the same presentation to the selected owner's own Team notes: one
  ongoing Team note, with other owned Team notes secondary.
- Open the ongoing note directly for ordinary use rather than requiring a
  permanent title list or note picker.
- Keep other notes accessible through a secondary Other notes action and search.
  Do not remove the ability to keep separately titled notes.
- Where several notes already exist, let the user choose the ongoing note rather
  than silently choosing the newest or last-viewed note. Keep the designation
  changeable later.
- Never automatically merge notes, delete other notes, or create a replacement
  document to avoid that choice.

The ongoing designation is not a new note type, a transfer of ownership, or a
change to inheritance. A secondary Team note does not stop contributing current
context merely because another Team note is designated ongoing.

Existing notes open in rendered Read mode with an obvious one-click Edit action.
Keep title/Markdown editing, independent autosave, retry/discard protections,
archival/restoration, and external-change handling. New writing still starts
directly in editing. The main view should feel like a readable continuing
document, not a collection-management screen.

Empty note areas need a compact, purposeful invitation to write, not a fixed-height
empty list plus disabled controls. Notes with empty bodies remain accessible.
Concealing secondary actions must not conceal unsaved drafts or failures.

### Implemented Person-note slice

The Person-note host now opens its ongoing document directly and puts the
collection behind Other notes. Multiple active candidates require explicit
Use as ongoing; a sole active note may be read without recording a designation.
Other notes opens the exact selected document in Read mode; new notes start
editing. Search opens their ordinary Person profile; exact secondary documents
remain available through Other notes. An unavailable or archived designated note keeps its
recorded choice, gives visible recovery guidance and never selects replacement
writing.

Designations extend version-1 app-local WorkspaceSettings with optional
per-Workspace entries, not synchronized Workspace data or a format migration.
Workspace paths are canonical and matched case-insensitively on Windows; keys
include stable owner email, Person/Team scope and the existing note GUID.
Preference writes preserve other Workspace entries and publish atomically.
Invalid data/versions and read/write failures are explicit and cannot overwrite
previous preferences or mutate note documents. Owned Team writing reuses this
same observable interaction and designation storage.

This section covers ongoing-note behavior and shared designation support.
Exact startup restoration is described below; hosted WPF acceptance remains
an exact-candidate delivery gate.

The refreshed Person and owned-Team surfaces share full-width section headings,
restrained actions, light separators and aligned, bounded reading text. True
empty collections offer Write a Person/Team note without a blank viewer or
disabled action collection. An existing empty document instead keeps its exact
title, kind and Read/Edit access, with an invitation to Edit. Archived-only
collections, unavailable choices, ambiguous designations, unreadable preferences
and failed writing retain their own guidance rather than claiming emptiness.

### Implemented adaptive host

The host retains profile editing and independent note surfaces. Its circular
photo/initials and identity actions stay above a shared content scroll. At every
width the fixed-order facts precede full-width notes/context. Ordinary facts
have no More details gate, and reading documents size to their content rather
than using nested fixed-height scrolling boxes. Editors and bounded lists
retain their own appropriate scrolling.
People becomes a labelled overlay, not a squeezed column. Escape/Close returns
focus to People; accepted destinations close the overlay, while rejected
navigation retains its panel, owner, exact writing and actionable feedback.
The implemented search replaces Favorites/tree with a full-height result list.
Manual clearing restores their in-session expansion and scroll position, including
after overlay use. Accepted activation instead reveals the chosen browsing row.
Person-level results retain current, archived and frozen
distinctions in match explanations instead of separate destination rows.

The #77 slice adds single-line reporting names with modest guide-line indentation,
quiet selection and starred Favorites. Full email/Directory-name identity remains
available to accessibility and through row tooltips; virtualization and reporting
depth are unchanged. Only root containers reserve the bookmarked measured width,
so restoring a horizontal offset does not compound minimum widths down the tree.
Grouped results show name, email, distinct attributed matching fields/sources and
a query-relevant excerpt. Full note ownership, titles and historical provenance
remain in accessible help and the row tooltip. Selecting a row alone is not
activation. Click or selected-row Enter uses the existing draft/profile/navigation
guards and opens ordinary profile/ongoing-note reading, never an arbitrary
matching destination. Other notes and secondary current context/History retain
their independent access. Rejection retains the highlighted row, overlay, query
and exact failed editor. The first result is highlighted without activation;
query-field Up/Down keep typing focus and clamp at either boundary. One Enter
accepts that highlight. Success clears search and realizes/selects/reveals the
current tree row or retained archived-list row; wide mode focuses that row.
Compact success closes People and focuses its button, retaining revelation for
the next People opening. These implementation and invisible replay checks do
not claim hosted input/layout or owner visual acceptance.

The numeric implementation choices are:

| Token | DIP value / behavior |
|---|---|
| Wide breakpoint | Available Workspace host width >= 960; this excludes native window chrome and the 20-DIP outer margin on each side |
| Supported window | Minimum 700 x 500; initial 1100 x 900, unchanged |
| Pane minimums | People 240; one Person allocation 420, preserving at least 360 for content after padding/scrollbar |
| Facts | Stable labelled slots, one to four equal columns from available width (240-DIP target per slot), above notes; Team name stays near Manager |
| Default proportions | People 25% of navigation/Person space, excluding the divider; the legacy profile ratio is retained but unused |
| Divider | People only, 8 wide; mouse drag and 10-DIP keyboard arrow steps, constrained to usable minimums |
| Compact People overlay | Up to 360 wide, over the unchanged Person viewport |
| Typography | Segoe UI 14 for ordinary text and Markdown; identity 24; note-section headings 18; no compact type reduction |
| Spacing | Outer 20; pane/content separation 12; ordinary field spacing 4/8/12 |
| Note reading limit | 600-wide, left-aligned prose with no extra Markdown page inset; section structure remains full width for Person, owned/inherited Team, historical and search reading |

Percentages extend the same optional per-Workspace version-1 app-local settings
entry as ongoing designations. Divider writes preserve other Workspaces,
designations and the startup folder, use the existing lock/atomic publication,
and report failure without claiming durability or changing the last valid
balance. Resize/minimum clamps are not preference writes; compact transitions
never save over wide choices. No synchronized Workspace schema changes.
Both sides of the People divider remain proportional columns, so dragging
respects both minimums inside the available viewport rather than allowing
a fixed-width column to push reading offscreen. Existing optional inner-ratio
preferences are neither migrated nor erased, and do not affect composition.

The required high-resolution `responsive-workspace` journey measures actual bounds/text at 700 x 500,
1100 x 900, maximized, and available host widths 959/960/961, then exercises
mouse/keyboard People resizing, minimums, all-facts ordering, anchored scrolling,
long/missing values, bounded prose, resize/reopen balance and
search/clear restoration. `responsive-draft-navigation` adds a real
protected compact-overlay rejection; `responsive-team-history` retains the
700/1100 rendered attributed-warning and frozen-history matrices. The nine
ordinary desktop journeys remain on 1024 x 768 without display changes.
The separate disposable hosted job prepares only an advertised, driver-tested
1920 x 1080 / 32-bpp / 96-DPI mode and verifies actual native capacity before
launch; prerequisite failure never skips or shrinks the matrix. Explicit
10,000-Person UI scale stays separate and reuses that preparation.
These are implemented assertions, not a
claim that hosted acceptance has run for this candidate; compiled/invisible
local checks do not prove these rendered numeric choices.

## Team context and history

Person notes are the main reading/writing surface. Current inherited Team context
is a clearly separated secondary section that is easy to expand. Preserve the
distinction between notes owned by the selected Person and notes inherited from
every formal management ancestor.

Keep source attribution and review state understandable. Relevant warnings must
be visible even when the detailed context is collapsed. Selecting an ancestor's
context leads to its owner's existing review/editing workflow; it does not turn
inherited writing into an editable part of the selected Person's note.

Put structured profile history, field confirmations, source observations, and
Historical team context behind secondary History access. They must remain
available without occupying the main path to everyday notes.

Preserve [manager-owned context](adr/0003-manager-owned-team-context.md), frozen
historical captures, and all current-versus-historical distinctions. Do not
silently hide review-needed writing, transfer notes to replacement Managers, or
rewrite history as part of this layout change.

### Implemented owned-Team and secondary evidence slice

Owned Team notes now reuse the Person ongoing/Other interaction, including
explicit ambiguous choice, stable owner/scope/GUID preferences, Person-level search,
Read-first existing notes, direct new-note editing and unavailable-choice
guidance. Designating a Team note never filters inherited context or mutates
writing. Preference updates preserve the adaptive host's pane proportions.

Person writing remains first. All active formal-ancestor Team notes remain in a
separate expandable context section. Attributed review warnings for inherited
and owned Team notes stay outside collapsed details/Other notes. Following an
inherited note validates its current applicability and opens the exact owner's
existing review/edit workflow; failed or retained independent writing rejects
that navigation without replacing its editor.

History starts collapsed and retains the structured Profile timeline, field
confirmations, source observations and frozen former-chain writing. Current
inheritance and frozen owner identity stay distinct in ordinary reading and
grouped search evidence.
The same surfaces live within the existing wide/compact adaptive host; headers
wrap and Markdown retains its 600-DIP reading limit. Existing title/Markdown
autosave, retry/discard, archive/restore and external-change protections remain.

Current context keeps readable ancestor attribution outside its collapsed
details as well as the attributed review warnings. Full-width native disclosures
align their headings with the content; History uses the same typography and
bounded prose rather than nested boxes. Owned, inherited and frozen Markdown
all grow within the one Person reading scroll. Its reserved scrollbar gutter
keeps fact slots stable when populated and empty notes have different heights.
This does not change the separate People browsing bookmark or measured range.

Historical captures use a concise local capture date and former Reporting chain,
with a visible reminder that locally known writing is not proof of its state at
the actual change time. Each capture has a collapsed **Capture details**
disclosure for complete transition evidence, observations/recordings, batch
identity and frozen note IDs, versions and update timestamps. Its read-only text
can be selected and copied. These are capture metadata, not Team-note content.
Each frozen note has a separate ruled reading section with its title, former
owner and review state when captured outside that disclosure. Technical evidence
is not repeated in the capture-count summary or note headings. Historical search
opens the Person; ordinary History exposes the immutable capture/note sections. Expanding evidence
does not replace writing or introduce a second reading scroll.

Workflow and real-file regressions cover secondary inheritance/navigation,
durable Team designation, preference failures/nonmutation and retained drafts.
The existing hosted Team/history journey adds actual ongoing/Other, collapsed
warnings, protected owner navigation and current/frozen evidence assertions at
700 x 500 and 1100 x 900. These are implemented assertions, not a claim that
hosted acceptance has run for this candidate.

## Startup and remembered view

Within the reopened Workspace, restore the last available, non-archived Person
and the exact last-viewed note when available, including a secondary note. This
explicitly supersedes the earlier interview suggestion to always show the ongoing
note on startup. A secondary note remains identifiable and the ongoing note
stays easy to reach. If that Person is available but their exact remembered note
is not, select the Person and show explicit note-recovery feedback without
silently opening another note or selecting a different manager.

When no valid Person can be selected, use the hierarchy fallback below. Restore
only available, validated data; a remembered selection is not permission to
reactivate archived data, create replacement records, or conceal a failed
Workspace reopen.

Remembered view preferences do not imply restoration of unsaved drafts or a new
draft-recovery system. Preserve the existing save/navigation/restart safeguards.

### Implemented hierarchy fallback

These requirements supersede the earlier search/Favorites-first starting view
when no valid Person is selected. Shared observable People navigation implements
the hierarchy fallback and valid-Person, missing-note recovery. The behavior
and this documentation must reach the default branch together; this records
implementation, not hosted acceptance of an unverified candidate.

Preserve a valid current selection or remembered Person before considering the
fallback, regardless of hierarchy position or report count. Deliberately
browsing an available Archived person remains valid navigation and must not be
replaced; an archived remembered Person is not automatically restored.
If an all-archived Workspace reopens unselected and accepted Import or refresh
later makes its remembered Person current again, restore that Person before
considering a hierarchy candidate. Restore an available exact note in Read mode;
an unavailable exact note retains recovery without either owned-note default.

Apply the fallback after successful, validated Workspace opening or creation,
including reopening without a valid remembered Person, the first and subsequent
accepted imports, and data refreshes that leave no valid Person selected.
Cancelled or failed operations do not trigger it. Never select from a previous
Workspace to disguise a failed reopen.

Choose among current, non-archived people in the Imported population:

1. Find managers with at least two current, non-archived Direct reports known to
   this Workspace. Reporting descendants at greater depths and people outside
   the Workspace do not contribute to this threshold.
2. Choose the qualifying manager with the fewest manager links to a reporting
   root across all branches. Roots have depth zero; skip single-report ancestor
   context even when it leads to many Reporting descendants.
3. Break equal-depth ties using the tree's displayed-name ordering, including
   Preferred name, then case-insensitive Person email for identical-name ties.
   Do not prefer larger teams or depend on import order.
4. If no manager meets the threshold, choose the shallowest current Person with
   the same tie-break. If there are no current people, leave nobody selected and
   show the purposeful search/Favorites starting view, not a disabled profile.

Reveal the chosen tree row, expand its ancestors and scroll it into view. Open
the normal View-mode Person profile with ordinary ongoing-note defaults and
existing designation/choice rules, without creating replacement notes. Preserve
editing/navigation safeguards. Do not switch away from Import or clear an active
search to expose an automatic selection; reveal the row when ordinary People
browsing resumes. Search highlighting alone remains non-navigating.

Automatic fallback and valid-Person, missing-note recovery are in-session
selections, not permission to replace the saved Person/note destination.
Preserve unavailable-destination feedback, remembered preferences and all writing
until deliberate navigation replaces the remembered destination. A hierarchy
fallback must not hide the reason a remembered destination could not be restored.

### Implemented exact-view restoration

The shared observable People navigation now retains the last valid destination.
Successful existing-only reopening resolves that destination against validated
current Workspace data before presenting a Person. Existing secondary Person
and owned Team notes override their ordinary ongoing default and reopen in Read
mode. Other notes remains exact; search deliberately returns to ordinary
Person/ongoing reading. Open ongoing note remains independently available.
Same-Person navigation and compact/wide transitions do not substitute a different
note or write over remembered pane proportions.

Version-1 app-local WorkspaceSettings accepts optional `lastView` on each
canonical, case-insensitive Workspace entry. It contains stable Person email;
note destinations additionally identify source, owner email and existing GUID.
Frozen Team destinations also identify the historical capture GUID. Resolution
uses current notes, current formal inheritance or the specified frozen capture,
not title, list order or a later current note with the same GUID. A Person-only
destination is valid when no note was selected. No synchronized schema changes
or unsaved-buffer persistence are involved.

Unavailable/archived Persons or notes leave the remembered preference and all
writing intact. The UI explains the failure and selects the still-valid remembered
Person without replacement writing, or uses the hierarchy fallback when no
Person is valid. First use and absent view preferences use the same hierarchy
rule; an empty current population retains the purposeful search/Favorites start.
Neither automatic path rewrites the saved destination, creates records or
unarchives anything. Failed Workspace reopen never attempts selection restoration
or creates a missing folder.

All preference writes preserve ongoing choices, pane proportions, other
Workspaces and the successful startup folder. Atomic publication and explicit
read/write/version/identity errors retain prior durable values. A failed view
write does not remove valid in-session reading or claim that it was remembered;
deliberate destination selection retries it. Existing profile Save/Discard/Stay,
independent note drafts, external-change checks, safe close and safe restart
remain in force, including settings-driven reopen.

Real-file tests exercise exact secondary reopen/rename, owner/context identity,
unavailable targets, compatibility, failed preference publication and retained
writing. Existing Person-note, Team/history and search journeys reuse their
scenario-local settings and repeated launches for exact GUID/Read-mode reopen
and invalid-target recovery. Responsive Team reopen retains the 700/1100 matrix.
These are implemented assertions, not a claim that the final candidate's hosted
lanes or the overall #57 joint delivery are complete.

## Scope and implementation decisions still required

The intentional behavior additions are ongoing-note designation, remembered
Person/note selection, remembered proportional pane sizing, hierarchy-based
fallback selection, and valid-Person, missing-note recovery. Everything else must
preserve the existing ownership, import, editing, synchronization, history, and
data-safety contracts.

The concept images illustrate reading and searching at wide and compact sizes.
They are not pixel specifications or proof of working responsiveness. Incidental
mockup icons, sample content, or earlier drawings' invented Groups/Organizations
navigation are not new features.

Resolve these details before their dependent implementation:

- Hosted acceptance of the adaptive numeric choices above against rendered WPF,
  rather than treating compilation or a computed mode as usable-layout evidence.
- Final exact-candidate hosted acceptance of remembered secondary-note reopen
  and unavailable-target recovery alongside the existing safety journeys.

Visual research inspected a running isolated sample Workspace at normal and
maximized sizes, including profile view/edit and note reading. Minimum-size
inspection was not completed reliably. Compact layouts are approved concepts,
not observed behavior of the current application.

## Delivery boundary

This documentation is a planning baseline, not completed implementation or
permission to merge. Follow the
[documentation handoff contract](agents/documentation-handoff.md): retain its
focused source commit on a pushed, unmerged branch, establish the integration
owner/branch before implementation, and deliver these design documents with the
matching behavior.

The producing session returns the immutable source/base commit record after
pushing and verifying it. A later spec and every implementation ticket must carry
that verified record; do not substitute a narrative reconstruction of this design.
