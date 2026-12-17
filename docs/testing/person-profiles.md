# Person profiles, reporting and editing

[Testing index](../testing.md)

Read this for Person category/reporting facts, whole-profile editing, Manager-owned Team names, photos and profile Copy assertions.

Related guidance: [Person-text submission](person-text.md), [independent note writing](note-writing.md), [reading layout](person-reading-layout.md), and [required native selections](required-desktop-scenarios.md).

## Profile editing and cancellation

Ordinary profiles use `BeginProfileEdit`, staged text/Manager/photo operations,
and explicit `SaveProfileEdit` / `CancelProfileEdit`. `ProfileEdit` exposes the
person-scoped immutable baseline and complete draft. `TryLeaveProfileEdit`
observes Save / Discard / Stay for actions abandoning a profile. Person browsing
instead retains each owner's complete draft. Profile Cancel clears only that session, never independent note or
quick-action failures. Unsaved profiles block safe close and updater restart.
Person More actions require confirmation before the same profile leave decision
and apply archival/reactivation immediately through `EditPersonArchived`, not as
profile-draft fields. Cancellation preserves the draft and saved history; Stay
and rejected leave-save retain the owner. Profile Discard never clears note drafts.

File-backed profile-session cases cover complete publication and reopening,
Cancel nonmutation, real locks and missing photos, Manager/history consistency,
independent quick changes, same-record/different-field stale saves and retries,
previously incorporated delivery and unrelated-person delivery. Save revalidates
persisted data even without an explicit view refresh.

Rejected profile Save observes the actual typed `Failed/NotCommitted` local
state and visible noncommit error, while retaining owner/draft/destination and
available-browsing assertions. Successful Import discard observes the removed
discard action and disabled Apply, not a global success phrase masked by an
independent local-storage fault. That fault must remain until explicit recovery.

The profile navigation scenario enters Edit, stages a value, and exercises the
real Save / Discard / Stay decision, including a locked-file leave-save failure.
Completed rejection requires concrete failure feedback, a closed leave dialog,
enabled profile Save controls, retained owner/value, and pending unsaved-draft
activity. It must not require Ready while that rejected draft is still retained.
Accepted profile Discard refreshes both the displayed values and status/activity
before successful navigation: Ready only when no independent writing remains.
Discarding a profile while a Person/Team note failed must retain pending activity
and that note's owner/editor until its own deliberate discard.

Ordinary reading does not construct or clear the hidden whole-population Manager
picker. Actual profile Edit and retained-owner restore still build all current
choices with the exact current draft/base; visible editing continues through
the existing refresh path, without a stale cross-head cache. Staging and Cancel
retain their original relationship/history semantics.

## Categories and reporting

Person-category cases use the real workflow through
`WorkspaceViewModel.GetRelationships` and `IApplicationWorkflow`, including
`PersonCategory.IsDefault` (`true` for `Employee`, `false` for `Vendor`),
leading-prefix/fallback rules, unrelated names/titles, accepted navigation,
archival/reactivation and rejection.
Real-folder cases reopen categories and default-category flags and accept
delivered People while retaining private context and note writing. Layer 3
`OrgExplorer.Desktop.Tests` (`ResponsiveLayoutAndSearchTests`,
`MainWindowStructureAndBindingsTests`) owns compiled-XAML Employee/Vendor badge
presence/absence and heading Tab order: default-Employee badge omission
(collapsed container, cleared text and accessible name, excluded from layout,
keyboard focus, and `ProfileHeadingRow` Tab stops across active/archived
profiles, inline editing, narrow archived panes, and cleared selection)
alongside visible, accessible non-default `Vendor` badges,
heading-to-badge-to-Preferred-name Tab stops, and anchored geometry across its
7-size compact/wide matrix (`684x461` through `1920x1040`). Hosted native
journeys (`smoke-profile-and-pixels`, `smoke-notes-search-and-refresh`,
`smoke-responsive-layout`) cover rendered profile reading, inline editing, live
peer refresh, and physical keyboard/focus behavior on hosted Windows rather
than dedicated category-badge UIA assertions; Layer 3 headless checks do not
establish hosted pixel or physical keyboard evidence.
Reporting-summary cases use that same public profile query for independent
12/9/3 mixed graphs with Employee and Vendor roots, explicit single-category
zeros, accepted moves/imports, rejection, archival/reactivation and visible-subset
independence. The 12,000-report wide and 1,024-level deep cases prove uncapped
counts, not either separate scale suite or a latency SLA. Real-folder cases
reopen current counts and refresh selected profiles/ancestors while retaining
private context and note writing. Layer 3 `OrgExplorer.Desktop.Tests`
(`ReportingTreePresentationTests` —
`Live_preferred_name_refresh_preserves_manual_divider_pause_and_reporting_structure_shows_category_counts`)
verifies compiled reporting-summary presentation (`ReportingStructureSlot` and
`ReportingStructureValue` mixed employee/vendor descendant counts and leaf
omission) alongside `ReportsSection` compact-vs-wide visibility without showing
a native window. Hosted native smoke (`smoke-profile-and-pixels` and
`smoke-responsive-layout`) covers native reporting-tree and Manager navigation
on hosted Windows without dedicated reporting-summary UIA assertions.

An independent invisible-window fixture checks reports and their count are
hidden when empty and during wide tree browsing, but visible when populated in
compact mode or search. Report selection still opens its exact Person; opening
the temporary People overlay does not change the report bounds or content extent.
The native profile journey uses the tree for wide report navigation, while the
note journey retains visible report-list navigation during search.
The independent tree fixture measures the real collapsed/expanded chevron and
requires identical toggle bounds and label indentation. Real selection providers
must open only the accepted Person's immediate reports, preserving other branches
and deliberate collapse. Search/clear reveals the accepted selected branch;
failed note writing rejects another selection without expanding that destination.
These are compiled wiring/measurement checks, not rendered acceptance.

## Manager-owned Team names

Owned Team-name cases extend these same profile-session seams: explicit set,
rename, clear and Cancel; current-direct-report eligibility and commit-time
rechecking; dormant/reappearing labels; private Import rejection/preservation;
and exclusion from Profile changes and frozen Team context. Real folders cover
visible/dormant reopening, archival restoration, direct delivery, stale saves,
actual writer/selector locks and retained independent note writing. Layer 3
`OrgExplorer.Desktop.Tests` (`ProfileEditingAndCopyTests`,
`ResponsiveLayoutAndSearchTests`, `MainWindowStructureAndBindingsTests`) checks
the compiled Team-name fact slot, owner attribution, and owner-only editing
without showing a native window; these compiled checks do not establish native
tooltip opening or physical pointer/keyboard acceptance.
The first label's placement accounts for the existing one-DIP border, eight-DIP
padding and four-DIP slot margin; actual compiled layout must pass that same
predicate while a later row or column must fail.
The existing invisible profile-refresh check also loads the compiled owned-name
template, verifies its accessible text/owner and placement-target tooltip binding,
and drives eligible Save plus ineligible `Not set` through real compiled controls.
It never opens that tooltip or shows/focuses a native window.
The archival fixture settles its preceding Team-note autosave before entering
profile edit; otherwise that later save can disable the new focus destination.
Its invisible replay observes the real timer/save and enabled logical entry.
Team-name reading discovers its segment inside the existing bounded observation,
including regeneration after Cancel/resize; missing or wrong values still fail.
The compiled replay uses the actual 700 x 500 editor, focuses/brings its owned
input into view, then cancels and lays out at 1100 x 900. Its segment peer must
belong to the current visual subtree: a cached peer for a detached TextBlock
cannot pass. Team-name updates retain generated segment controls and update
their attributed values in place, including when a neighbour is renamed,
cleared or restored, instead of disconnecting cached peers during a partial
path change or no-change refresh.
Inherited-name cases assert exact ordered labels and independent owners through
the same workflow and real-folder seams: duplicate names, unnamed gaps, dormant
owners retaining ancestor context, final imported graphs, refresh with retained
writing, and unchanged frozen Team-note evidence. Layer 3
`OrgExplorer.Desktop.Tests` (`ProfileEditingAndCopyTests`,
`ResponsiveLayoutAndSearchTests`, `MainWindowStructureAndBindingsTests`) owns
the compiled-XAML Team-name contracts without showing a native window: exact
segment and non-focusable ` > ` separator order, distinct duplicate owner
attribution (`HelpText`), focusable Tab-stop segments with segment-only
`Copy value` context-menu bindings and `IInvokeProvider`, inherited read-only
context, live attributed peers through rename/Save/Cancel/resize/clear, and
owner-only `TeamNameEditor` visibility/bounds across the 7-size responsive
matrix (including non-manager and archived omission). Physical pointer/keyboard/
context-menu Copy, hand cursor, hover tooltip, OS clipboard lock rejection, and
clipboard equality are exercised on ordinary profile fields in hosted
`smoke-profile-and-pixels`.

## Durable saves and held navigation

The #93 path adds format-3 Person/profile/Preferred-name/favorite/archival/photo
and Manager saves through those same seams. `SqliteWorkspaceTests` checks exact
durable reopen, complete rejection for missing photos and eligibility loss,
independent writing, duplicate Team-name owners/unnamed gaps/dormant labels,
frozen former-chain notes and retained resources. Actual SQLite writer/file
locks cover browsing during a pending profile and failed-save retry. Separate
owner drafts and newer generations remain unsubmitted until explicit Save;
Cancel is owner-scoped. No private-table assertions or synchronization proof
are used.

Layer 3 `ProfileEditingAndCopyTests` in `OrgExplorer.Desktop.Tests` also drives
compiled profile/Preferred-name editing, real Person switches, and a held
explicit Save, then reopens exact values and decoded photos without showing a
native window. Its compiled Preferred-name/browse/Save/favorite replay requires
both note surfaces' accessible `ItemStatus` to agree with the real idle/safe-close
state: completed independent saves cannot leave stale global Pending text,
while genuine unsubmitted writing remains retained and pending after favorite
success. Lower-tier PR tests assert deterministic held-save browsing causality
(browsing succeeds and independent readers see the original profile while the
SQLite writer is held, then exact committed values and photos after release)
rather than a 2-Person PR 1,000-ms Save p95 gate; blocking 21-sample profile
Save p95 gates live exclusively in 10,000-Person
[scale verification](scale-verification.md#separate-scale-commands-and-results)
(`<= 1,000 ms` non-UI SQLite, `<= 1,500 ms` native WPF). Native profile edit,
Save/Cancel, photo pixels, Preferred-name popup, and process reopening run in
`smoke-profile-and-pixels`.

## Compiled profile and Copy assertions

Layer 3 `ProfileEditingAndCopyTests` in `OrgExplorer.Desktop.Tests` owns the
headless compiled-XAML profile, header, combined-name, Team-name, LinkedIn-link,
and Copy contracts on the shared STA `Application` fixture without showing a
window or creating a native HWND. It verifies that the nine fixed profile Copy
targets accept focus and Tab navigation and expose an accessible copy action,
while absent values disable Copy value and expose neither the hand cursor nor a
copy hint. For LinkedIn, it verifies that a populated saved URL renders as a
single-line ellipsized, keyboard-accessible Hyperlink whose primary click,
Enter, Space, and UIA Invoke open the configured browser through the validated
workflow seam without copying or showing a separate Open LinkedIn button in read
or edit mode, while absent values retain a non-interactive neutral dash. It also
observes note content immediately at profile Save completion,
proving both clean delivery refresh and dirty-note retention, and drives
controlled-clipboard Copy feedback through an injected `TimeProvider` (visible
at 1,999 ms, cleared at 2,000 ms) with zero wall-clock sleeps. Actual physical
Tab/context-menu Copy, hand cursors, tooltips, and OS clipboard lock rejection
remain in hosted `smoke-profile-and-pixels`.

It also exercises labelled Manager and Office in the anchored header, joined
building/room values and partial/missing Office data, with Department in a
labelled facts slot. Header context fits the existing photo height at
minimum/ordinary/wide sizes while saved-Manager navigation remains anchored
during profile editing. Full building/room Copy and profile-search targets remain
separate; Department follows the facts grid's stable missing-value policy.
The same real-control check saves multiline header values, bounds their visible
height while retaining full text/tooltips/automation names, and requires Office
automation-peer traversal to follow building then room. Hosted adaptive reading
also checks that Office traversal order.
Compact-state fixtures also cover line breaks in saved Directory/Preferred names
and populated archived profiles. Both the invisible native-client allocation
check and hosted minimum-window keyboard journey retain full saved names, the
visible Archived Person marker, existing actions and usable dirty editors.
Combined person-name displays (`Preferred name (Directory name)`, cleaning only
balanced parenthetical groups from the directory portion and omitting empty or
case-insensitive equivalent suffixes) are verified across workflow projections
(`PersonAttributeTests`), real-folder SQLite reopen/snapshot refresh
(`PersonAttributePersistenceTests`), Layer 3 `OrgExplorer.Desktop.Tests`
compiled-XAML bindings/raw `Directory name` Copy/raw `Preferred name` editing/
primary-name-key avatar initials/archival chrome
(`MainWindowStructureAndBindingsTests` —
`Combined_person_name_displays_raw_directory_copy_primary_initials_and_archival_chrome`,
with multiline/long combined headings and `Vendor` header bounds in
`ResponsiveLayoutAndSearchTests`), and hosted `smoke-profile-and-pixels` /
`smoke-notes-search-and-refresh` rendered `ProfileHeading` checks.
Edit-only whitespace is reclaimed rather than shrinking controls; this includes
the taller Directory-name editor when its saved value contains a line break.
These stored-relationship fixtures also require Manager's tooltip to retain the
full caption and email, including `Last stored:` and an archived-manager qualifier.
Archived reading also covers the 408-DIP minimum Person allocation, retaining
the full visible marker beside Email and all identity actions without increasing
the photo-height header. The real compiled divider and hosted drag both exercise
this reading state; Email retains its full Copy/tooltip value when ellipsized.
Its inline profile check measures paired fields at wide widths and stacked fields
at the minimum Person allocation, then covers 700 x 500, 1100 x 900 and wide
content. It requires enabled, Tab-accessible, readable-width fields without
horizontal page overflow, notes below the form, and identity/Save/Cancel remaining
anchored during scrolling. Logical entry/Cancel focus, routed field Enter and
retained staged text are also checked without creating a native window handle.
Physical focus, Tab scrolling, Enter delivery and appearance still require hosted
WPF; these compiled observations cannot substitute for them.
It also dirties the profile at 700 x 500 with the real pending notice visible and
requires room for a complete labelled editor. The existing Choose/Clear buttons
share the inline edit bar rather than growing the photo column. The hosted
minimum-size profile journey repeats full keyboard traversal while that draft is
dirty. Its invisible counterpart also measures the 684 x 461 client allocation
observed inside the hosted 700 x 500 window and requires every focused editor
to fit without clipping; nominal content sizing alone is not native-window proof.
The edit bar's compiled automation-peer and hosted UIA order must follow
Choose/Clear then Save/Cancel. Wrapped photo commands must not stretch the
Save/Cancel buttons beyond their natural height.
Square, landscape, portrait and small-source compiled photo layouts must
keep the Image geometry at 144 x 144; hosted automation and pixels remain the
accessibility and visible-crop evidence.
