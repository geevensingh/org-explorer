# Agreed v1 design

This document records the design agreed during the project interview. It is a
specification, not evidence that the app, workflows, or repository rules exist.
The concrete producer-facing file contract is in [Import format](import-format.md).

The [agreed adaptive UI redesign](ui-design.md) refines the presentation described
here and adds ongoing-note designation and remembered view preferences. It is
being delivered in slices; see its implementation-status section. Where
presentation differs, use that refinement while
preserving the ownership, inheritance, import, editing, and data-safety rules here.

The [local-transaction design](reliable-nonblocking-saves.md) and
[ADR 0008](adr/0008-local-transactions-independent-sync.md) supersede the
original readable-file architecture and persistence/navigation coupling.
Normal Create/Open now uses local SQLite, independent complete snapshots,
retained owner drafts and a non-overridable informed Exit anyway choice.
Implementation does not substitute for fresh exact-candidate hosted normal and
full rich-scale acceptance.

## Product and platform

Build an org explorer with rich person profiles, not a relationship-reminder CRM.
The main interface is a searchable, collapsible reporting tree beside the selected
person's profile. Users can move between managers and reports, favorite people,
and search structured profile fields and note text entirely offline. Search
results distinguish historical context from current information.

The initial support target is supported Windows 11 x64 versions, using .NET 10
and WPF. Velopack supplies the Windows installer and updater. Do not promise
Windows 10, native ARM64, or non-Windows support. Keep the stored data portable
even though the initial UI is Windows-specific.

Exercise a representative population of 10,000 people, with photos, notes, and
history. This is not a hard import cap. The approved
[reliable-save contract](reliable-nonblocking-saves.md#acceptance-evidence)
records rich-population Team-editor/Person-navigation p95 as informational and
requires one second for ordinary durable local saves, including queueing.
Do not substitute a smaller population, idle-only timing or a quick API for an
explicit profile Save.

## Opening a workspace

Remember the last successfully opened workspace and reopen it automatically on
startup. Show the empty app with workspace-opening controls only on first launch
or when the previous workspace cannot be reopened, not a disabled profile editor
as the normal startup experience.

If reopening fails, explain the failure and offer Retry or Choose another folder.
Do not silently create a replacement workspace at the old location or present a
failed reopen as a successfully opened empty workspace.

After successful existing-only reopening and current-data validation, restore
the last valid Person and exact note, including secondary owned writing or its
actual inherited/frozen context. Keep these preferences device-local per Workspace.
Missing or archived targets retain preferences and writing with visible recovery
and a purposeful search/Favorites start, never automatic replacement or unarchival.
This restores reading context, not unsaved edit buffers.

## Local authority and the sync boundary

Person data, notes, photos and history commit transactionally to app-managed
local SQLite outside the installation and synchronized folders. The normal
Create/Open path has no activation flag, retired-file fallback or dual writer.
Direct backing-file editing and all readable-file formats are unsupported;
preserve old folders and recreate without conversion, overwrite or deletion.
See the [local/interchange formats](workspace-format.md).

Browsing and editing work without internet. Privacy relies on device and
sync-account access controls: someone with access to the folder or its cloud copy
can read it. There is no hosted user-data service, external AI processing, or
upload of private notes by this app.

Each client explicitly saves profile/Preferred-name drafts and autosaves notes
on a bounded cadence while typing continues. An external provider carries
complete self-contained logical snapshots through a separate configured folder.
Publication and incoming checks run approximately every 60 seconds; Sync now
and normal close request the same single-flight async lifecycle immediately.
There are no provider-specific APIs or semantic merges.

Complete validation and ancestry govern adoption. Clean continuations preserve
selection where possible; retained drafts/unpublished work/unknown outcomes
prevent replacement. Partial/corrupt delivery exposes a synchronization error
without invalidating usable local state. Divergence retains both whole versions,
pauses edits, permits browsing and requires a revision-bound whole-version choice.
The unchosen version remains until explicit deletion. Routine rotation retains
current and previous complete known-good snapshots and every required resource.
Domain history is never routine garbage.

Local I/O failure or an ordinary request stalled for three seconds (including
queueing) retains writing and pauses edits, not browsing. Reconcile unknown
outcomes before retry/adoption. Report locally saved only after durable Commit,
distinct from publication and unknown provider delivery. Normal close requires
latest local/published revision equality; Cancel withdraws the intent, while
informed Exit anyway actually terminates without a secondary guard/worker wait.
The updater retains its safe local-drain/restart/refusal contract.

Derived views and indexes are rebuildable, not sources of truth. Detailed
workspace filenames, metadata encoding, and recovery mechanics must be specified
with implementation while preserving these boundaries.

## Person profiles

Email is the stable, unique identity. It is not an ordinary editable field; name
and alias are not alternative identity keys. The assumption deliberately excludes
automatic continuity across changed or reused email addresses.

| Field | Meaning |
|---|---|
| Directory name | The directory display name; retain the raw value when a preferred name exists. |
| Preferred name | Use the person-name display rule below when supplied; searchable alongside the directory name. |
| Alias | Short company handle, not another name or full email address. |
| Job title and department | Structured organizational attributes. |
| Team name | Private manager-owned label, displayed with applicable ancestor names near Manager. |
| Office building | Building name or number, as text. |
| Office number | Room or office identifier, as text; preserve leading zeros and letters. |
| Office state and country | Geographic attributes, separate from building and office number. |
| LinkedIn profile URL | Explicit profile link, not an invitation to scrape or fetch profile data. |
| Photo | Locally stored image; a clear placeholder is allowed when genuinely unavailable. |
| Favorite | Quick access to frequently consulted people. |

When a Preferred name exists, all person-name displays show
`Preferred name (Directory name)`: profile-pane titles, search results, People
lists, Favorites, manager/report links, person selectors, and contextual or
navigation person labels. Only the Directory name portion of this combined
display has all balanced parenthetical groups removed, including nested groups
anywhere in the name; trim and collapse the remaining whitespace. Preserve
unmatched parentheses and all parentheses in the Preferred name.

Omit the Directory name suffix when the directory value is absent,
whitespace-only, entirely removed by this cleanup, or equal to the Preferred
name after trimming and case-insensitive comparison. Without a Preferred name,
preserve the current full Directory name display, including parentheses, then
fall back to email. This is presentation only: separate raw Directory name
display/copy, editing controls, and stored and exported directory data remain
unchanged.

For example, Preferred name `Charlie` and Directory name `Alice Bob` display
`Charlie (Alice Bob)`. Preferred name `Frank` and Directory name
`Dave Egbert (of Boston)` display `Frank (Dave Egbert)`;
`Dave (Boston) Egbert (Sales)` also cleans to `Dave Egbert` in the directory
portion of a combined display. Identical names `Alice Bob` display `Alice Bob`
without a suffix. Preferred name `Frank` and Directory name `(Boston)` display
`Frank`.

Ordinary non-identity profile attributes are editable in the app and importable.
Preferred name and LinkedIn URL are not protected override layers: an explicit
import may replace them after review. Omission preserves them.

Notes and Team names are private workspace context: **neither can be imported**.
Notes remain local workspace documents, including copies delivered by the external
sync provider. An imported profile change may cause a local historical capture or
review flag, but imported data must not supply note bodies, note operations, or
Team-name values or operations. Team names are maintained manually, not inferred
from imported department, job title, or other attributes.

Opening a profile, rendering Markdown, or displaying a photo must not fetch
remote content. An explicitly selected external link may open in the user's
browser. App update traffic is separate from private workspace data.

### Person categories and reporting counts

Person category is a read-only classification derived from email identity. An
email beginning with `v-`, compared case-insensitively, identifies a Vendor.
Every email not matching a recognized category prefix falls back to Employee.
For example, `V-jane@example.com` is a Vendor, while `jane.v-smith@example.com`
is an Employee. Employee is the workspace's default classification,
not verified payroll, full-time, or legal employment status.

Use a code-defined, extensible set of categories and recognized prefixes, with
Employee as the fallback. Each Person belongs to exactly one category; the same
definitions govern non-default profile badges and reporting breakdowns. Initially only
Employee and Vendor are supported. The possible future `t-` and `a-` prefixes
are not active rules: they currently fall back to Employee. A future non-default
category must participate in classification, display its profile badge, and
appear in the reporting breakdown without adding another category-specific
profile layout. This feature does not introduce user-configurable rules, a
category settings screen, manual overrides, or an importable category field.

For a Person with at least one current, non-archived direct report, show a
reporting summary covering all their current, non-archived Reporting descendants
known to the workspace, at every depth. Exclude the selected manager themselves.
Count each Person once and follow reporting relationships regardless of category,
including through Vendor managers. Total is the sum of all category counts.
Keep Total and every supported category count in the derived summary, including
zero values; initially these counts are Total, Employees, and Vendors. The
profile's Reporting structure display omits zero-count categories. When exactly
one category has descendants, show only its count and category, without an
explicit total. When multiple categories have descendants, show the total
followed by each nonzero category count in category-definition order, initially
Employees before Vendors. Use comma separators, lowercase category nouns, and
the singular form for a count of one.

For example, a manager with twelve Reporting descendants, nine Employees and
three Vendors, displays `12 total, 9 employees, 3 vendors`, irrespective of that
manager's own category. A manager with twelve Employee descendants displays
`12 employees`; twelve Vendor descendants display `12 vendors`. One descendant
displays `1 employee` or `1 vendor`; a mixed pair displays
`2 total, 1 employee, 1 vendor`. These wording rules do not change the underlying
Total or category counts.

These are imported-population counts, not verified company-wide totals. Use
current relationships, not former reporting chains or historical context;
exclude archived people. Tree expansion, search results, and other visible
subsets do not narrow the counted population. Do not fetch missing directory
data to calculate these values. Derive the badge and counts from current
accepted workspace data and refresh them with the profile after relevant
imports, reporting changes, archival/reactivation, or external refresh.

Assume the default Employee category without displaying a profile badge—omitting
it visually, from keyboard focus, and from accessibility—including on archived
profiles. Show the category badge only for non-default categories (initially
Vendor), including on archived profiles. Do not add category badges to the
reporting tree, search results, Favorites, or direct-reports list. Hide the
reporting summary when there are no current direct reports, rather than using
job-title wording or former-manager status to show zero-valued summaries. Keep
the existing direct-reports list and its direct-only count distinct from the
all-level reporting summary.

The approved layout places any applicable non-default category badge beside the
name in anchored identity. Immediately after the always-first scrolling Team
name, display `Reporting structure` as an ordinary compact fact: a short Total
and category breakdown, followed by `Known current reports, all levels`.
Preserve readable wrapping without a separate card, chart, large-number tiles,
or individual category rows. See
[Person profile and navigation](ui-design.md#person-profile-and-navigation).

### Favorites ordering

Saved ordering, membership/Import reconciliation and the dedicated handle (#142)
and exact-order complete-snapshot publication/adoption (#143) are implemented.
Both slices and their documentation must reach `main` together. Joint delivery
still requires review and fresh hosted evidence for the exact integration
candidate; local checks and compilation do not establish hosted drag acceptance.

Favorite retains its existing meaning: the profile star marks a Person for quick
access. This change adds a saved order to the existing single Favorites list,
not a new kind of Favorite or named groups.

A workspace without a saved Favorites order starts with its existing Favorites
sorted A-Z by name key: Preferred name, otherwise Directory name, otherwise
email. This ordering key is unchanged by the combined person-name display.
Equal name keys retain their existing relative order. Initialize
this sequence once; subsequent loads do not alphabetize it again.

New Favorites append to the end. Unfavoriting discards the Person's position;
favoriting them again appends them as a new addition. Changes to names or
reporting relationships do not rearrange Favorites. Archived Favorites remain
visible and retain their positions.

Users rearrange Favorites directly by drag-and-drop using a dedicated drag
handle. Ordinary row clicks continue to open profiles. A completed move saves
immediately, independently of profile Save/Cancel; a failed save retains the
previous order and reports the error. There is no separate order-editing mode,
Save button, keyboard move command, alphabetize/reset button, or confirmation
dialog.

The order is private Workspace state that survives restart and travels with
complete-snapshot sync. Divergent arrangements use the existing whole-snapshot
conflict choice; they are not merged or treated as per-device preferences.

Person Imports preserve existing Favorites' relative order. Newly favorited
people from one accepted Import append in A-Z order using the same name key,
retaining input order among equal name keys. Existing Favorite omission/false
semantics remain unchanged. Import cannot supply a custom arrangement, and
ordinary Person export continues to omit private Favorite status and order.
These rules do not change the ordering of People, search results or the
reporting tree.

### Viewing and editing

Default to View mode when opening a workspace or selecting a person. Present
populated profile attributes as readable, copyable values, not always-visible
editors or disabled textboxes. Omit empty optional profile fields from View mode.
Keep email non-editable, manager/report navigation available, and a supplied
LinkedIn URL available as an explicitly opened link.

One Edit profile action enters a person-scoped edit mode using the existing
editing controls as the starting point. Show all editable fields, including
empty ones. Directory name, alias, job title, department, office fields, LinkedIn
URL, manager changes, and choosing or clearing a photo all belong to this mode.
Stage these changes until explicit Save; do not apply manager or photo changes
immediately. Cancel discards the profile draft without applying it. Successful
Save and Cancel both return to View mode. Failed saves show the error and retain
the draft.

Keep these quick actions independent of the main profile Save/Cancel:

- Preferred name appears in the combined person-name display described above,
  with a small one-click Edit action that edits only the Preferred name.
  If unset, show Add preferred name rather than hiding the quick action.
  Only explicit Save/Enter submits that entry; blur/navigation retain it.
- Favorite remains a one-click toggle that saves immediately.
- Person notes and team notes retain their own editing and autosave behavior,
  described below.

Profile Save must preserve independently saved quick changes; Cancel must not
undo them.

Person browsing retains each owner's unsaved profile without submitting or
discarding it. Actions that would abandon a draft, including Import, Workspace
switching or archival, retain Save / Discard / Stay. A failed or stale Save keeps
the draft. Close instead exposes the distinct nonmodal Exit anyway / Cancel
decision without implicitly saving profiles.

Use the selected profile's version when entering Edit profile as the stale-save
baseline, not its version when the app started. If that profile changes externally
between entering Edit profile and clicking Save, warn and block Save while
preserving the draft. Changes already incorporated before editing, or changes to
unrelated profiles, do not constitute this conflict. Do not silently overwrite
newer profile data.

Put Archive / Reactivate in the person's More menu rather than leaving those
controls permanently visible or including them in the profile draft. Require
confirmation, then apply the action independently of profile Save/Cancel.

## Importing person updates

Import has its own view, reachable without entering Edit profile. Remove the
import file chooser, preview, review, and Apply controls from the normal people
view rather than keeping them at the top of the window. Preserve the existing
preview, review, and explicit Apply workflow in the dedicated view.

The app defines and consumes the [versioned JSON contract](import-format.md).
Another agent, session, or tool produces the file and any accompanying local
photos. GAL authentication and extraction are outside this app.

The producer initially supplies selected managers' complete reporting subtrees
and ancestor context, with later scope expansion possible. The receiver does not
treat a partial update as proof that a subtree or company directory is complete.
Absent people are not departures, and displayed report counts describe imported
reports, not a verified total company headcount.

Required import behavior:

- Omitted people and fields are unchanged; explicit null clears nullable fields.
- Creating a person requires email, directory name, and explicit manager or
  no-manager. Other fields and photos can arrive later.
- Resolve manager references against existing people and everyone in the same
  batch. Input order must not matter.
- Validate the complete proposed state before applying any changes. Unknown
  managers, active reporting cycles, invalid supplied photos, and active reports
  left pointing to an archived manager are errors.
- Preview additions, changes, reporting moves, clears, and archives. Require
  explicit apply; do not silently skip invalid records.
- Revalidate if the workspace or import resources change after preview.
- Apply reporting history against the old state and complete proposed new state,
  not transient intermediate manager-first writes.
- Replays must not duplicate people, profile changes, or historical snapshots.

Archival is explicit and retains the person's information, notes, photo, and
history. Do not permanently delete personal records through imports, infer
reassignments, archive a whole subtree implicitly, or reactivate someone merely
because an ordinary field was updated.

## Person notes and team notes

Both kinds of notes are private to the workspace owner. "Team" is display scope,
not shared access.

Existing notes open in rendered Read mode. A one-click Edit action reveals the
title and Markdown editors, retaining their current autosave behavior rather than
joining the main profile Save/Cancel workflow. New note opens directly for editing.

Hiding empty optional profile fields does not hide notes or their sections.
Person notes and team notes sections remain visible when empty, with an
empty-state message and New note action. An existing note remains accessible
and editable even when its body is empty.

A person note appears only as that person's direct context. A team note belongs
to the manager on whom it was written. Current descendant profiles show the team
notes of every manager in their formal reporting chain, with source attribution.
Notes owned by the selected person are distinguishable from inherited notes.

Informal leads and project membership do not drive inheritance in v1. There is no
independent permanent-team entity. Replacing a manager does not automatically
transfer their notes to the replacement.

When a manager changes role or reporting context, potentially stale team notes
remain visible with a needs-review warning in both change review and inherited
context. The user can confirm, edit, or archive them; the app does not silently
hide or relocate them.

## Team names

A Person can own one optional Team name for their reporting subtree. This is a
private label, not a separate Team entity with independently managed membership.
Setting, editing, or clearing it requires at least one current, non-archived
direct report recorded in the workspace. Unlike Team notes, Team names are not
editable on a Person with no current direct reports.

If the last current direct report leaves or is archived, retain the saved label
but hide it and disable editing. It becomes applicable again automatically if
the Person gains a current direct report. Reporting changes and imports must not
erase that retained label or transfer it to a replacement manager.

On an active Person's profile, display their own Team name first if they qualify
as a current manager, followed by the names of successive managers in their
formal reporting chain, nearest first. Skip unnamed managers without stopping
the traversal. Names need not be unique: preserve repeated labels as separate
segments. For Alice reporting to Bob (XXX), who reports to Charlie (YYY), Alice
and Bob both see `XXX > YYY`; Charlie sees `YYY` if no ancestor has a name.
Clearing Bob's label removes only his segment, leaving `YYY` visible.

Always show the Team name row near Manager, with `Not set` when no names apply.
The full path is read-only; an eligible selected manager can edit only their own
label, not inherited labels. Each segment identifies its owning manager on hover
or keyboard focus. An archived Person has no current Team-name path and sees
`Not set`; retain any owned label for restoration, subject to the same current
direct-report requirement.

Team names are durable private workspace context but current-only. Renaming,
clearing, and reporting changes update applicable current paths automatically.
Do not capture names in Historical team context or create Profile change events
for Team-name edits on either the owner or their reports. Existing Team-note
history and review behavior are unchanged.

## Observed history

If a person's reporting context changes, current inherited notes follow the new
chain. Former team notes do not follow the person into their new current team.
Preserve the old chain and locally available team-note versions in historical
context. Later note edits cannot rewrite that preserved context.

Changes to an ancestor can change a descendant's inherited context even when the
direct manager stays the same. Compare complete chains, avoid synthetic transfers
while assembling an import, and treat initial creation as a baseline rather than
a discovered prior transfer. Archival closes current context without erasing it.

Retain structured profile-field changes too, recording old/new values and whether
they came from an import or local edit. This does not require a complete edit
version history for every person or team note.

Dates must distinguish source observations from local recording/application time.
If November 1 confirms one manager and November 6 confirms another, show the
observed interval and detection information, not an invented effective transfer
date. An office-only update does not reconfirm the manager. Historical team-note
text is what was available locally when the change was processed, not guaranteed
to be the text at the unknown real-world transfer time.

Do not manufacture pre-import history. Older observations need clear provenance
and preview warnings, not impossible chronological claims or silently guessed
effective dates.

## CI and GitHub enforcement

The approved [testing strategy](testing.md) and
[ADR 0010](adr/0010-native-github-actions-ci-and-scale-gates.md) define current
commands, the four-layer WPF testing pyramid, and the separation of lean PR
checks from explicit 10,000-Person scale verification.

Run CI (`ci.yml`) on every PR and every push to `main`, including
documentation-only and test-only changes, with zero PR path filtering. Use
eight parallel required worker jobs plus a trivial aggregate `CI` check on
`windows-latest`:

| Job | Required coverage |
|---|---|
| `Core and view models` (`core`) | In-memory `IApplicationWorkflow` and `WorkspaceViewModel` domain, import, graph, inheritance, history, and update-protocol behavior (`OrgExplorer.Core.Tests`, `Category!=HigherTierGraph`). |
| `Real filesystem persistence` (`filesystem`) | Real isolated-folder SQLite durability, WAL/lock recovery, snapshot publication/adoption/divergence, compatibility refusal, and crash recovery (`OrgExplorer.Persistence.Tests`, `Category!=Performance`). |
| `Release, packaging, and repo contracts` (`contracts`) | ADR `0009` PR guardrails (`Assert-ReleasePrGuardrail`), the eight sequential ADR `0006`/`0009` and application-icon PowerShell contract suites (`eng/Test-Contracts.ps1`), production Release publish, embedded trust verification, native icon PE inspection, and product-output isolation. |
| `Desktop XAML and layout` (`desktop-xaml`) | Headless STA xUnit compiled-XAML/BAML loading, bindings, accessibility, focus/shortcuts, chrome, opening/exit copy, and responsive layout matrices (`OrgExplorer.Desktop.Tests`). |
| `Desktop smoke (profile)`, `(notes-search)`, `(lifecycle-updates)`, `(responsive)` | Four thin, single-journey native WPF UI Automation jobs (three at 1024 x 768 and one at 1920 x 1080) covering real pixels/HICON/pickers/clipboard, notes/search/shortcuts/refresh, lifecycle/exit/controlled loopback signed updates, and responsive rendering/context menus. |

Use fictitious people and local fixtures, never company data. Exercise the
10,000-Person target in the unified `scale-verification.yml` workflow
(10,001-Person reporting-chain import graph, 10,000-Person non-UI SQLite
workload with C# hard `p95 <= 1,000 ms`, and isolated 1920 x 1080
`ui-scale-prefix` -> `ui-scale-tail` WPF workers with C# hard `p95 <= 1,500 ms`),
which runs automatically inline during every product release (`release.yml`),
nightly on `main`, and manually on any pushed branch. Test updater verification,
failure, and restart behavior without acquiring real releases or using
production secrets.

A stable aggregate check named `CI` passes only when every required worker job
succeeds. Failures, skipped required work, cancellations, and timeouts cannot
produce a passing aggregate. Every worker uses generous native GitHub Actions
`timeout-minutes` watchdogs (20 minutes non-UI, 25 minutes native smoke, 5
minutes aggregate) with no custom whole-lane wall-clock self-kill cutoffs,
targeting <= 10 minutes end-to-end on PRs and uploading diagnostic artifacts
only on failure (14-day retention).

Use **GitHub rulesets, not classic branch protections**, to require PRs and the
passing `CI` gate for `main`, including the owner's changes. Do not allow direct
pushes as an owner bypass. Only squash PR merges are allowed; disable
merge-commit and rebase merging (`eng/Configure-Repository.ps1`).

## Automatic product releases

After a passing `main`-push `ci.yml` run, `release.yml` (`workflow_run`,
serialized in `org-explorer-production-release` with `cancel-in-progress: false`,
plus a once-daily `schedule` sweep and emergency `workflow_dispatch`) publishes
automatically only when product-impacting changes or bump-bearing
**Release intents** exist relative to the last successfully published
**Release version**. Non-product merges (such as docs-only or test-only PRs)
exit cleanly in `plan` as an expected no-op (`publish=false`) without running
scale verification or publishing a release.

| Normally product-impacting | Normally not product-impacting |
|---|---|
| App source and UI assets | Repository documentation |
| Runtime dependencies and shipped configuration | Tests and test-only dependencies |
| Shipped import schemas and in-app help | Development tooling unrelated to shipped output |
| Build, packaging, and update-publication logic affecting the product | CI-only changes that do not alter product output |

Classify paths by effect on the released product, not file extension. Shipped
Markdown help (`docs/INSTALLATION.md`, `docs/update-protocol.md`) counts; a
repository design note does not. Mixed commits count if they contain product
changes. When publication is required, `release.yml` runs secret-free reusable
`scale-verification.yml` inline before packaging, signing under ADR `0006`,
verifying SHA-256 digests, and promoting a verified GitHub Release draft (unless
the owner explicitly dispatches an emergency `skip_scale` hotfix with a
recorded `hotfix_reason`).

Compare against the last successful release, not the previous commit: a failed
product release followed by a docs-only commit still carries pending product
changes, and rapid `main` merges coalesce into the newest qualified first-parent
`main` commit via `Resolve-NewestQualifiedMainCandidate`. Generate versions and
tags deterministically from Git history under ADR `0009` (`eng/release-intents/`
and `eng/compatibility-contracts.json`); do not require a manual tag or
per-release selection step. See [Product releases](releasing.md) for full
qualification, emergency bypass, and 14-day signed metadata renewal rules.

Published packages contain the app and required resources, never the user's
Workspace, actual employee fixtures, credentials, or private signing keys.
Version the app, import contract, Workspace, and update protocol deliberately;
one new app build does not automatically mean a new data format.

## Installer and automatic updates

Use a Velopack Windows installer and a public GitHub Releases feed. Package the
runtime needed by the Windows desktop app so the installer does not depend on a
separate manually installed .NET desktop runtime. Installation data and the
workspace remain separate.

Settings exposes Check for updates; automatic startup checks are enabled by
default. A discovered authorized newer version is downloaded, installed, and the
app restarted automatically.

Wait for pending local saves and in-progress import application before applying
and restarting. Do not wait for the external sync engine. Save failure prevents a
data-losing restart. Unsaved profile drafts must also be protected: use the
Save / Discard / Stay decision rather than silently saving or discarding a draft
to restart. Reopen the same workspace after restart.

Offline, rate-limit, invalid-signature, download, install, and restart failures
must be explicit status/errors while retaining the existing usable app wherever
possible. Failed checks do not mean "up to date." Neither update checks nor
downloads may block ordinary offline browsing or editing.

### Update authentication

Use project-key signed update manifests without requiring a paid public-trust
certificate service for v1. Embed only trusted verification public keys in the
app; keep private release-signing material outside source control and clients.

Before unattended apply, verify the manifest with a trusted key and bind it to the
authorized version, channel/platform, and package identities and cryptographic
hashes. Verify downloaded bytes match those authorized hashes as well as
Velopack's integrity checks. Use standard cryptographic implementations, not
custom cryptographic algorithms.

No unverified feed may select substitute assets after a valid manifest was
checked. Control any framework implicit pending-update application paths so they
cannot bypass authentication or safe restart handling. Key rotation must be
authorized by existing trust or an explicit trusted rebootstrap, not by trusting
an arbitrary new key downloaded alongside an unsigned manifest.

This authenticates releases to an already-trusted installed app. It does not
establish a publicly verified legal publisher or Windows installer reputation.
Initial unsigned installers may encounter OS warnings or blocks. Do not bypass
warnings or weaken OS protections.

### Workspace compatibility and future migrations

Local SQLite format 3 is distinct from retired readable-file version 3.
Incompatible formats are rejected without mutation; no
migration or legacy cleanup ships. Preserve old folders and explicitly create a
new empty Workspace. If a future change defines supported migrations, including
breaking migrations, they may run automatically
as part of app upgrades. Preserve recoverable original data, validate conversion,
and handle failures safely; installer rollback alone does not restore workspace
files.

If an app encounters an unsupported workspace or import version, immediately
notify the user and suggest upgrading. Do not write, guess at, or downgrade
unsupported data. Keep update/settings access available even when workspace
writing must be blocked.

## Outside v1

Direct GAL authentication/extraction, provider-specific synchronization, app-level
semantic conflict resolution, informal-team inheritance, permanent team entities,
broader CRM interaction/reminder/task features, extra OS/CPU targets, and publicly
trusted Windows code signing are not required for this first release.
