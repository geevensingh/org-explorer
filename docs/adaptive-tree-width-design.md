# Adaptive People tree width

Status: agreed design. Approved in the December 5, 2026 design interview.
Implementation and verification are delivered with this document under the
joint-delivery contract below.

This refines the draggable People divider in [the adaptive UI design](ui-design.md)
and [the Person workspace visual refresh](visual-refresh-design.md). It preserves
workspace-specific percentage preferences, existing pane minimums, and existing
compact-layout behavior. It does not redesign navigation or the Person workspace.

## Goal

Expanding a Person can expose a Direct report with a long displayed name or a
deeply indented row. Accommodate that content by temporarily widening People
navigation where space permits, without introducing a horizontal scrollbar,
persisting automatic changes, or continually moving the Person workspace.

These are UI sizing terms, not additions to the domain glossary:

- **Preferred width:** the width implied by the workspace's last manually chosen
  People percentage, subject to current layout constraints. Before any manual
  choice, use the existing default percentage.
- **Required width:** the untruncated width needed by the reporting tree rows
  exposed by the current expansion state.
- **Temporary growth:** additional width granted automatically above the preferred
  width. It is not a new saved preference.

## Width and overflow

In the wide layout, automatic growth may use at most 50% of the usable shared
People-and-Person pane area, excluding the divider and surrounding chrome.
Preserve the Person pane's existing minimum usable width and all existing
splitter constraints.

The 50% ceiling applies only to automatic growth. A manually chosen percentage
above it remains valid where existing constraints allow it. Do not shrink a
manual preference merely to satisfy the automatic ceiling. If the preferred
width already exceeds that ceiling, no additional automatic growth is available.

Required width includes displayed row text, indentation, expansion affordances,
spacing, and other row elements. Measure the row's untruncated content, not its
currently clipped appearance or a previously remembered scroll extent. Tooltip
text that is not otherwise displayed does not increase required width.

Count all rows exposed by expansion, including offscreen rows whose containers
are not realized by virtualization. Exclude descendants of collapsed branches
and rows excluded from the current tree view. Scrolling alone must never resize
the pane. Ordinary profile selection, Home, search, and Favorites navigation
do not establish a new tree context or reset temporary growth.

Remove horizontal scrolling from the reporting tree. When a row cannot fit,
ellipsize its displayed name while preserving full text on hover and full
accessible names. Keep indentation, row actions, selection, and keyboard
navigation usable at constrained widths; do not rely on horizontal scrolling
to reach them.

## Automatic growth and return

Grow only as far as the required width, within the automatic ceiling and layout
constraints. Coalesce ordinary expansion bursts using approximately 150 ms of
settling time rather than resizing once per arriving row. An explicit bulk
expansion waits until completion or cancellation before applying the resulting
growth. Cancellation measures the expansion state actually reached.

Do not shrink to successive intermediate content widths as branches collapse.
Once temporarily widened, hold that width until every exposed row fits within
the preferred width for two seconds without tree interaction. Then return
directly to the preferred width once.

Further tree interaction cancels or restarts a pending return. If content no
longer fits the preferred width, cancel it. Selection and scrolling may postpone
a pending return, but never independently trigger growth or establish a new
preferred width.

Switching workspaces clears temporary growth, manual pauses, and pending sizing
work, then starts from the destination workspace's saved preference or default.
Ordinary navigation within the same reporting tree does not reset these states.

Reopening the app follows the same reset rule: start from the destination's saved
manual percentage or default, discard the previous session's temporary growth
and manual pause, then allow **new** content-driven accommodation for currently
exposed rows after the existing settling interval. This new allocation remains
bounded by current geometry and the automatic ceiling; it is never persisted.
A later rendered width need not equal the saved percentage when exposed content
requires more space. Reopening short content retains the preferred allocation.

## Manual control

Mouse and keyboard splitter resizing take priority over automatic sizing.
Suspend all automatic movement during an active drag and cancel pending growth
or return work. A completed manual resize becomes the new preferred percentage
under the existing persistence rules and pauses automatic growth.

Keep that pause until every exposed row fits the new preferred width for two
quiet seconds. Re-arm automation without moving the manually chosen width.
A subsequent expansion or content change can then trigger temporary growth.

Do not re-arm merely because an hour or another fixed duration elapsed. If the
owner deliberately narrows the pane while long content remains expanded, that
content stays ellipsized until it fits the preference again. This works for an
app left running for days without either an unexpectedly expiring override or a
session-long lockout.

Starting another manual resize cancels any pending re-arm or return. Automatic
changes must not feed back into the manual-resize persistence path.

## Content and geometry changes

Recalculate fit after displayed-name edits, data refreshes, font or display-scale
changes, and window resizing. Apply the same manual-pause, coalescing, and
quiet-period rules; geometry changes are not manual splitter choices.

Window constraints may reduce the actual pane width even during a manual pause
or temporary growth. Preserve the saved preferred percentage for when space
returns. In compact layouts, retain existing People presentation and use
ellipsis rather than trying to widen the window or compress the Person view.
Switching to compact must not overwrite the wide-layout preference.

Recompute fit when the wide layout becomes available again. Never apply a stale
queued measurement or timer from a previous workspace, expansion state, manual
resize, or layout. Evaluate fit from current content and geometry before moving
the divider.

## Implementation acceptance

The implementation must demonstrate these behaviors:

- Expanding a long or deeply indented row grows People navigation only as needed,
  within the 50% automatic ceiling and existing Person minimum.
- An offscreen exposed row contributes to fit; scrolling to it does not resize
  the pane. A collapsed descendant does not contribute.
- Shortening content or collapsing branches does not cause incremental shrinking.
  A complete fit at the preference returns once after two quiet seconds;
  intervening interaction or renewed overflow prevents a stale return.
- A manual resize wins over queued automatic work. Persistent overflow keeps
  automation paused indefinitely; a complete fit for two quiet seconds re-arms
  it without changing the manual width.
- Expansion bursts and bulk expansion do not move the divider once per row.
  Bulk cancellation sizes the resulting tree rather than the requested final
  tree.
- Only manual percentages are saved. Workspace changes restore the destination
  preference and discard old timers and temporary growth. Normal app reopening
  starts at that preference, then may recompute new bounded accommodation for
  exposed content without changing durable percentages.
- Manual preferences above 50%, constrained windows, display-scale changes, and
  transitions into and out of compact layout preserve preference semantics.
- Long displayed names remain discoverable through full hover and accessible
  text without a tree horizontal scrollbar or inaccessible row controls.

Use focused non-UI local checks for sizing-state and preference behavior, then
the repository's authorized hosted Windows or isolated-desktop route for
rendered splitter, virtualization, ellipsis, and accessibility verification.
This document does not claim that implementation or rendered acceptance exists.

## Delivery

Keep this approved planning document on a pushed, unmerged documentation branch.
Carry its verified [documentation handoff](agents/documentation-handoff.md)
into subsequent spec or implementation work. Incorporate the document into the
implementation baseline and deliver it to the default branch with the matching
behavior, not through an independent planning-document merge.

No glossary change or ADR is needed: this is a reversible presentation policy,
not a new domain concept or a difficult-to-reverse architectural decision.
