---
name: update-org
description: Build a local, photo-enriched reporting-subtree import for Org Explorer.
disable-model-invocation: true
---

# Update org

Run `/update-org from <full name or email>` or `/update-org for <full name or email>`
in a fresh **local Windows** org-explorer session. Produce an import path; the user
imports it in the app.
Verified directory identity and reporting are required; indexed work-profile
enrichment and photos are best-effort. Report unavailable enrichment explicitly.
This is not archival reconciliation or an automatic Workspace change.

Every invocation carries the owner's
[standing execution authorizations](collection.md#standing-execution-policy).
Record them in the new run through the helper; do not ask the user to approve
the same covered decisions again. Continue through publication, not just the next
collection milestone.

## 1. Establish the source and local run

Verify local Windows execution before collecting workplace data; an RDP session name does not indicate cloud execution. Stop and explain the prerequisite if remote/cloud execution or WorkIQ is unavailable rather than installing tools or switching accounts/providers.

Read [the primary command workflow](workflow.md) and the
[standing policy](collection.md#standing-execution-policy). Invoke `workiq` and
follow its current people, structured-read, grounding, binary-download and recovery contracts.
Resolve the exact directory root and connected user's directory ID serially; ask for
selection when identity is ambiguous. A missing argument requires a root.
A failed prerequisite lookup stops here before creating a run.

Build the bundled helper, then call `start` to initialize the private staging run
and standing policy atomically. Completion:
one unambiguous root and a helper-created local run path outside Git/cloud sync,
with current source results rather than prior sessions or fixtures.

## 2. Establish the complete reporting subtree

Use the [prepared source-call workflow](workflow.md#prepare-one-source-call):
`prepare-next` selects pending paths, claims them and bookmarks capture once.
Invoke its exact returned request once, then finish the returned ticket as directed.
Output counts and local references, not source payloads. For unprepared calls, see
[manual capture](legacy-strict.md#manual-unprepared-capture).
Traverse every direct-report page, including leaves and excluded accounts.
Follow the root's Manager chain to its sourced endpoint without enumerating ancestors' other reports.

Keep distinct emails distinct. Exclude only `(NON EA SC ALT)` accounts; retain
contractor primary and documented agent-user accounts. Flag suspected duplicates
without merging by name. A retained report whose Manager would be excluded is a blocker.

Completion: `plan` has no pending directory paths or errors, and produces
disjoint local job files covering the full subtree.

## 3. Enrich in bounded parallel batches

Fetch fresh photo metadata for all retained people (at most 25 paths per
structured-read call) and ingest every individual result. Dispatch job files via
`next-job` to **up to two concurrent fresh subagents**, one disjoint batch per agent
(never a reusable worker pool). If subagents or worker capture are genuinely
unavailable, report the limitation and continue serially under `coordinator`.

Give each worker the original requested root, its job path, worker folder, run path,
helper path, events path, runtime `agentId`, and [the worker protocol](worker.md).
Workers run `prepare-next`, `capture`, `capture-summary`, `source-finish`,
`record-profile-batch` (or `record-profile`), photo cache/download capture, and `finish-job`.
Stopped workers use `resume-job`. Workers return only job identity, counts, local paths
and errors — omit employee lists, payloads, and base64 bytes.

Completion: every job finishes, every retained person has a fresh accounted-for
profile lookup (valid observation or helper-recorded unavailability), and each photo
has verified bytes, metadata-confirmed `ImageNotFound`, or helper-recorded
unavailable/omitted status. Use complete batch outcomes even when a helper command exits nonzero after retaining successes.

## 4. Recover or stop

Follow the collection protocol's authorized repair and recovery paths without
requesting renewed approval. The helper queues permitted retries per target and
settles optional failures as unavailable. Keep unrelated work running; only
source-wide delays and stop reasons pause all dispatch. Follow granted targets
rather than re-running successful reads or whole batches.
Retain local successes and deferred first reads. An interrupted worker requires
the explicit stopped-worker handoff in the collection protocol.
For mixed profile batches, correct and resubmit only failed inputs according to
the collection protocol; retained successes need no repeated lookup or resubmission.
Authentication/access/policy denial stops this invocation without alternate
paths, tools, agents, strategies or providers. Notify the coordinator immediately;
it stops active workers' further source calls and queued dispatch. Report the
authorization prerequisite rather than attempting recovery or resetting the run
to evade it.

For capture failures, use the same-ticket recapture and claim-bound `capture-fail`
handoff before a replacement read. Never accept unverified payloads.

An uncompleted lookup is not "no photo" or "unknown geography." Unresolved
directory identity/reporting reads block publication, but not unrelated work.
Unavailable enrichment/photos preserve existing Workspace fields and images.
Retain local progress and
diagnostics; report the blocker rather than a ready import path. A new invocation
queries hierarchy, profile evidence and photo metadata anew; verified photo bytes
from an interrupted run can still be reused.

## 5. Publish once

After all workers stop, run `publish`. The helper checks coverage, field semantics,
the complete proposed graph and photo bytes through the real app's non-UI Import
preview. It does not open or apply changes to the user's Workspace.
The user's app preview remains authoritative for existing Workspace state,
including previously Archived Managers; standalone validation cannot inspect it.

Completion: the helper atomically moves the validated run to an immutable local
export folder and returns `importPath`. Keep earlier exports unchanged. Return
that exact `updates.json` path, Person/photo counts and material review flags.
State whether enrichment is complete or degraded, with unavailable profile/photo
lookup counts separate from confirmed photo absences and explicit omissions.
Explain that its adjacent `photos` folder must stay in place. Do not claim a ready
export when the helper fails, or run the full real org as an automated test.
