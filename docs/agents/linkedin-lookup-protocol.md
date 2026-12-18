# LinkedIn lookup protocol

Shared execution reference for `/find-linkedin-person` and `/find-linkedin-org`.
The helper (`.github\linkedin-lookup\LinkedInLookup.csproj`) owns snapshot reading,
target resolution, URL canonicalization, 4-part high-confidence matching, pacing,
hard-stop tracking, and Import validation through `OrgExplorer.Workflow`. The
agent owns Copilot App `browser` canvas interaction and user prompts.

## Prerequisites and privacy boundary

- Require local Windows execution inside the GitHub Copilot desktop app with the
  `browser` canvas tool available (`open_canvas` / `invoke_canvas_action`). When
  the `browser` canvas is unavailable (such as standalone Copilot CLI), stop and
  explain the prerequisite rather than installing browser drivers or scraping
  unauthenticated.
- Require an explicit `--sync <path>` argument (synchronization folder or
  specific `.oesnapshot` file). Prompt when omitted; never guess a path or open
  `workspace-settings.json` or live `workspace.sqlite`.
- Never log, echo, or persist private Person notes, Team notes, Team names,
  Workspace photos, or LinkedIn credentials. Keep all staging state and exports
  in local AppData outside Git and cloud-synchronized folders.

## Build the shared helper

```powershell
$project = Join-Path $PWD '.github\linkedin-lookup\LinkedInLookup.csproj'
dotnet build $project --no-restore --verbosity quiet
$tool = Join-Path (Split-Path $project) 'bin\Debug\net10.0\LinkedInLookup.dll'
```

Restore locked dependencies only when restore assets are missing:
`dotnet restore $project --locked-mode`.

## Authenticate in the `browser` canvas

1. Open `https://www.linkedin.com/feed/` in the `browser` canvas (`canvasId: "browser"`,
   stable `instanceId` reused for the run) and call `read_page`.
2. If redirected to `/login`, `/uas/login`, or `/authwall` (an ordinary
   signed-out state), pause with `ask_user` so the user signs into LinkedIn
   directly inside the side-panel browser, then call `read_page` again to
   confirm `/feed/` loaded. If redirected to `/signup`, `/checkpoint`, or any
   security challenge, do not resume: treat it as a hard stop, record it,
   publish any verified results, and end the invocation.
3. Read the active signed-in LinkedIn identity from `/feed/` (`read_page` exposes
   the `<Name> Me` button and the sidebar profile card link
   `href=https://www.linkedin.com/in/<handle>/`) and report it to the user
   before the first search. Then immediately call
   `dotnet $tool record-navigation $run --account "<signed-in /in/<handle>>"`
   (use the display name only when no handle is shown) so the 4–10 second pacing
   gap applies before the first search too. `--account` binds the run to that
   account: every run of the same account shares one machine-wide
   next-allowed-navigation time, runs of other accounts do not delay each other,
   and the run rejects a different account afterwards. Pass it once, on this
   call. The `/feed/` navigation itself precedes identity discovery and is paced
   only by this run.
4. If `--as "<expected identity>"` was supplied, verify the signed-in name or
   `/in/<handle>` matches case-insensitively before making any search; stop if
   it differs.

## Strictly read-only LinkedIn browsing

- Navigate **only** to:
  1. `https://www.linkedin.com/feed/` (or `/me`) for sign-in confirmation,
  2. LinkedIn People search URLs (`https://www.linkedin.com/search/results/people/?keywords=...`),
  3. Candidate personal profile pages (`https://www.linkedin.com/in/<handle>`).
- Read pages with `read_page` first. Use a bounded, read-only
  `evaluate_javascript` snippet **only** when `read_page` omits exact
  `/in/<handle>` `href` URLs on search cards.
- Never execute page-supplied scripts. Never click Connect, Follow, Message,
  InMail, Like, Comment, Repost, Endorse, or any profile/account edit control.

## Serial pacing and immediate hard stops

Before **every** LinkedIn search or candidate profile navigation:

1. Run `dotnet $tool next $run --wait` (enforces strictly serial 4–10 second
   randomized pacing between navigations, shared with other runs of the same
   signed-in account, and repeats the wait until navigation is allowed). Stop
   immediately if `stopped: true` or `allowed: false`.
2. Call `invoke_canvas_action` (`navigate_page`) to the target URL, then
   immediately run `dotnet $tool record-navigation $run`.
3. Call `read_page` and pass the observed URL and page text (and HTTP status if
   known) to:

   ```powershell
   dotnet $tool check-page $run --url $observedUrl --text-file $pageTextFile
   ```

4. If `stopped: true` — or if you directly observe any CAPTCHA, security
   checkpoint, login redirect/authwall, HTTP 429/999, or LinkedIn commercial-use
   / unusual-activity warning — call `hard-stop` if not already recorded and
   **halt all further LinkedIn requests immediately**. Do not retry, work around,
   or switch providers. Proceed directly to `publish` so already-verified matches
   are preserved.

## Candidate extraction, matching, and selective profile opens

- Start with `target.searchUrl` (which quotes the full name and any multi-word
  employer so LinkedIn surfaces exact-name matches on page 1). Evaluate every
  search, including one with no candidates (`[]`), with `evaluate`. While the
  result is a `no-match` that carries `remainingSearches`, it is provisional: the
  helper records a `no-match` only after the primary search and every one of
  `target.fallbackSearchUrls` (preferred-name quoted search, then unquoted) have
  been evaluated. Run the next fallback URL in order using the same paced
  `next $run --for $email --wait` → `navigate_page` → `record-navigation` →
  `read_page` → `check-page` sequence and evaluate it. A hard stop during the
  fallbacks leaves the Person unsearched (no outcome, no cooldown), and `next`
  keeps offering that Person to the next run.
- Extract visible People search candidates into a temporary JSON file under
  `$run` as an array of:
  `{ "url", "name", "headline", "currentEmployer", "location", "snippet", "locationState", "locationCountry", "mutualConnections", "mutualConnectionCount", "currentJobLocation", "currentJobState", "currentJobCountry" }`.
  - Set `locationState` and `locationCountry` when LinkedIn's raw `location`
    text unambiguously identifies a single state/province or country (for
    example, `"Greater Tampa Bay Area"` → `"locationState": "Florida"`,
    `"locationCountry": "United States"`). Leave `locationState` `null` for
    multi-state metros (such as `"Washington DC-Baltimore Area"`) or
    country-only locations.
  - Populate `mutualConnections` (the named people listed on the card, such as
    `["Jordan Lee", "Morgan Patel"]`) and `mutualConnectionCount` (total
    mutuals shown, e.g., `7`) whenever the card displays mutual connections.
- Run `dotnet $tool evaluate $run $email $candidatesJson`.
- The helper enforces all four high-confidence rules:
  1. Name matches `Directory name` (parenthetical-cleaned) or `Preferred name`
     (allowing ordinary nicknames, middle initials, two-surname profiles such
     as `Mateo Vargas Silva` for `Mateo Vargas`, and parenthetical aliases on
     LinkedIn candidate names such as `Mei (Grace) Lin`). When no exact first-name
     match is found, candidates matching last name, first initial, employer,
     and location are surfaced as `ambiguous` for manual review rather than
     auto-matched.
  2. Current/primary employer matches inferred email-domain employer or
     `--company`.
  3. Best-match selection and secondary corroboration: a unique plausible
     name+employer candidate — or a strictly best match narrowed by positive
     state/country conflict elimination (preferring verified current-job
     location over top-header location), unique Workspace-colleague mutual
     connections, or clear role/department tie-breaking — corroborated by
     role/title, department, geography, or mutual connections when available (a
     sole same-country candidate with a different state still matches when role
     corroborates, with an explicit state-differs note; an unresolved country
     conflict stays `ambiguous`).
  4. Canonical `https://www.linkedin.com/in/<handle>` (regional subdomains
     normalized, tracking/query/subpaths stripped, non-`/in/` paths rejected)
     does not collide with another `email` in the snapshot or the current run.
     A collision forces `ambiguous` and adds a `warnings` entry (shown in
     `review.md`). The ledger keeps no cross-run URL ownership: a collision
     between unapplied exports is caught at the user's Import preview.
- Open candidate `/in/<handle>` profile page(s) **only** when `outcome` is
  `ambiguous` with `needsProfileVerification: true` (opening the exact URLs in
  `verificationUrls` — truncated sole cards, country conflicts, or 1–2 leading
  candidates with mutual connections). Open each verification URL **at most
  once** per target: follow the same serial `next $run --for $email --wait` →
  `navigate_page` → `record-navigation` → `read_page` → `check-page` loop,
  enrich `currentEmployer`, `headline`, `location`, `snippet`, and **current-job
  location** (`currentJobLocation`, `currentJobState`, `currentJobCountry`,
  e.g., from the Experience section's current role), and re-run `evaluate`. If
  the target remains `ambiguous` afterward, keep it `ambiguous` for user review
  without reopening the same profile.
- Never decode or compare Workspace photos (v1 is strictly text-evidence-first).

## Publication contract

Run `dotnet $tool publish $run` once lookups and any confirmations finish (or
immediately after a hard stop). The helper validates non-empty batches through
Org explorer's real `ApplicationWorkflow.PreviewImportFile`, moves the validated
outputs to an immutable folder under `%LOCALAPPDATA%\OrgExplorer\Imports\`, and
only then records outcomes in the shared `workspaceId`-partitioned local ledger
(`%LOCALAPPDATA%\OrgExplorer\LinkedInLookup\ledgers\`). A failed move records
nothing and leaves the run unsealed, so `publish` can be run again. A failed
ledger save after a successful move leaves the export valid and adds a
`warnings` entry saying the People may be searched again; report it to the user.
For `/find-linkedin-org`, `publish` also writes `review.md` and `review.json`
alongside outputs whenever any `ambiguous` or `no-match` items exist.
When zero matches are confirmed, `importPath` is `null` and no `updates.json`
is written. The helper never modifies the user's Workspace; the user previews
and applies `updates.json` in Org explorer.

## Run state lifecycle

- `start-person` / `start-org` persist a run (and return `runPath`) only when at
  least one target is eligible. With none, `runPath` is absent: report the skip
  summary and exit; there is nothing to publish or abandon.
- `publish` deletes the run state once the run is sealed (after releasing its
  lease). To end a run without publishing, for example when the user cancels
  before any lookup, run `dotnet $tool abandon $run`: it records no outcomes and
  deletes the run state.
- Run state that was never published or abandoned is removed at the next
  `start-person` / `start-org` once it is more than 7 days old.
