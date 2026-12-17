# Person workspace visual refresh

Status: all seven implementation slices (#71, #72, #76, #77, #73, #75 and #74)
are implemented together on the #70 integration branch, including integration
review corrections. Agreed and approved in the November 12, 2026 interview.
Final complete-candidate hosted functional/installer evidence and whole-pass
actual-WPF/reference owner review are still pending. Implementation is not
hosted or visual acceptance; no such acceptance is claimed.

## Purpose and precedence

The later [reliable-save design](reliable-nonblocking-saves.md) supersedes
canonical-file/direct-edit and pending-navigation/non-overridable-close
assumptions, not the reading hierarchy, owner-attributed Team names or complete
Historical capture disclosure/copy and responsive size matrices here.

The existing functionality and improved navigation are valuable, but the
rendered application remains substantially unlike the chosen calm, modern
Windows mockups. This pass must improve the actual appearance throughout the
application, not merely rearrange controls or pass functional tests.

Keep the original mockups' visual character, with freedom to improve their
composition. They are not mandatory pixel-for-pixel layouts. Continue native
Windows .NET/WPF as established by
[ADR 0005](adr/0005-native-windows-dotnet.md); do not introduce a web UI or
framework replacement.

This design supersedes the visual decisions in [ui-design.md](ui-design.md)
where they differ, specifically:

- Put facts above full-width notes in both wide and compact layouts, rather
  than putting a narrow profile column beside notes.
- Show all ordinary facts by default, rather than hiding populated fields
  behind More details.
- Save Preferred name explicitly rather than autosaving it during typing.
- Use one folder-picker-and-open action in Settings rather than an editable
  pending Workspace path with separate Choose folder and Open buttons.
- Keep identity visible while the facts and note reading content scroll.

The later [Person-level search amendment](ui-design.md#person-level-search)
supersedes this pass's exact-destination search and focus-only query Enter.
Grouped results and ordinary-profile activation are implemented in #107;
#108 adds highlighting, query-field keyboard input and accepted clear/reveal/focus.
Exact-candidate hosted evidence belongs to
[integration PR #109](https://github.com/geevensingh/org-explorer/pull/109).

The existing ongoing-note, exact-restoration, ownership, import, profile-draft,
external-change, history, and storage-safety contracts remain the baseline.
This plan does not complete or validate the separate, inherited source
integration currently staged in the preview worktree.

## Visual references and how to read them

All pictures are concepts using fictitious data, not screenshots of implemented
WPF or evidence that a layout works. Written decisions below take precedence
over incidental drawing errors. References showing alternatives approve only
the identified panel, not the entire comparison board.

![Consolidated Person reading direction](images/visual-refresh/person-reading.png)

The reading reference establishes hierarchy, compactness, facts-over-notes,
quiet chrome, and section alignment. Sample text, exact dimensions, icon
placement, and a drawn Favorite star's state are not substitutes for real
application state or accessibility behavior.

| Reference | Approved part and purpose |
|---|---|
| [Compact People](images/visual-refresh/compact-people.png) | Panel A: left trigger and left flyout. Its obscured facts are not a replacement for the fixed facts grid. |
| [Search destinations](images/visual-refresh/search.png) | Visual reference only; the later Person-level amendment replaces exact-destination activation. |
| [Settings](images/visual-refresh/settings.png) | Final grouped page with a displayed current path and one Open Workspace action. |
| [Profile editing](images/visual-refresh/profile-edit.png) | Panel A: inline form, not a dialog. Extra sidebar search, row icons, and country/state dropdowns are drawing artifacts, not requirements. |
| [Preferred name](images/visual-refresh/preferred-name.png) | Compact anchored editor and retained-input failure state. Outside-click cancellation follows the explicit decision below. |
| [Operational notices](images/visual-refresh/status.png) | Quiet normal state and concise global-problem notice. Incidental sidebar categories and depicted control enablement do not redefine navigation or safety. |
| [Scrolling](images/visual-refresh/scrolling.png) | Panel A: identity stays; facts and notes scroll together. The Workspace chevron is not approved. |
| [Paragraph measure](images/visual-refresh/note-measure.png) | Panel A: full-width section structure with bounded prose. |
| [App icon](images/visual-refresh/app-icon.png) | C1 only: clean Person-reference card. C2 and the previously rejected branch/monogram directions are not approved. |

These are not permission to add Groups/Organizations/department navigation,
a Workspace dropdown, a second search field, new profile attributes, or new
note-management features.

## Shared visual system

Use the chosen calm Modern Windows direction consistently, including Settings,
forms, errors, note controls, secondary context, and history:

- Readable Segoe UI typography, clear name/section/body hierarchy, and consistent
  rendered-Markdown typography. Do not shrink compact-mode text to make it fit.
- Near-white surfaces, restrained blue accents, subtle selection, light
  separators, and fewer heavy borders or generic boxed-control collections.
- Compact but comfortable spacing, aligned labels and actions, and purposeful
  whitespace rather than large empty placeholders.
- Consistent primary, secondary, icon, hover, keyboard-focus, disabled, and
  error states. An icon-only action still needs a meaningful accessible name.

This is not a request for a dense administrative form, decorative dashboard,
or a separate visual language for every control.

## Everyday toolbar

*December 5, 2026 amendment (implemented): supersedes the earlier toolbar
Workspace-name label, left-side save-status placement, and tooltip-free
healthy/saving states.*

*December 7, 2026 amendment (approved design; implementation and hosted
verification pending): adds a second fixed-footprint, non-interactive
Synchronization status icon beside Local save so waiting-to-publish, active
synchronization, and local-only (unconfigured) states are visible before user
actions or exit; moves divergence warning ownership to the Synchronization
icon; and surfaces Import preview validation via the toolbar activity spinner
plus an inline status line inside the Import view.*

Use one compact row containing local search filling the available horizontal
space, two adjacent fixed-footprint status icons immediately to the left of
Settings (**Local save** on the left, **Synchronization** on the right), and a
small gear-labelled Settings action:

- Wide: `[Search local information] [Local save icon] [Sync icon] [Settings]`
- Compact: `[People] [Search local information] [Local save icon] [Sync icon] [Settings]`

Omit the Workspace folder-name label from the everyday toolbar; the Workspace's
full copyable path (and `No Workspace open` state) remains in Settings for
orientation. Both status icons are non-interactive—neither is a switcher,
button, dropdown, or keyboard tab stop. Back/Forward Person navigation is not
part of this amendment and remains a separate future feature.

Search has a magnifier, an empty-state hint such as "Search here...", and a
clear action when populated. Keep one search field, not a second one inside
People. Compact mode adds the People trigger on the left.

### Fixed-footprint Workspace save-status icon (December 2, 2026; amended December 5 & 7, 2026)

*Status: December 5 baseline implemented; December 7 amendment approved design
(implementation and hosted verification pending).*

Reserve a fixed 20×20 slot immediately to the left of the Synchronization
status icon so state changes never shift the search bar, status icons,
`Settings`, or workspace content at wide or compact (700 px) sizes. Scope this
icon strictly to **local save, local workflow activity, and local Workspace
availability** (not external-folder synchronization errors or divergence):

| State | Visual | Hover tooltip |
|---|---|---|
| Healthy & saved locally | Quiet muted checkmark | Concise confirmation (e.g., `"All local changes saved"`) |
| Local save pending/committing (including note autosave from first keystroke through durable SQLite commit, favorites, archival, profile/Preferred-name saves) or already-open Workspace validation / reconciliation / Import preview validation / Import apply in progress | Subtle animated spinner | Concise activity description matching the active operation (e.g., `"Saving locally..."`, `"Reconciling local saves..."`, `"Validating local Workspace..."`, `"Validating Import preview..."`, `"Applying reviewed Import..."`) |
| No Workspace open, or explicit edit (`Edit profile` / `Preferred name`) has unsubmitted changes waiting for `Save` | Blank reserved slot (never claims unsubmitted edits are saved) | None |
| Local saving stalled (>3 s), failed, indeterminate, or recovered with retained unsaved drafts; or open Workspace unavailable/incompatible | Warning / error icon | Concise explanation of meaning/cause |

While `Preview import` validates an Import file (which holds the local workflow
gate), show **both** this toolbar activity spinner (`"Validating Import
preview..."`) and a concise inline status line inside the Import view until
validation completes.

Dedicated Workspace opening and creation replace Explorer chrome with the
centered opening view ([workspace-opening-design.md](workspace-opening-design.md)),
so this toolbar icon covers already-open Workspace work rather than opening
progress. External-folder synchronization failures and divergence belong on the
adjacent Synchronization status icon (and the unified infobar / Settings), so
this local icon reflects local SQLite/draft health without displaying twin
warning triangles side-by-side during divergence. Retain a meaningful
screen-reader accessible name on the indicator in every state, including when
the reserved slot is blank and tooltip-free.

### Fixed-footprint Synchronization status icon (December 7, 2026)

*Status: approved design; implementation and hosted verification pending.*

Reserve a second fixed 20×20 slot immediately to the right of the Local save
icon (immediately left of `Settings`), non-interactive and excluded from
keyboard tab stops, so background synchronization and publication status are
visible before the user switches Workspaces or closes the app without adding
toolbar text or shifting layout.

Use a **folder / sync-arrows motif** (never a cloud glyph), keeping **published
to this computer's synchronization folder** visually and verbally distinct from
external provider delivery to other computers ([ADR 0008](adr/0008-local-transactions-independent-sync.md)):

| State | Visual | Hover tooltip |
|---|---|---|
| **Published** (folder configured, latest local revision published, idle, healthy) | Quiet muted sync-folder checkmark | `"Published to synchronization folder (delivery to other computers depends on your sync provider)"` |
| **Waiting to publish** (folder configured, committed local changes or pending Join waiting for next 60 s cycle, idle, healthy) | Muted sync-folder with ellipsis (`…`) | `"Saved locally — waiting to publish to synchronization folder"` |
| **Actively syncing** (`Publishing`, `Adopting`, manual `Sync now`, or folder `Configure`/`Join` immediately; automatic periodic idle `Checking` only after lasting > ~1 second) | Blue animated circular sync arrows (`#0969DA`) | Phase-specific (e.g., `"Publishing to synchronization folder..."`, `"Adopting incoming Workspace version..."`, `"Checking synchronization folder..."`, `"Configuring synchronization folder..."`) |
| **Not configured** (open local SQLite Workspace, `Folder` is null, not actively configuring—including after a failed Configure/Join attempt that left `Folder` null) | Muted/dimmed slashed sync-folder glyph | `"No synchronization folder configured — changes stay on this computer only"` |
| **Sync warning / error** (configured folder with non-diverged synchronization error, or diverged Workspace versions) | Amber warning triangle/badge (`#8A3B12` on `#FFF4DC`) | Concise cause (e.g., `"Synchronization failed — local edits still save. Open Settings for details."` or `"Workspace versions diverged — edits paused. Review versions in Settings."`) |
| **No Workspace open** (or open Workspace unavailable / unsupported) | Blank reserved 20×20 slot | None |

Key behavioral boundaries for the Synchronization icon and related background work:

- **1-second grace period for automatic idle `Checking`:** Periodic 60-second
  checks that complete quickly while idle do not flash the spinner. Spin
  immediately for `Publishing`, `Adopting`, manual `Sync now`, and folder
  `Configure`/`Join`, and spin for automatic `Checking` only if it continues
  past ~1 second.
- **Independent of unsubmitted explicit drafts:** While `Edit profile` or
  `Preferred name` has unsubmitted changes, Local save blanks as before while
  the Synchronization icon continues reporting the committed local state's
  actual publication status.
- **Failed Configure/Join with `Folder` still null:** Keep the toolbar icon in
  **Not configured** (not amber Warning); the failed attempt surfaces in the
  dismissible amber infobar and Settings.
- **Unconfigured Settings summary and clean local exit:** When `Folder` is null,
  Settings → Synchronization reports `"No synchronization folder configured.
  Changes stay on this computer only."` (with any Configure/Join error beneath
  it), and normal exit closes cleanly once local work is committed without an
  unpublished-changes confirmation prompt (see [ADR 0008](adr/0008-local-transactions-independent-sync.md)
  and [workspace-format.md](workspace-format.md#close-and-determined-exit)).
- **Accessibility:** Retain a meaningful screen-reader accessible name on the
  indicator in every state, including when the reserved slot is blank.
- **Existing specialized surfaces unchanged:** Update downloads/verification/safe
  handoff remain in the soft-blue top infobar, Workspace opening remains in its
  dedicated centered Opening view, Reporting-subtree expansion remains in its
  inline People progress/cancel bar, and non-blocking startup update checks and
  background People search refresh remain quiet in Explorer.

Remove permanent Ready/validated/saved rows, inactive Retry/Discard controls,
and healthy-work notices from ordinary reading and editing. Stalled (>3 s) or
failed saves, stale data, errors, available recovery actions, and Team-note
review warnings must remain unmistakable.

## Person identity and facts

### Anchored identity

Use a flat identity band with a circular photo or initials placeholder,
the primary name and its Preferred-name pencil, role, email, labelled content-sized Manager
navigation and a compact labelled Office line, and
right-side Favorite, Edit profile, and More actions. Do not retain oversized
rectangular missing-photo furniture, repeated name rows, or an empty
Preferred-name paragraph.

The November 14, 2026 photo-size amendment (#81) supersedes only the earlier
compact photo sizing. The native control implements this amendment; this is not
a claim of hosted rendered verification or owner visual acceptance.
Permanently display the selected Person's photo in a 144-by-144 logical-unit
circle at every supported window size, following normal Windows display scaling.
Retain centered, aspect-preserving fill and the circular crop, including
enlargement of small sources; the whole source image need not remain visible.
Do not introduce a separate preview, resolution cap, warning, or image enhancement.

Use the same 144-unit circle when the photo is missing, with proportionally
larger initials. Preserve the existing initials text, colors, accessible
description, and selection behavior so choosing or clearing a photo does not
change the photo area's footprint. Preserve explicit profile Save/Cancel and
stored photo bytes, references, decoding, and accepted formats.
The accessible Image must share the 144-unit viewport, not expose oversized
pre-crop source bounds. During profile editing, keep the existing Choose/Clear
commands in the inline edit bar so a dirty draft and any failure notice still
leave usable scrolling editors at the minimum window size.
Declare photo commands before Save/Cancel to match visual, keyboard and
automation order, and retain normal Save/Cancel button heights when commands wrap.

Keep the photo on the left with identity and actions beside it. Accept the
larger anchored header's space cost without moving identity into the scroll,
shrinking text, hiding actions, or increasing the 700-by-500 minimum window.
Facts and notes continue scrolling underneath. Actual rendered coverage must
prove circular sizing/cropping, matching initials, and usable existing
minimum/compact/wide layouts; compilation alone is not that evidence.

Preferred name and Directory name remain distinct; email remains the stable,
non-editable identity. Do not infer employment or presence. Ordinary
non-archived state needs no Active badge; an Archived Person must be explicitly
identified and retain existing access/reactivation safeguards.

Keep identity visible while reading farther down the Person. Long names,
emails, Manager labels, and values must remain readable or accessible without
shrinking type or requiring horizontal page scrolling.
Bound embedded line breaks in Job title, Manager and Office display values;
retained full tooltip, Copy and accessible values must not be rewritten merely
to constrain the anchored band.
At compact widths, keep the primary name to one displayed line even when its
saved value contains line breaks, retaining full tooltip and accessible text.
Keep the unchanged Archived Person marker in a non-wrapping row beside Email,
with its full tooltip/accessible text and Email's full Copy/tooltip value retained.
Do not wrap the marker behind the actions or add another anchored row. Reclaim edit-only spacing so dirty
minimum-window profiles remain editable without shrinking the photo or controls.
Office combines building and room with a middle dot only when both are present;
one available part stands alone, and no Office data uses a neutral dash.
Retain individual building/room Copy and search eligibility, with visual,
keyboard and automation reading order all following building then room. At narrow widths,
single-line ellipsis keeps header context and actions within the existing photo
height; full values remain available through accessibility, tooltips and Copy.

### All ordinary facts, predictable positions

Below identity, use the available width for a labelled facts grid, with fewer
columns at narrower widths and multiple rows as needed. Its ordering and
column calculation depend on available width, not on which fields a Person
happens to have populated. Missing values retain their labelled slot with a
neutral dash; they are not validation errors or opportunities to repack fields.
Size each row to its own content with a compact, consistent gap. Long values
must wrap without making unrelated rows taller.

Role, email, Manager and Office already shown in identity need not repeat in the
grid. Team name is the first scrolling fact below anchored Manager; preserve
the six other labelled facts: Department, office state/province, office
country, Directory name, Alias, and LinkedIn profile URL. Use consistent
grouping/order across People. This header-context amendment supersedes the
earlier eight-slot grouping in the consolidated wide reference.

Populated, read-only profile values with a Copy value context-menu action and no
existing primary-click action also copy on primary click. This covers job title,
email, office building/number, individual Team-name segments, Department, office
state/province, office country, Directory name, and Alias.
Preserve the context menu and its full, untruncated copy payload; a Team-name
segment copies only that segment, not the whole path.

Keep these values' text-only appearance, without added copy icons. A hand cursor
and Click to copy tooltip disclose the action while retaining existing full-value
and Team-name owner tooltip information. Focused values also copy with Enter or
Space; expose the copy action and value to screen readers.

For these fields, missing or empty values are not copyable by any gesture.
Retain their neutral-dash display placeholders where applicable, but disable
Copy value and show neither a hand cursor nor a copy hint for absent values.
Primary-click, keyboard, and context-menu copying give the same brief,
non-blocking success confirmation, such as Email copied, without repeating the
copied value. Clipboard failures report failure and never claim success.

This does not add copying to the profile heading, other controls, editors,
notes/history, or the Workspace path. Manager primary-click navigation, report
navigation and existing Workspace-path copying remain
unchanged.

For LinkedIn, retain the label and show the actual saved URL as a visibly styled,
keyboard-accessible link in read mode. Primary click or keyboard activation opens
the configured browser through the existing validated launch path rather than
copying. Keep long URLs on one line with ellipsis and the full URL available in
the tooltip and accessible value. Remove the separate Open LinkedIn button in
both read and edit modes, and remove LinkedIn-specific copy gestures and context
menu actions. Copying the URL is left to the browser after opening the link.
Edit mode contains only the URL textbox; opening becomes available after saving
and returning to read mode, never against an unsaved draft or stale saved value.
Absent URLs retain the neutral dash and are not links. Preserve HTTPS validation
and existing status feedback for unusable saved URLs and browser-launch failures;
an unusable URL must never launch anything. Other fields' copy interactions are
unchanged. This LinkedIn interaction supersedes the earlier copyable URL and
separate Open LinkedIn control.

Remove More details as a gate for ordinary facts. Keep full text access and
copy-value access for copyable fields; links remain explicit actions and are
never fetched/opened automatically.
Keep Manager and Imported-report navigation, including the distinction between
the Imported population and a complete company directory. Use the People tree
for reports during wide browsing. Show the profile's reports list and count only
when nonempty in compact mode or search; opening the temporary People overlay
must not reflow the underlying profile. Never show an empty reports section.
History and provenance
remain secondary, not an extra permanent facts dump.

## Wide and compact composition

Wide mode has People beside one Person workspace. Facts sit above notes;
there is no independently sized profile-versus-notes column and therefore no
profile/notes divider. Preserve useful People-pane resizing and its remembered
wide balance. Existing stored preferences must not become invalid or lose
unrelated entries merely because an old inner-pane ratio is no longer used.

Compact mode retains the same field order and readable type, reduces facts
columns, and puts notes below them. The left People trigger opens a left-side
temporary overlay. It covers the Person viewport rather than shifting or
squeezing it. Never place the trigger and flyout on opposite sides.

*December 5, 2026 People-chrome amendment (approved design; implementation and
hosted verification pending):* omit the visible `People` pane heading in both
wide and compact modes while retaining the accessible `"People"` landmark name
for screen readers—browsing begins directly at `Favorites` / reporting tree and
search begins directly at the match count. In compact mode, omit any internal
`Close People` button (or corner `×` button) from the overlay: dismiss it by
toggling the toolbar `People` button, clicking outside the overlay, or pressing
`Escape`. Opening the compact overlay in browsing mode moves initial keyboard
focus directly into `Favorites` (when populated) or the reporting tree (search
mode continues focusing results); dismissing via `Escape` or toggling returns
focus to the toolbar `People` trigger button.

Preserve accepted/rejected navigation behavior, overlay dismissal/focus return,
and in-session tree expansion/scroll restoration. A rejected destination must
not close the panel while silently replacing retained writing.

Keep the currently supported minimum, ordinary, wide, and boundary-size
behavior as the starting contract. Do not shrink the test matrix or supported
window to make the new composition appear usable.

## Reading, notes, and secondary evidence

Facts and note reading use one main content scroll beneath the anchored
identity. Remove fixed-height, independently scrolling note-reading boxes.
People/results and genuinely bounded editing/list surfaces may retain their
appropriate separate scrolling; this is not a requirement to expand every
multiline editor or large list to its full content height.

Note sections and their headings/actions span the Person pane, while paragraphs
have a comfortable reading measure rather than stretching across a maximized
window. Align prose with its section/title. Preserve Markdown rendering and
explicit external-link behavior.

Apply the same visual system to Person notes, owned Team notes, inherited
context, and historical reading. Empty sections get compact, purposeful writing
invitations, not tall blank editors and disabled action collections. Distinguish
true emptiness from unavailable writing, ambiguous ongoing selection, and a
retained failed draft.

Do not redesign the note model. Preserve existing Read/Edit, Other notes,
ongoing choice, exact document identity, independent autosave, title editing,
archive/restore, and retry/discard protections. Preserve attribution and review
warnings even when detailed context is collapsed. Inherited/frozen Team context
never becomes the selected Person's editable owned writing.

## People and search

People uses compact one-line names, modest indentation and guide lines,
subtle blue selection, and star-marked Favorites. Do not add a photo and
job-title subtitle to every tree row. Long/ambiguous labels must retain full
identity through accessible detail and existing navigation, not silently lose
People or reporting depth.
Accepted Person selection opens that Person's immediate reports and the
ancestors needed to reveal the entry, not every descendant. Preserve other
branches and allow deliberate collapse after selection. A rejected destination
must not expand. Collapsed and expanded chevrons keep the same hit-target
position and hierarchy depth.

*December 15, 2026 Archived-people disclosure amendment (approved design;
awaiting implementation):* remove the `Show archived people` checkbox from
above the reporting tree (keeping `Imported reporting population` as a single
line) and dock a collapsible `Archived people (N)` disclosure beneath a subtle
top separator at the bottom of the People browsing pane. Hide the disclosure
completely when zero Archived people exist, and keep its expanded/collapsed
state session-only, collapsed by default, and reset to collapsed whenever the
count drops to zero. Remove the separate `"Archived profiles: N — retained, not
current org"` line, carrying `"Retained profiles, not part of the current
reporting org"` in the header tooltip and accessible help text, and match the
quiet navigation-row list styling used by Favorites. Keep the expanded list
bounded and scrollable (~220 logical units max on tall windows) with a
responsive cap on short windows so the reporting tree remains usable down to
700×500. See [Archived people disclosure](ui-design.md#archived-people-disclosure)
for full navigation, reveal, and compact-overlay rules.

Keep live search across existing profile/note information and current,
archived, and historical distinctions. Search temporarily replaces Favorites,
the reporting tree, and the archived-people disclosure; manual clearing
restores the prior browsing position and disclosure state.
Accepted activation clears search and instead reveals the chosen browsing row.
Results show one Person per email identity, with name, email, attributed sources
and a relevant excerpt. Explicit activation opens their ordinary profile through
the existing guards. Other notes and current/frozen context remain accessible
through normal reading surfaces; there is no generic Selected search context
inspector. The later Person-level amendment owns highlighting, query-field
keyboard behavior and accepted clear/reveal/focus, implemented in #108.
Complete-candidate hosted acceptance remains a delivery gate.

## Editing and keyboard behavior

### Full profile

Edit within the existing Person workspace, using a compact responsive labelled
form and clear Save profile/Cancel actions. Expose every editable field,
including empty fields, and retain photo and Manager editing. Ordinary text
attributes remain text; the concept drawing does not introduce new country or
state picklists.

This is one multi-field draft. Enter in an individual text field must not save
the whole form. Preserve explicit Save/Cancel, Save/Discard/Stay, stale-base
checks, Manager/history behavior, and independence from note/quick-action writing.

### Preferred name

The small pencil beside the primary name opens a compact single-purpose editor.

A new entry starts with the existing Preferred name, otherwise the Directory
name, otherwise empty. Restore retained drafts without replacing their text
with either saved name. Opening the editor does not assign a Preferred name.

When a Directory name is present, Save or Enter clears Preferred name if the
submitted text matches the current accepted Directory name, ignoring
capitalization and leading/trailing whitespace in both names. This applies
both to saving the unchanged default and to replacing an existing Preferred
name. Compare with the Directory name current at save time, not the name when
the editor opened. Internal spacing and spelling differences remain significant.
This comparison does not otherwise normalize stored text or change existing
validation, immutable-base or external-change protections.

Save or Enter submits the value. Do not autosave while typing or on blur.
Only a successful save closes as a saved edit; failure retains input and shows
the error so Save can retry.
Keep that local error short. Full technical evidence remains available through
accessible Details inside the entry, without requiring an outside click that
would cancel it. The global notice summarizes an idle rejection once rather
than repeating pending, generic and technical versions of the same failure.

Cancel, Escape, **or clicking outside cancels this entry and closes the editor**.
Cancellation never saves the typed value and affects only this entry, not other
drafts or failures. Empty still clears Preferred name; existing invalid-input
and immutable-base/external-change protections remain.
Validated delivery removing the Person must retain an unsaved entry, its owner
and original base. Show unavailable-owner feedback and disable Save while the
owner is absent; deliberate cancellation releases the entry. A returning owner
does not reset the original base.

Dismissal is not acknowledgment of a published storage conflict, proof that
nothing committed, or permission to clear another unresolved error.

### Enter is context-specific

| Context | Enter behavior |
|---|---|
| Preferred-name entry | Save that single-purpose entry. |
| Search field | Activate the highlighted Person immediately, then clear/reveal only on acceptance. |
| Explicitly selected result | Open the ordinary guarded Person profile. |
| Full-profile text field | Do not submit the whole profile. |
| Multiline note editor | Insert a newline. |
| Import path | Preview import, with the same checks as Preview import. |
| Open Workspace action / native folder picker | Normal keyboard activation/selection; accepted folder proceeds immediately to the existing open operation. |

Do not introduce a global Enter handler that bypasses review, validation,
composition, native control behavior, or existing navigation/save protections.

## Settings and Workspace opening

Settings remains a bounded, scrollable in-app page, not another window or
flyout. Use clear Workspace, Import, and Updates groups. Keep rare compatibility,
recovery, and technical information/actions accessible behind a disclosure,
while active problems also remain visible outside it.

Display the current Workspace's full, copyable path. Provide exactly one
**Open Workspace...** action: open the folder picker, and when the user accepts
a folder, immediately attempt the existing validated Workspace-open operation.
Do not require a separate Choose folder step followed by another Open click.
There is no editable pending path field in this Settings design; the native
picker supplies folder entry/selection.

Cancelling the picker does not switch Workspace. Acceptance is not permission
to bypass retained writing, profile leave decisions, safe-update handoff,
compatibility refusal, or publication-conflict protections. A rejected open
must remain explicit and must not claim success or replace the successful
startup-folder preference with a failed choice. Preserve existing deliberate
manual opening/creation versus existing-only startup-reopen semantics.

Import still opens its dedicated preview/review workflow, and Apply reviewed
import remains a separate explicit action. Neither entering Settings nor
choosing a file applies an import. Keep update checks/startup preference and
the existing update-safety behavior; move lengthy technical explanations out
of the everyday reading path, not out of reach.

![Final single-action Workspace opening and grouped Settings](images/visual-refresh/settings.png)

## Operational feedback and safety

*December 2, 2026 amendment (approved design; implementation and hosted
verification pending): supersedes the earlier requirement to show healthy
pending saves, routine activity, or normal explicit-edit prompts in the global
notice, and replaces separate Row-0 status strips with one unified infobar.*

Use concise summaries and scoped actions, with Details for technical material.
Global operational notices use **one unified, in-flow infobar** directly
beneath the toolbar (consolidating the former separate Row-0 update,
view-preference, and pane-preference strips so no extra status rows stack above
the workspace). Failed and cancelled Workspace opening recovery stays inside
Settings under [workspace-opening-design.md](workspace-opening-design.md)
rather than duplicating into the top infobar while Settings displays it.
Field-specific failures stay beside their editor. Avoid duplicating one error
verbatim in several permanent panels, and never let a later unrelated success
conceal an unresolved failure or independent retained writing.

### Infobar admission, tones, and dismissal

The top infobar never opens for healthy background saves, healthy background
synchronization/publication states, routine Workspace or Import
loading/validation, or healthy explicit editing (`Edit profile`, `Preferred
name`, Import path changes)—existing inline controls own normal editing state
without adding new dirty-state indicators, and healthy saves, Import-preview
validation, and synchronization states are reflected by the two fixed-footprint
toolbar icons (plus concise inline Import-preview validation status inside the
Import view). Unreadable Import files
report inline in the Import view's diagnostics area rather than the global
infobar. Routine update checks (`Checking…`, `UpToDate`) and automatic-startup
`Offline` / `RateLimited` check results remain explicit inside Settings →
Updates without opening the main-window infobar.

Use two restrained visual tones in the unified infobar:

- **Warm amber (`#FFF4DC`)** whenever any warning, error, stall, divergence, or
  blocked action is present:
  - **Non-dismissible until resolved:** local save stalled (>3 s), failed,
    indeterminate, or recovered with remaining retained unsaved drafts;
    already-open Workspace unavailable/stale or incompatible; retained failed
    Import; synchronization diverged (edits paused).
  - **Dismissible (`×`) and auto-cleared on the next relevant successful
    action:** non-diverged synchronization failure (clears on next successful
    sync); blocked actions (navigation, cancel, discard, Import, or restart
    blocked; Workspace validation/open waiting on update handoff); one-off
    action failures (clipboard copy failed, external historical link failed,
    People row could not be revealed, unavailable search match / Person /
    inherited Team note / reporting tree row); preference read/write failures
    (standalone Workspace, view, pane, and update preferences); actionable
    update failures (invalid verification config, cryptographic / signature
    verification failure, download / install / local-work-blocked failure,
    failed restart recovery).
- **Soft blue informational (`#EAF3FF`)** when only informational notices are
  active:
  - Active update install progress (`Downloading…`, `Verifying…`, `Waiting for
    local saves…`, `Restarting…`), clearing automatically when finished or
    replaced by an error.
  - Remembered Person/note unavailable recovery (`Dismiss (×)` available, and
    auto-cleared on deliberate navigation).

### Contextual infobar actions

Do not show a permanent generic `Settings` button in the infobar (the toolbar's
`⚙ Settings` button sits directly above it). Render only direct contextual
actions relevant to the active notice:

- `Retry` — stalled/failed local save reconciliation or unavailable open
  Workspace validation.
- `Choose another folder…` — incompatible or unavailable open Workspace.
- `Review versions` — deep-links into Settings → synchronization version review
  when the Workspace is diverged.
- `Retry unsaved profile / quick action` and `Discard profile / quick draft` —
  only when a profile or quick-action save has actually failed (never during
  healthy editing).
- `Discard failed Import` — only when a failed Import is retained.
- Collapsed `Details` expander — only when additional diagnostic/technical
  material exists beyond the single-line summary (omitted for simple one-line
  notices).
- `Dismiss (×)` — only when every active notice in the infobar is dismissible.

### Quiet note editors

During healthy background note autosaving, keep note-local status (`NoteStatus`)
and `Retry local save` / `Discard unsaved draft` controls collapsed inside both
Person and Team note editors so typing causes zero layout shift or button churn.
Show those controls only when that note actually has a failed, stalled (>3 s),
or unrecovered retained draft. On a genuine edit-pausing local-save stall or
storage failure, the top infobar displays a concise single-line Workspace
summary (with full technical text behind collapsed `Details`) while the affected
note editor shows its concise failure state and per-note `Retry` / `Discard`
controls rather than repeating identical multi-line errors in both places.

While keyboard focus stays inside an active note editor (`NoteTitle` or
`MarkdownEditor`) and the top infobar is collapsed, keep that note's blank-title
validation inline (`NoteStatus` + toolbar `WorkspaceSaveStatus` warning icon)
and defer non-blocking background notices (non-diverged synchronization errors
and background update errors/progress) until focus leaves the note editor so
typing is never shifted by transient banners. Fixed-footprint toolbar status
icons still update immediately, genuine edit-pausing blockers still surface
immediately, paused note editors switch to `IsReadOnly = true` (preserving
focus, caret, and scroll rather than disabling the control), and WPF window
access keys require `Alt` (`IsAltKeyRequiredInAccessKeyDefaultScope = true`) so
bare letters never trigger toolbar actions.

Keep stalled/failed saves, stale/unavailable data, unsafe close/restart,
unavailable restoration targets, import failures, review-needed Team context,
and preference-write errors conspicuous when relevant. Do not hide a blocking
problem behind only a small icon or a closed Settings disclosure.

Preserve the distinction between rejected unsaved writing, published conflicts,
indeterminate publication, and committed maintenance. Closing or dismissing a
visual notice, generic discard, validation/maintenance retry, or restyling a
status row must not acknowledge external resolution, replay a committed
operation, erase retained evidence, or advertise safe close/restart prematurely.

## Application icon

Use **C1: the clean Person-reference card**: rich-blue rounded tile, white
portrait/reference card, blue Person glyph, a restrained bookmark detail and
subtle backing layer. It is an app identity, not a real person's photo.

![Icon direction: C1 only; C2 is not selected](images/visual-refresh/app-icon.png)

Do not use the rejected abstract O/monogram or the Person with branching nodes
under its body, which read as stubby legs. The side-relationship C2 alternative
is also not selected.

Produce clean native icon assets from this direction, not a crop of the labelled
comparison board. Supply the actual Windows sizes needed by the executable,
window, taskbar, Start/shortcut, and applicable installer surfaces. Check the
real small-size appearance and both light/dark surroundings; simplify subordinate
detail at small sizes if needed while retaining the same recognizable mark.
The generated previews are not tested ICO exports. Do not add file associations
or change signing/update trust as part of branding.

## Implementation and review plan

Deliver one complete visual pass, then review it together. The owner explicitly
declined an early first-screen approval checkpoint. Internal implementation may
proceed in coherent increments:

1. Establish shared visual styles, everyday chrome, and the chosen app-icon assets.
2. Recompose identity, all-facts reading, People/search, and wide/compact scrolling.
3. Align inline editing, Preferred-name confirmation/dismissal, Settings opening,
   Import entry, and scoped operational feedback.
4. Align the existing note/context/history surfaces, then complete visual and
   functional evidence for the entire candidate.

These are work areas, not newly published tickets or permission to implement.
Do not introduce note-specific feature scope or an unrelated storage refactor.

At final review, show actual WPF views beside the relevant approved references,
not just generated pictures or a list of passing tests. Include:

- Wide and minimum/compact Person reading; long and missing values; archived
  identification; photo/placeholder; facts-before-notes and sticky-identity scroll.
- Wide/compact People overlay, hierarchy, Person-level search/clear and independent
  exact document navigation, with no shifted/squeezed background.
- Settings with one picker-and-open action, Import preview/explicit Apply,
  inline full-profile edit, and Preferred-name save/cancel/outside/failure states.
- Populated and empty note presentation, attributed current/frozen context,
  collapsed review warnings, genuine failures/retained drafts, and the actual
  installed/window/taskbar icon where applicable.

Review typography, spacing, hierarchy, controls, focus/hover, clipping/overflow,
scrolling, and visual consistency across the whole pass. Record deviations
explicitly and resolve them before visual acceptance; do not substitute a vague
"modernized" claim for comparison with the agreed direction.

## Evidence boundaries

Follow [docs/testing.md](testing.md). Use the lowest-cost existing observable
seam for the behavior: workflow/view-model for command and safety semantics,
real isolated folders for durability/nonmutation, and actual rendered WPF for
appearance, focus, layout, and binding behavior. Invisible compiled-control
checks cannot establish the visual result.

For Person-specific assertions, use [profile/editor contracts](testing/person-profiles.md),
[responsive reading/layout](testing/person-reading-layout.md), and
[current/frozen note reading](testing/note-reading-context.md).

Adapt existing journeys for deliberate UI changes without weakening destination,
save, rejection, ownership, or recovery assertions. Do not add hidden Settings
repair, action retries, fake success/readiness flags, smaller populations, or
shorter acceptance matrices to make tests pass.

Keep all required core, filesystem, ordinary-desktop, and high-resolution lanes,
their named scenarios and deadlines, and the separate explicit scale selection.
Final evidence must identify the exact complete candidate. Earlier runs do not
validate a new visual tree; do not claim either complete 10,000-Person suite
unless it actually ran for the relevant candidate.

Desktop automation/capture follows the existing hosted or explicitly authorized
isolated-desktop boundary. Do not manipulate the user's real Workspace, shared
display settings, or ordinary desktop to manufacture acceptance evidence.

## Planning and delivery boundary

No application implementation, issue publication/closure, PR, main merge, or
approval of the inherited staged source integration is part of drafting this
design. No glossary or architectural model changes are required.

After document approval, follow the
[documentation handoff contract](agents/documentation-handoff.md): isolate these
approved Markdown/image changes, create a focused documentation-only commit,
push and verify its immutable source/base/content, and return the producer
handoff record. Keep it reachable and unmerged into the default branch until
delivery with its matching implementation. Establish integration ownership and
the receiving baseline before implementation; this source branch's code ancestry
is not itself a validated integration candidate.
