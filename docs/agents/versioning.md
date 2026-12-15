# Release versioning

Use this rubric during specs, implementation, code review, and PR authoring to
decide the **Release version** impact of a change and keep **Compatibility
contracts** explicit. See [Product releases](../releasing.md#release-versioning-and-compatibility-contracts)
and [ADR 0009](../adr/0009-release-versioning-intents.md) for the full release
pipeline contract.

## Decision rubric

| Bump / Intent | When to use it | `eng/release-intents/` file |
| --- | --- | --- |
| **Patch** (default) | Bug fixes, reliability/performance hardening, small UX polish, internal refactors, and dependency/build/release-pipeline updates that change shipped bits without adding a notable user-visible capability or breaking a Compatibility contract. | **None** (sparse default) |
| **`minor`** | Notable new user-visible capabilities, substantial UX or workflow redesigns that stay compatible with existing Workspaces and Import batches, or an explicitly agreed minor milestone. | Add `kind: "minor"` |
| **`breaking`** | Incompatible changes to user-owned state or an external Compatibility contract (for example, existing Workspaces or Import batches cannot be used without recreating/migrating, or an update-protocol/trust break requires manual rebootstrap). Resolves to `minor` while on `0.x` and `major` once `>= 1.0.0`. | Add `kind: "breaking"` |
| **`major`** | Explicit owner-chosen product milestone, including `0.x` to `1.0.0` graduation (may also cover changed Compatibility contracts). Always resolves to `major`. | Add `kind: "major"` with `targetVersion` |
| **`compatible-contract`** | A tracked Compatibility contract changed in a backward-compatible or additive way (for example, adding a second ES256 public key for bridge rotation). Produces no version bump or release trigger on its own. | Add `kind: "compatible-contract"` with `contracts` |

Borderline cases between `patch` and `minor`: prefer `minor` when a user reading
the release notes would recognize a distinct new capability or workflow change;
prefer `patch` for fixes, visual refinements, test/harness work, and internal
engineering improvements.

## Authorization guardrail for Major bumps

Merging an approved PR authorizes automatic publication for `patch`, `minor`,
and `major` releases alike. Because major increments (including `1.0.0`) are
permanent one-way doors:

- Agents must **never** create a `kind: "major"` Release intent—or a
  `kind: "breaking"` Release intent once the published Release version is
  `>= 1.0.0`—without explicit owner authorization in the user's request or
  approved spec.
- If implementation unexpectedly requires an unapproved breaking change or major
  jump, stop and ask the owner before adding the Release intent.
- Every intent that resolves to `major` must declare `"targetVersion": "X.0.0"`
  matching `nextMajor.0.0` so the jump is unmistakable in the PR diff and
  parallel PRs cannot double-bump.

## Creating a Release intent

Place new intent files at `eng/release-intents/<YYYY-MM-DD>-<slug>.json` using
ASCII lowercase kebab-case filenames. Never edit an already-merged Release
intent file (old released files remain immutable history and may be deleted in a
later PR without triggering a release).

Required and optional fields (`schemaVersion: 1`):

- `schemaVersion`: integer `1`.
- `kind`: `"minor"`, `"breaking"`, `"major"`, or `"compatible-contract"`.
- `summary`: concise one-line highlight rendered in `minor`/`major` GitHub
  Releases. Required for `minor`, `breaking`, and `major`; forbidden for
  `compatible-contract`.
- `rationale`: concise explanation of why this bump or backward-compatibility
  classification fits the rubric. Always required.
- `targetVersion`: canonical `"X.0.0"` string matching `nextMajor.0.0`. Required
  whenever the intent resolves to `major` (`kind: "major"`, or `kind: "breaking"`
  once `>= 1.0.0`); forbidden otherwise.
- `contracts`: non-empty list of affected Compatibility contract IDs from
  `eng/compatibility-contracts.json`. Required for `compatible-contract` and
  whenever the PR changes tracked contracts in `eng/compatibility-contracts.json`.

## Compatibility contract workflow

All five Compatibility contract surfaces are tracked in
`eng/compatibility-contracts.json`:

1. Local SQLite Workspace schema (`workspace.sqlite`)
2. Snapshot, Note, and Favorites interchange formats (`workspace.snapshot`,
   `workspace.note`, `workspace.favorites`)
3. Import batch schema (`import.schema`)
4. Update protocol, trust root, and local settings (`update.protocol`,
   `update.trust`, `update.settings`, `workspace.settings`)
5. Windows packaging identity (`packaging.identity`)

When a change intentionally modifies a tracked contract value, update
`eng/compatibility-contracts.json` in the same PR and add a Release intent
(`breaking`, `major`, or `compatible-contract`) listing every changed contract
ID in `contracts`. Release contract tests verify live code and files match the
manifest, and PR CI rejects unaccounted contract diffs.

## Authoring lifecycle integration

- **`/to-spec`**: State the expected Release version impact (`patch`, `minor`,
  `breaking`, or `major`), whether any Compatibility contract changes, and
  explicit owner approval for any `major` / `1.0.0` intent.
- **`/implement` and `/implement-spec`**: Create and validate the Release intent
  (when non-patch or touching a Compatibility contract) and keep
  `eng/compatibility-contracts.json` in sync with code changes before finishing.
- **`/code-review`**: Independently audit the diff against this rubric and the
  Compatibility contract surfaces—flagging missed `minor` or `breaking` bumps,
  inflated bumps, unversioned behavioral compatibility breaks, and any
  unauthorized `major` / `1.0.0` intent.
- **`/pr`**: Include a brief **Release Version Impact** line stating the
  expected bump (`patch` default or the added Release intent) and rationale.
  When a PR adds a `major`-resolving intent, call it out explicitly under
  `## Merge Danger` as a one-way door naming `targetVersion`.
