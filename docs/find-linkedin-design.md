# LinkedIn profile URL lookup skills

Status: agreed design. Approved in the December 16, 2026 design interview.
Implementation and verification are delivered with this document under the
[Documentation handoff](agents/documentation-handoff.md) joint-delivery contract.

This design defines two user-invoked local producer skills —
`/find-linkedin-person` and `/find-linkedin-org` — that find LinkedIn profile
URLs for People missing `linkedInProfileUrl` in an Org explorer **Workspace**
and publish reviewed version-1 partial **Import batches** (`updates.json`).

It preserves [ADR 0004](adr/0004-external-partial-imports.md) (external
producers supply explicit partial updates; the desktop app owns no external
authentication or extraction), [ADR 0008](adr/0008-local-transactions-independent-sync.md)
(never touching live `workspace.sqlite`), and the offline-first guarantee of
[the product design](design.md) (the Org explorer desktop application itself
never scrapes or fetches LinkedIn). It makes no desktop UI changes, no
Compatibility contract changes, no `GLOSSARY.md` additions, and no ADR changes.

## Two skills with one shared backbone

Splitting individual and subtree lookups into two user-invoked skills keeps
each skill's instructions short, removes `from`/`for` preposition ambiguity,
prevents accidental full-org sweeps, and mirrors `/update-org`'s naming:

- **`/find-linkedin-person`** (`.github/skills/find-linkedin-person/SKILL.md`,
  `disable-model-invocation: true`): interactive lookup for one or a small
  explicit list of People. Ignores cooldown ledger skips, allows explicit
  lookup of **Archived people** and **Vendors**, prompts inline in chat when
  LinkedIn returns multiple plausible candidates, returns the canonical URL(s)
  directly in chat, and publishes a validated `updates.json` Import batch when
  at least one URL is confirmed.
- **`/find-linkedin-org`** (`.github/skills/find-linkedin-org/SKILL.md`,
  `disable-model-invocation: true`): conservative, capped, non-blocking
  **Reporting subtree** sweep. Excludes Archived people, skips Vendors by
  default, honors local outcome-ledger cooldowns, publishes high-confidence
  matches immediately (including partial publication on cap or hard stop),
  writes ambiguous and unmatched People to a local review report, and supports
  `/find-linkedin-org resolve <run-id>` to turn user review picks into a
  follow-up validated `updates.json` Import batch.

Both skills are user-invoked (`disable-model-invocation: true`) so an
authenticated personal LinkedIn account is never driven autonomously. Following
the repository's skill-mechanics convention for shared reference between
user-invoked skills, both skills point to:

1. **One shared plain protocol reference** outside the individual skill
   directories (browser rules, matching bar, canonicalization, safety stops).
2. **One shared bundled .NET helper project** referencing
   `OrgExplorer.Workflow` (snapshot loading, filtering, breadth-first ordering,
   local ledger, URL canonicalization, review reports, and Import validation
   via `ApplicationWorkflow.PreviewImportFile`).
3. **One thin public read-only snapshot-people reader** on
   `OrgExplorer.Workflow` so `.oesnapshot` integrity and logical `ancestry`
   resolution stay single-sourced with the desktop application. It validates
   one history row per Person with the existing profile-history validation,
   rejects explicit files without the `.oesnapshot` extension before reading
   them, and exposes the directory-name and heading cleanup so the helper never
   keeps a copy of it.
4. **One shared local outcome ledger** under
   `%LOCALAPPDATA%\OrgExplorer\LinkedInLookup\` (keyed by `workspaceId`), so
   outcomes confirmed or declined through `/find-linkedin-person` are respected
   by subsequent `/find-linkedin-org` runs and vice versa.

## Reading current Workspace state (`.oesnapshot`)

Both skills require an explicit `--sync <path>` argument identifying the
Workspace's synchronization data. If `--sync` is omitted, prompt the user for
the path rather than guessing or reading `workspace-settings.json` or live
`workspace.sqlite`.

`--sync <path>` accepts either:

- **A synchronization folder**: scans `*.oesnapshot` files and resolves the
  unique latest snapshot using Org explorer's exact validation and continuation
  rules (`ApplicationWorkflow.Synchronization.cs`) — interchange version 1 or
  2 envelope checks, SHA-256 verification, single `workspaceId`, revision
  consistency, and logical `ancestry` / `resolvedRevisions` head detection
  (never filesystem modification timestamps). Fails closed on missing or
  corrupt snapshots, multiple `workspaceId`s, or two or more divergent ancestry
  heads, instructing the user to resolve divergence in Org explorer or pass a
  specific `.oesnapshot` file.
- **A specific `.oesnapshot` file**: validates that exact file's envelope,
  SHA-256 digest, and logical structure directly.

**Strict projection and privacy boundary:** the read-only snapshot-people
reader projects only structured `people` fields (`email`, `displayName`,
`preferredName`, `alias`, `jobTitle`, `department`, `officeState`,
`officeCountry`, `linkedInProfileUrl`, `managerEmail`, `archived`, and derived
`PersonCategory`). It never decodes `photos` in v1, and never persists, logs,
or echoes private Person notes, Team notes, Team names, or history.

### Target resolution

Target arguments resolve against the loaded snapshot's `people` using `email`
(exact case-insensitive), `alias` (exact case-insensitive), `preferredName`,
and `directoryName`.

- If a target matches zero People or multiple People, stop and ask the user to
  select the exact Person/email before opening LinkedIn.
- In `/find-linkedin-org`, an **Archived person** cannot be a Reporting subtree
  root; reject cleanly and point the user to `/find-linkedin-person` if an
  individual lookup is intended.
- In either skill, any resolved Person who already has a non-null
  `linkedInProfileUrl` in the snapshot is skipped unconditionally and reported
  with their existing URL; existing URLs are never overwritten or cleared.

## Browser execution, authentication, and read-only boundary

LinkedIn blocks unauthenticated People search and offers no open personal
search API, while installed Chromium 136+ browsers (Edge 158 / Chrome 159)
disallow CDP attachment to the default user-data profile. Because runs are
small, serial, and user-supervised on a single local LinkedIn account, both
skills use the GitHub Copilot desktop app's built-in **`browser` canvas**
(`open_canvas` and `invoke_canvas_action`).

This keeps sign-in, MFA/passkey handling, live supervision, and any CAPTCHA
handling inside the Copilot App side panel with zero external browser drivers
or Playwright packages.

- **Host prerequisite**: verify the `browser` canvas is available before
  starting. In runtimes without it (such as standalone Copilot CLI), stop and
  explain that `/find-linkedin-person` and `/find-linkedin-org` require a
  Copilot App session with the Browser canvas rather than installing drivers or
  falling back to unauthenticated scraping. (Early implementation verification
  should confirm LinkedIn sign-in behaves cleanly inside the Copilot App
  WebView.)
- **Signed-in identity check**: open `https://www.linkedin.com/feed/` (or
  `/me`). If redirected to an ordinary login, pause and ask the user to sign
  into LinkedIn inside the side-panel browser before continuing. A security
  challenge or signup redirect is a hard stop: end the invocation instead.
  Once authenticated, read and display the active signed-in LinkedIn identity
  before the first search; if optional `--as "<name or handle>"` was supplied,
  require it to match before proceeding.
- **Strictly read-only LinkedIn browsing**: navigate only to `/feed/` or `/me`
  for sign-in verification, People search URLs
  (`https://www.linkedin.com/search/results/people/?keywords=...`), and
  candidate `/in/<handle>` pages. Prefer `read_page` first; use a bounded,
  read-only `evaluate_javascript` snippet only if `read_page` omits exact
  `/in/<handle>` `href` URLs on search cards. Never execute page-supplied
  scripts and never click Connect, Follow, Message, Like, Endorse, or alter any
  LinkedIn account or profile state.

## Invocation shapes and options

```text
/find-linkedin-person "<person>" [, "<person>", ...] --sync "<folder-or-oesnapshot>" [--company "<name>"] [--as "<linkedin-identity>"]

/find-linkedin-org "<manager>" --sync "<folder-or-oesnapshot>" [--limit <N>] [--company "<name>"] [--include-vendors] [--recheck] [--as "<linkedin-identity>"]

/find-linkedin-org resolve <run-id-or-review-path>
```

| Option | Applies to | Behavior |
|---|---|---|
| `--sync <path>` | Both (required) | Synchronization folder or explicit `.oesnapshot` file; prompted if omitted. |
| `--company "<name>"` | Both | Overrides employer inferred from email domain (useful for subsidiaries or acquired brands). |
| `--as "<identity>"` | Both | Verifies the signed-in LinkedIn account name/handle before searching. |
| `--limit <N>` | `-org` | Maximum People actively searched in this run (default `25`). Skipped People do not consume the cap. |
| `--include-vendors` | `-org` | Opts **Vendors** (`v-` email prefix) into the Reporting subtree search; skipped by default. |
| `--recheck` | `-org` | Ignores local outcome-ledger cooldowns and `declined` skips for this run (still skips existing snapshot URLs). |

## Subtree filtering, ordering, pacing, and hard stops

For `/find-linkedin-org`:

1. **Population filtering**: collect the target Manager's active **Reporting
   subtree** from the snapshot. Exclude **Archived people** automatically (even
   if their stored `managerEmail` still points to an active Manager). Skip
   **Vendors** (`v-` prefix) by default unless `--include-vendors` is supplied.
   Skip anyone who already has a non-null `linkedInProfileUrl` in the snapshot,
   and skip anyone currently suppressed by the local outcome ledger unless
   `--recheck` is supplied.
2. **Traversal order**: search eligible People **breadth-first top-down** from
   the target Manager (Manager → Direct reports → next reporting tier), so
   capped runs enrich leadership and nearer reporting tiers first.
3. **Zero eligible People**: if no eligible People remain after filtering, exit
   cleanly with a complete skip breakdown without opening LinkedIn or writing
   an empty `updates.json`.
4. **Serial human-like pacing**: execute LinkedIn navigations strictly serially
   with a **4–10 second** randomized delay between navigations (enforced by the
   local helper between prepared steps). The next-allowed-navigation time is a
   single machine-wide timestamp shared by every run of the same signed-in
   account (a small local file with no long-held lease), so concurrent
   invocations cannot bypass each other's pacing. The helper repeats the wait
   until navigation is allowed.
5. **Immediate hard stop**: halt further LinkedIn requests immediately — with
   no automatic retry, workaround, or alternate provider — on any CAPTCHA,
   security checkpoint, login redirect/authwall, HTTP 429/999, or LinkedIn
   commercial-use / unusual-activity warning.
6. **Immediate partial publication**: when stopping due to `--limit` or a hard
   stop, immediately publish any already-verified high-confidence matches from
   this run into a valid `updates.json` Import batch (plus the partial review
   report) and persist all run outcomes to the local ledger so the next
   invocation advances cleanly to remaining unsearched People.

## Matching evidence, confidence bar, and URL canonicalization

Matching is **text-evidence-first** (no photo comparison in v1):

- **Employer context**: infer the expected company name from each Person's
  email domain by default (for example, `example.com` → `Example`), overridden
  by `--company "<name>"` when supplied.
- **Selective profile opens**: evaluate LinkedIn People search cards first;
  open a candidate `/in/<handle>` profile page only when search-card text is
  truncated or close candidates require verification, staying within serial
  pacing.
- **High-confidence bar** (all four required to auto-stage into `updates.json`):
  1. **Name match**: candidate matches the Person's `DirectoryName` or
     `PreferredName` (accounting for ordinary nicknames, middle initials,
     parenthetical cleanup consistent with Org explorer's heading rules,
     two-surname profiles such as `First Paternal Maternal`, and parenthetical
     aliases on LinkedIn candidate names such as `First (Preferred) Last`).
     When no exact first-name match exists, candidates sharing the first
     initial, exact surname, current employer, and location are surfaced as
     `ambiguous` for manual review rather than auto-matched.
  2. **Employer corroboration**: candidate's current (or primary listed)
     employer matches the inferred email-domain employer or `--company`
     override as a normalized exact name or verified alias (a longer
     unrelated name such as `Northwind High School` for `Northwind` does not
     count). The `--company` override is the verified-alias mechanism, and
     trailing legal-entity suffixes (`Inc`, `Corp`, `Corporation`, `LLC`,
     `Ltd`, `Limited`, `GmbH`, `plc`, `Co`, `Company`) are ignored when
     comparing employer names. Past employment never counts: closed
     month/year ranges and a trailing former-employment qualifier such as
     `(former)` reject that employer occurrence.
  3. **Best match and secondary corroboration**: a unique plausible
     name + employer candidate — or a strictly best match narrowed from
     multiple candidates via positive state/country conflict elimination
     (preferring verified current-job location from a selectively opened
     profile over top-header location), unique Workspace-colleague mutual
     connections, or clear role/department dominance on the same geography
     tier — corroborated by at least one additional signal when available (job
     title/role keywords, department/org context, geography via explicit
     state/country or agent-normalized single-state metros, or mutual
     connections / Workspace-colleague overlap, without penalizing missing
     office fields in the snapshot). A sole same-country candidate whose state
     differs may still match when role corroborates (with an explicit
     state-differs note); unresolved country conflicts, equal-role same-state
     ties without unique Workspace mutuals, and rivals with unknown/broad
     locations remain `ambiguous`.
  4. **Duplicate-URL guard**: the canonical URL is not already assigned to a
     different `email` in the `.oesnapshot` or the current run. Any collision
     forces `ambiguous`, blocks auto-staging, and is shown as a review warning.
     There is deliberately no cross-run URL ownership record: a collision
     between unapplied exports of different runs is caught at the user's
     import preview.
- **Place-name disambiguation**: ambiguous place names (for example Georgia the
  US state versus the country, as in `Tbilisi, Georgia`) are resolved together
  with country and require explicit country evidence before they can support an
  auto-match.
- **Preferred names**: a preferred-name match must not discard conflicting
  directory middle names.
- **Canonical LinkedIn URL**: normalize every discovered profile link to
  `https://www.linkedin.com/in/<handle>` — lowercase scheme and host, normalize
  regional subdomains (such as `uk.linkedin.com`) to `www.linkedin.com`, strip
  query strings, fragments, and trailing subpaths/slashes, and reject non-`/in/`
  LinkedIn URLs (such as `/sales/` or `/pub/`).

## Local outcome ledger and review resolution

Local state lives outside Git and outside cloud-synchronized folders:

- **Ledger and run staging**: `%LOCALAPPDATA%\OrgExplorer\LinkedInLookup\`
  (partitioned by `workspaceId`, storing per-email outcome history and active
  run state; never stores private notes, photos, or LinkedIn credentials).
- **Immutable published exports**:
  `%LOCALAPPDATA%\OrgExplorer\Imports\<timestamp>-linkedin-<label>\`
  (preserving earlier exports unchanged, matching `/update-org`).

### Outcome ledger states

Because `linkedInProfileUrl` in a Workspace is `string | null`, the local
ledger prevents repeated `/find-linkedin-org` runs from re-searching recently
checked or already-staged People before a batch is imported and synced:

| State | Meaning | Default `/find-linkedin-org` skip behavior |
|---|---|---|
| `staged` | Verified canonical URL published in an Import batch (`updates.json` + `batchId` recorded). | Skipped for **30 days**; automatically superseded once a newer `.oesnapshot` shows a non-null `linkedInProfileUrl`. |
| `no-match` | Searched; no plausible LinkedIn profile found. | Skipped for **30 days**. |
| `ambiguous` | Searched; multiple plausible candidates or insufficient corroboration; written to review report. | Skipped for **30 days**. |
| `declined` | User explicitly chose skip/none during inline selection or `resolve`. | Stays skipped on subtree runs until `--recheck` is passed. |

`--recheck` overrides all ledger skips for a `/find-linkedin-org` run.
`/find-linkedin-person` always searches explicitly requested People unless the
`.oesnapshot` already contains a non-null `linkedInProfileUrl`, and writes its
confirmed or declined outcome back into the shared ledger.

Ledger rules:

- **Cooldown is the only cross-run link.** The ledger stores no URL ownership
  or reservations.
- **Provisional `no-match`**: a `no-match` is recorded only after every
  fallback search for that Person finishes. A hard stop mid-fallback leaves the
  Person unsearched.
- **Decision precedence**: decisions are last-writer-wins by decision time, not
  by run. An explicit `declined` is never overwritten by an automatic outcome
  or older run history; only `--recheck` or a new user decision supersedes it.
  A `/find-linkedin-person` run counts as a new explicit user decision and may
  supersede a prior decline. Explicit user decisions (decline or
  user-confirmed URL) outrank automatic outcomes regardless of the order in
  which their runs publish; within the same class the later decision time
  wins.
- **Run staging lifecycle**: runs with zero eligible targets are not persisted.
  Run state is deleted once the run is sealed or abandoned (after releasing the
  lease), and orphaned run state older than 7 days is expired.

### Ambiguous candidate review

- In **`/find-linkedin-person`**, ambiguous candidates are presented inline in
  chat with candidate numbers, canonical URLs, headlines, locations, and match
  notes so the user can pick one or decline immediately.
- In **`/find-linkedin-org`**, ambiguous and unmatched People never block the
  run; the helper writes `review.md` (human-readable report with clickable
  candidate URLs, LinkedIn search links, and evidence) and `review.json`
  (structured state) in the export folder. Whenever any `ambiguous` or
  `no-match` items exist, the skill automatically opens `review.md` in the
  sidebar `editor` canvas (`scope: "workspace"`, outside Git).
- Running **`/find-linkedin-org resolve <run-id-or-review-path>`** accepts user
  picks (for example, choosing a candidate number, supplying a custom
  `/in/<handle>` URL, or declining a Person), validates and canonicalizes
  chosen URLs, re-checks the duplicate-URL guard, updates the shared ledger
  (`staged` or `declined`), and publishes both a follow-up validated
  `updates.json` Import batch (newly accepted picks) and a combined
  `full-updates.json` Import batch (all confirmed matches across the source run
  and resolved picks, with its own fresh UUID `batchId`) when at least one URL
  is accepted. Every reused or returned import artifact is re-validated through
  the real workflow preview (envelope, batch identity, allowed fields, matches)
  and regenerated when it fails.

## Output contract and publication

When a run (or `resolve` step) has **at least one** confirmed match, the helper
publishes an immutable export folder containing `updates.json` conforming to
[Import format version 1](import-format.md) and
[`schemas/import-v1.schema.json`](../schemas/import-v1.schema.json):

- Fresh UUID `batchId`, UTC `observedAt`, descriptive `producer` (such as
  `org-explorer-find-linkedin-person` or `org-explorer-find-linkedin-org`).
- Partial `people` records containing **only** `email` and canonical
  `linkedInProfileUrl` (all other fields omitted so existing Workspace values,
  photos, and private notes remain untouched).
- Validated through `OrgExplorer.Workflow`'s real
  `ApplicationWorkflow.PreviewImportFile` before finalizing publication; never
  opens or modifies the user's Workspace.
- **Publish order**: move the validated staged folder into the immutable
  exports location first, then record outcomes in the ledger. A failed move
  records nothing; a failed ledger save after a successful move only warns that
  those People may be searched again.

When a run has **zero** confirmed matches, the helper omits `updates.json`
(version-1 Import batches require a nonempty `people` array) and still outputs
the review report and summary.

Every completed, capped, or hard-stopped run reports:

- Exact `updates.json` path (when produced) and `review.md` path (when
  produced).
- Counts for `matched`, `ambiguous`, `no-match`, `skipped-existing`,
  `skipped-archived`, `skipped-vendor`, `skipped-cooldown`, and (for `-org`)
  `remaining-in-subtree`.
- Completion reason (`complete`, `limit-reached`, or `stopped-on-challenge`
  with the observed stop reason).

## Review-feedback triage and documented limits

This is a manual, user-supervised tool: every staged match is previewed and
applied by the user, and nothing writes the live Workspace. Review feedback is
therefore triaged on whether it applies to that use, not on theoretical rigor.
Applicable findings are fixed even when raised late; findings that demand rigor
beyond a supervised tool are answered as such and documented here.

Documented limits (degrade to a manual review item or a harmless re-search, not
a silent change):

- Sibling nickname aliases (for example Liam/Bill) may be treated as equivalent.
- Generic seniority words can count as role agreement.
- Comma-separated titles can lose past-employment context.
- Prospective "Incoming…" employment is not recognized as non-current.
- Snapshot continuation graphs with disconnected cycles rely on the existing
  fail-closed no-unique-head rejection (covered by a regression test) rather
  than extra graph analysis.
- Skipping photo bytes while loading snapshots is not done unless memory use is
  measured to matter.
- Shared pacing is best-effort without a lease: two runs waking on the same
  deadline may navigate together (the protocol says to run one lookup at a
  time).
- The ambiguous-place-name list is currently limited to Georgia.

## Verification and release impact

- **Automated verification**: unit and integration tests run in the core .NET
  test lane using isolated fictitious `.oesnapshot` fixtures and synthetic
  LinkedIn search/profile payloads (no live LinkedIn traffic, real employee
  data, or real company exports, consistent with
  [import and producer testing](testing/import-and-producer.md)). Coverage
  includes:
  - Read-only snapshot-people reader: v1/v2 envelopes, SHA-256 rejection,
    ancestry head selection, divergence rejection, multiple-`workspaceId`
    rejection, and verification that private notes and photos are not exposed.
  - Subtree selection: breadth-first top-down ordering, Archived exclusion,
    Vendor default exclusion and `--include-vendors` opt-in, and Archived-root
    rejection.
  - Outcome ledger: `staged`, `no-match`, `ambiguous`, and `declined` state
    transitions, 30-day cooldown, automatic superseding when `.oesnapshot`
    gains a URL, `--recheck`, and workspace-ID isolation.
  - Matching and publication: canonical `https://www.linkedin.com/in/<handle>`
    normalization, non-`/in/` rejection, duplicate-URL rejection across
    snapshot/run, zero-match omission of `updates.json`, review report
    generation, `resolve` follow-up publication, and `PreviewImportFile`
    validation.
- **Release versioning and contracts**: no tracked surface in
  `eng/compatibility-contracts.json` changes (`workspace.snapshot`,
  `import.schema`, and `workspace.sqlite` remain unchanged) and no desktop app
  UI changes are introduced; default `patch` release impact applies under
  [release versioning](agents/versioning.md).
