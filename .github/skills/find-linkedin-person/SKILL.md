---
name: find-linkedin-person
description: Find canonical LinkedIn profile URLs for one or a few Workspace People and publish a v1 Import batch.
disable-model-invocation: true
---

# Find LinkedIn person

Interactive LinkedIn profile lookup for one or a small explicit list of
**People** missing `linkedInProfileUrl` in an Org explorer **Workspace**
snapshot. Produces canonical URLs in chat and a validated version-1 partial
**Import batch** (`updates.json`) when at least one URL is confirmed.

Invocation:

```text
/find-linkedin-person "<person>" [, "<person>", ...] --sync "<folder-or-oesnapshot>" [--company "<name>"] [--as "<linkedin-identity>"]
```

Follow [the shared LinkedIn lookup protocol](../../../docs/agents/linkedin-lookup-protocol.md)
for `browser` canvas prerequisites, authentication, read-only rules, pacing,
matching, hard stops, and helper commands.

## 1. Validate prerequisites and resolve targets

1. Check the shared protocol's local Windows, `browser` canvas, and explicit
   `--sync` prerequisites first.
2. Build the shared helper and initialize the run (explicit lookups include
   **Archived people** and **Vendors**):

   ```powershell
   dotnet $tool start-person --sync $syncPath --target $person1 [--target $person2 ...] [--company $company]
   ```

3. Inspect `unresolvedTargets` and `skippedExisting`:
   - Report every Person in `skippedExisting` with their existing
     `linkedInProfileUrl` (existing URLs are never overwritten or cleared).
   - If `unresolvedTargets` is non-empty (`not-found` or `ambiguous`), ask the
     user via `ask_user` before opening LinkedIn, then start a clean run with
     resolved targets.
   - If zero eligible `targets` remain, report the skip summary and exit without
     opening LinkedIn or running `publish` (no run is persisted, so `runPath` is
     absent).

Completion: one active `$run`, zero unresolved targets, and at least one
eligible Person without a `linkedInProfileUrl`.

## 2. Verify signed-in LinkedIn session

Complete the shared protocol's authentication and `--as` identity verification
in the `browser` canvas.

Completion: authenticated `/feed/` confirmed under the expected LinkedIn user.

## 3. Search and evaluate serially

Loop until `next` returns no remaining target or `stopped: true`:

1. Execute the shared protocol's paced read-only search, `check-page`, and
   `evaluate` flow for the returned target (including the fallback searches
   while `evaluate` reports `remainingSearches` for a provisional `no-match`,
   and its selective profile-open rule when `needsProfileVerification` is
   `true`).
2. On any hard stop (`stopped: true`), stop searching immediately and jump to
   Step 5.

Completion: every target is `matched`, `ambiguous`, or `no-match`, or the run
halted cleanly on a hard stop.

## 4. Disambiguate inline

For each `ambiguous` target (unless halted before lookup), present the numbered
candidates in `ask_user` showing each candidate's canonical URL, name, headline,
current employer, location, and match note (plus any `warnings` from `evaluate`,
such as a duplicate URL), and a **Skip / none** choice:

- Confirmed pick: `dotnet $tool confirm $run $email $chosenUrl`.
- Explicit skip/none: `dotnet $tool decline $run $email`.

Completion: every ambiguous target is explicitly confirmed or declined.

## 5. Publish and report

Run `dotnet $tool publish $run` per the shared protocol's publication contract.
Return each confirmed `email` and canonical `https://www.linkedin.com/in/<handle>`,
the exact `importPath` (or note that no `updates.json` was written when
`matchedCount` is 0), all counts (`matched`, `ambiguous`, `no-match`,
`declined`, `skipped-existing`), `completionReason` (plus `stopReason` on a
hard stop), and any `warnings` (for example that the ledger could not be saved,
so those People may be searched again).

Completion: `publish` succeeded, the run is sealed and its state deleted, and
the user received every confirmed URL, exact export path (when created), counts,
and completion status. If the user cancels before publishing, run
`dotnet $tool abandon $run` instead.
