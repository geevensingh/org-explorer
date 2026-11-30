# Implementation preflight

Complete this gate before implementation edits, integration-branch creation or
ticket dispatch, including resumed work and direct fixes outside skills.
A PR-time fetch is too late. Passing Git ancestry alone does not approve an old
spec's assumptions.

1. Establish the intended base from the user's request and any integration owner.
   Ordinary work uses remote `main`; an integration or stack branch requires an
   explicit intended destination. Read [account routing](issue-tracker.md#account-and-repository-routing).
   From the implementation worktree, run:

   ```powershell
   .\eng\Test-ImplementationBaseline.ps1 -BaseBranch main
   ```

   The script checks a clean named branch and no in-progress operation, verifies
   the GitHub account/repository, fetches the exact branch and compares HEAD with
   the fetched remote-tracking SHA, never local `main`. It reports the starting
   branch/SHA, base ref/SHA, ahead/behind counts and divergence. Fetch failure,
   missing refs and stale/diverged ancestry fail closed. It changes no checkout
   files or branch tips; only the remote-tracking ref is refreshed.
   GitHub fetches require the repository's HTTPS origin so the verified `gh`
   account, rather than an independently selected SSH identity, supplies credentials.
   Applicable configured HTTP Authorization extraheaders block fetching because
   they can override that identity; reconcile their configuration explicitly.
   Local path/file remotes require `-AllowLocalFixture`, reserved for isolated
   tests. A local mirror cannot certify current GitHub freshness, so this switch
   is not a production or failed-fetch workaround.

   Report these values before proceeding. A failed gate blocks implementation
   edits and ticket dispatch, not recovery. Apply [Gate recovery](#gate-recovery),
   then rerun after recovery or a base change.
   Ahead-only commits are retained, not automatically approved as task scope.

2. Reconcile the spec against the verified base's current product behavior.
   Read the affected implementation, tests, applicable ADRs and current docs;
   inspect their recent upstream history. If the spec's source revision is
   known, compare its affected paths with the fetched base, for example
   `git diff <spec-source-sha> <base-sha> -- <affected-paths>`.
   Otherwise, establish each material assumption from current files instead
   of treating the spec's age or an unchanged issue as evidence of freshness.
   State the assumptions checked and any upstream changes affecting them.
   A material contradiction in behavior, UX or acceptance criteria is a
   checkpoint: stop and ask the owner to reconcile it before implementation,
   rather than restoring superseded behavior or guessing which source wins.
   Completion means every material assumption in the affected behavior is
   supported or explicitly reconciled by the owner.

3. Use this verified baseline for the work. For a pushed integration/stack
   branch, run the same command with its branch name instead of `main`. For an
   unpushed coordinator-owned integration branch, the coordinator first completes
   this gate against its intended remote base, incorporates any
   [documentation handoff](documentation-handoff.md), and records its exact
   integration tip. Each ticket worktree then runs:

   ```powershell
   .\eng\Test-ImplementationBaseline.ps1 -BaseBranch integration/example -LocalBase -ExpectedBaseRevision <full-coordinator-tip-sha>
   ```

   Run in the ticket's own worktree. The local branch must still match that
   exact SHA, and the ticket HEAD must include it. This mode is only for the
   explicitly intended, unpushed integration baseline, not an offline fallback
   for failed fetches or stale `main`. A mismatched/missing baseline requires
   coordination, not a reset. If the script is not yet in a newly created ticket
   worktree, invoke it by absolute path from the coordinator's worktree with
   `-RepositoryPath` pointing at the ticket worktree.

Record the successful SHAs and reconciled assumptions in the session handoff
(and implementation PR when requested). Rerun after changing bases or resuming
implementation; a prior pass is a point-in-time check, not a freshness lease.

## Gate recovery

Inspect the failure and perform routine, reversible recovery within the authorized
task. Use the documented process-local account routing, retry a transient fetch
failure once, or obtain the current verified baseline from the integration owner
yourself. Preserve the original failure in the session record. Persistent failures
remain explicit and the gate remains failed until a successful rerun; cached refs
and fixture opt-ins are not substitutes.

For a confirmed agent-owned, isolated task worktree that is clean, has no
in-progress operation and is only behind the freshly verified intended base
(`ahead = 0`, `behind > 0`, `diverged = false`), task authorization includes
fast-forwarding its current task branch with `git merge --ff-only <base-sha>`.
Recheck the branch, ownership, cleanliness and base SHA immediately before acting.
Keep the intended destination unchanged, preserve existing commits and leave
user-owned/shared checkouts and local `main` untouched. Rerun preflight afterward.

For other failures, use an already-authorized recovery when one exists. Preserve
existing writing and history; updating a user-owned checkout or resetting,
stashing, rebasing or aborting user-owned work requires explicit authorization.
Changing the intended integration/stack destination or resolving a material
product contradiction requires owner agreement. Saved credential/remote
configuration changes and missing access can also require additional
authorization; process-local use of the documented account route does not.

Gather available facts and coordinate with the integration owner before asking
the user. Ask only for missing information, a material decision or required
authorization, naming the specific need and recommending a path. An ordinary
execution obstacle does not invalidate the task's premise, and "recover or remain
blocked" is not a decision to offer.
