# Git-tracked release intents and compatibility contracts

**Status:** Proposed (approved design; implementation pending).

Decide `major` and `minor` **Release version** increments through sparse,
Git-tracked **Release intent** files under `eng/release-intents/`, a tracked
**Compatibility contract** manifest (`eng/compatibility-contracts.json`), and
authoring-time agent review rather than Conventional Commit prefixes, a single
version-floor file, or release-time LLM classification. `eng/Release.ps1` and
`release.yml` remain fully deterministic from Git history with no LLM runtime
dependencies or bot commits back to `main`.

## Considered Options

- **Conventional Commits / squash trailers:** PR CI cannot validate the final
  GitHub squash commit message before merge, and reverting a PR does not cleanly
  cancel an earlier trailer.
- **Single tracked version-floor file (such as `.csproj` `<Version>`):**
  Parallel feature PRs contend on the same version line and risk merge conflicts
  or misordered jumps while queued in `Main validation`.
- **Release-time AI classifier in `release.yml`:** Introduces nondeterminism,
  new Actions credentials, and post-merge surprises after PR approval.
- **Post-merge manual gate for Major releases:** Duplicates review friction
  because `main` already enforces PR-only merges approved by the owner.

## Consequences

- Ordinary `patch` PRs add no intent files; only `minor`, `breaking`, `major`
  (including `1.0.0` graduation), and backward-compatible Compatibility contract
  acknowledgements add an immutable per-change JSON file.
- Merging an approved PR authorizes automatic publication for `patch`, `minor`,
  and `major` alike once qualification succeeds; accidental agent-initiated
  major bumps are prevented at authoring and PR review time (via explicit owner
  authorization, required `targetVersion: "X.0.0"`, `/code-review` rubric
  audits, and `/pr` Merge Danger callouts).
- Pre-1.0 (`0.x`) releases map `breaking` intents to `minor` and reserve `1.0.0`
  for an explicit `major` graduation intent; once `>= 1.0.0`, `breaking` maps to
  `major` and requires `targetVersion`.
- Core contract tests verify live code and packaging files against
  `eng/compatibility-contracts.json`, while PR CI and `Get-ReleasePlan` require
  every changed contract ID to be accounted for by an added `breaking`, `major`,
  or `compatible-contract` intent.
- Released intent files stay immutable in Git and may be pruned in later PRs
  without triggering a release.
