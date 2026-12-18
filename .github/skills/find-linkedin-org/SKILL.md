---
name: find-linkedin-org
description: Sweep a Manager's Reporting subtree for missing LinkedIn profile URLs, or resolve ambiguous/unmatched items from a prior review report into a follow-up v1 Import batch.
disable-model-invocation: true
---

# Find LinkedIn org

Conservative, capped, breadth-first LinkedIn profile lookup across an active
**Manager**'s **Reporting subtree**, plus follow-up batch review resolution.
Auto-stages high-confidence matches into a validated version-1 partial
**Import batch** (`updates.json`), writes ambiguous and unmatched People
non-blockingly to `review.md` and `review.json`, and records outcomes in the
shared `workspaceId`-partitioned local ledger.

Invocation:

```text
/find-linkedin-org "<manager>" --sync "<folder-or-oesnapshot>" [--limit <N>] [--company "<name>"] [--include-vendors] [--recheck] [--as "<linkedin-identity>"]
/find-linkedin-org resolve <run-id-or-review-path>
```

Accept a leading `from` or `for` before `<manager>` (the preposition is not
part of the name). Follow
[the shared LinkedIn lookup protocol](../../../docs/agents/linkedin-lookup-protocol.md)
for helper build (`$tool`), privacy boundaries, and (for subtree sweeps)
`browser` canvas prerequisites, authentication, read-only rules, pacing,
matching, and hard stops. When invoked with `resolve`, build `$tool` per that
protocol and jump directly to
[Resolve a prior review report](#resolve-a-prior-review-report) (no LinkedIn
browser session is needed).

## 1. Validate prerequisites and plan the subtree

1. Check the shared protocol's local Windows, `browser` canvas, and explicit
   `--sync` prerequisites first.
2. Build the shared helper and initialize the subtree run (default `--limit 25`;
   **Archived people** are excluded automatically, **Vendors** are skipped
   unless `--include-vendors` is supplied, and ledger cooldown/`declined` skips
   apply unless `--recheck` is supplied):

   ```powershell
   dotnet $tool start-org --sync $syncPath --root $manager [--limit $limit] [--company $company] [--include-vendors] [--recheck]
   ```

3. Inspect `unresolvedTargets` and `targets`:
   - If `start-org` rejects an Archived root, report that error and point the
     user to `/find-linkedin-person`.
   - If `unresolvedTargets` is non-empty (`not-found` or `ambiguous`), ask the
     user via `ask_user` to pick the exact Manager before opening LinkedIn,
     then start a clean run with the resolved email.
   - If zero eligible `targets` remain, report the full skip breakdown
     (`skippedExisting`, `skippedArchivedCount`, `skippedVendorCount`,
     `skippedCooldownCount`, `remainingInSubtree`) and exit cleanly without
     opening LinkedIn or running `publish` (no run is persisted, so `runPath`
     is absent).

Completion: one active `$run`, zero unresolved targets, and at least one
eligible Person queued in breadth-first top-down order.

## 2. Verify signed-in LinkedIn session

Complete the shared protocol's authentication and `--as` identity verification
in the `browser` canvas.

Completion: authenticated `/feed/` confirmed under the expected LinkedIn user.

## 3. Sweep eligible targets serially (non-blocking)

Loop until `next` returns no remaining target or `stopped: true`:

1. Execute the shared protocol's paced read-only search, `check-page`, and
   `evaluate` flow (including the fallback searches while `evaluate` reports
   `remainingSearches` for a provisional `no-match`, and selective profile
   opens when `needsProfileVerification` is `true`).
2. Never pause to ask the user about `ambiguous` or `no-match` People during
   the sweep; leave them for `review.md` / `review.json`.
3. On any hard stop (`stopped: true`), stop searching immediately and jump to
   Step 4.

Completion: every queued target up to `--limit` is evaluated, or the run halted
cleanly on a hard stop.

## 4. Publish and report

1. Run `dotnet $tool publish $run` per the shared protocol's publication
   contract (immediately publishing verified matches and partial review files
   even on `limit-reached` or `stopped-on-challenge`, and leaving unsearched
   targets out of the ledger for the next run).
2. Whenever `reviewMarkdownPath` is non-null (`ambiguousCount > 0` or
   `noMatchCount > 0`) and the `editor` canvas is available, read `review.md`
   and open it automatically in the sidebar `editor` canvas (`canvasId:
   "editor"`, `scope: "workspace"`, `path: "linkedin-review-<shortBatchId>.md"`,
   `title: "LinkedIn Review — <root> (<shortBatchId>)"`, `content: <review.md>`,
   `createIfMissing: true`, `hideNavigator: true`, `placement: { surface:
   "side-panel", focus: true }`). Always use `scope: "workspace"` so the
   sidebar copy lives in the session workspace outside Git.
3. Return:
   - Exact `importPath` (`updates.json`, or note it was omitted when
     `matchedCount` is 0), `reviewMarkdownPath` (`review.md`, when created),
     and `reviewJsonPath` (`review.json`, when created),
   - All counts (`matched`, `ambiguous`, `no-match`, `skipped-existing`,
     `skipped-archived`, `skipped-vendor`, `skipped-cooldown`,
     `remaining-in-subtree`),
   - `completionReason` (`complete`, `limit-reached`, or
     `stopped-on-challenge`, plus `stopReason` when halted),
   - Any `warnings` (for example that the ledger could not be saved, so those
     People may be searched again).

Completion: `publish` succeeded, the run is sealed and its state deleted, the
shared ledger is updated (or a ledger warning was reported), any non-empty
`review.md` is open in the sidebar `editor` canvas (when available), and the
user received exact export/review paths, all category counts, and completion
status. If the user cancels before publishing, run `dotnet $tool abandon $run`
instead.

## Resolve a prior review report

Resolve ambiguous or unmatched **People** from a prior `/find-linkedin-org`
`review.json` without opening LinkedIn or mutating earlier export folders.

1. Build `$tool` per the shared protocol and load the structured review state
   (accepts a full run GUID, unique hex prefix, export directory, or exact
   `review.json` path; fails closed on missing, corrupt, invalid, or
   mismatched-Workspace reviews):

   ```powershell
   dotnet $tool inspect-review $runOrPath
   ```

2. Collect explicit user decisions for pending items (`status == "pending"`):
   - If the user already specified candidate picks, custom URLs, or skips in
     their prompt, map them directly against the loaded `items`.
   - Otherwise, ask the user via `ask_user` showing each pending Person's
     snapshot context, LinkedIn search link(s), and numbered candidates
     (canonical URL, name, headline, employer, location, note) so they can pick
     a candidate number, supply a custom `/in/<handle>` URL, explicitly
     decline/skip (skipped on future subtree runs until `--recheck`), or leave
     the Person unresolved (partial resolution — omit from decisions).
3. Write the collected decisions to a temporary JSON array file under
   `%LOCALAPPDATA%\OrgExplorer\LinkedInLookup\.staging\` using only these
   strict fields per entry (`{"email": "...", "action": "accept", "candidateIndex": N}`,
   `{"email": "...", "action": "accept", "url": "..."}`, or
   `{"email": "...", "action": "decline"}`), run:

   ```powershell
   dotnet $tool resolve $runOrPath $decisionsFile
   ```

   and remove the temporary file afterward.
4. Report both import paths and counts:
   - Exact follow-up `importPath` (`updates.json` for newly accepted picks, or
     note it was omitted when `acceptedCount` is 0),
   - Exact full-run `fullImportPath` (`full-updates.json` combining the source
     run's matches plus all resolved picks — or the existing run `updates.json`
     when `fullImportPath == importPath` or no new picks were accepted, and only
     while that existing file still validates as the same batch; otherwise a
     regenerated batch) with `fullMatchCount` and `fullBatchId`,
   - `batchId`, every newly confirmed `email` and canonical URL, exact counts
     (`accepted`, `declined`, `unresolved`), and any `warnings`.

Completion: `resolve` succeeded (or reported a fail-closed validation error
without mutating exports or the ledger), earlier export folders remain
untouched, the shared ledger reflects only accepted/declined items, and the
user received exact follow-up and full-run export paths (when created),
confirmed URLs, and counts.
