# Product releases

`release.yml` publishes only after a **successful `ci.yml` push run on main** in
`geevensingh/org-explorer`. It checks the run's source/repository/event and all
ordinary core/filesystem lanes, both desktop partitions (`people`, `workspace`),
both high-resolution partitions (`reading`, `context`) and `CI` again through
GitHub. Every required job must occur exactly once and succeed; all jobs pages
are inspected, and mixed singular/partitioned or unexpected native selections
are rejected. Current-main approval never falls back to a historical layout.
Historical original-product CI remains authenticated at its own revision:
the exact candidate's committed `ci.yml` blob selects its recognized original
layout (including high-resolution smoke when that revision required it).
The historical workflow blob identities are pinned in `ReleaseGitHub.ps1`;
missing jobs cannot select an older policy. Unrecognized workflows must satisfy
the full current layout, not a guessed historical subset.
PR, fork and manual CI runs
cannot authorize production. Ordinary CI still runs for every PR/main commit,
including repository documentation and tests.

A source-qualified `ci-retry-v1` trusted-main success may compose workers from
different producer attempts of that same run and exact candidate. Release
eligibility still comes from authenticated successful effective jobs, not a
selection report or timing-history reference. This does not reuse scale,
installer or publication evidence, waive current-main/signing checks, or make
PR/manual/fork CI eligible. See [retry selection and recovery](testing/ci-and-artifacts.md#retry-receipts-and-selection-reports).

## What causes a release

The comparison is the exact source SHA in the **last successfully published**
app release's `release-provenance.json`, validated against its immutable
lightweight `v{version}` tag. Failed drafts/prereleases are not comparison
baselines. No releases means an explicit first publication, initially `0.1.0`
from the app project. Subsequent versions increment the last published patch.
Already reserved version tags are skipped, never moved/reused; failed late
attempts can therefore leave gaps and unpublished drafts. Patch exhaustion fails
for an owner-reviewed policy change, rather than inventing a fourth component.

Classification includes `src`, assets/schemas, runtime dependencies and locks,
SDK/NuGet/MSBuild inputs, the pinned packager and production release scripts/
workflow. It also reads linked shipped resources from the source projects at
**both** comparison endpoints: Markdown copied into the app counts, as does a
removed shipped resource. Unknown inputs conservatively count as product.
Simple project-property and output-copy resource paths are included; unsupported
dynamic MSBuild resource expressions fail planning instead of silently excluding
their shipped effects.
Repository-only docs, tests, skills and unrelated test tooling normally do not.
Mixed changes count. A failed product attempt followed by a docs-only commit
still includes that pending product effect and gets a new attempt.

The Actions run's job summary explains the planning decision, with links to the
last published app and candidate source, plus the changed files. **No release
published - expected no-op** means the current app release remains unchanged;
scale verification and publication were intentionally skipped. This is a
successful outcome, not a publication failure. **Release planned - publication
pending** means product changes were detected, but does not claim that later
verification or publication succeeded; inspect those jobs for their outcome.

App assembly/package/feed versions are generated together. Import schema,
Workspace format and signed-update protocol versions remain independent,
deliberate compatibility contracts; a patch release changes none of them.

## Native application identity

The original C1 Person-reference artwork is `assets\app-icon.xaml`. Regenerate
the committed production ICO with `.\eng\Export-ApplicationIcon.ps1`; optional
`-PreviewDirectory .artifacts\icon-review` exports each frame for inspection.
The 16/20/24-pixel artwork is optically simplified, not a crop of the approved
comparison board. The ICO includes 16, 20, 24, 32, 40, 48, 64, 96, 128 and
256-pixel transparent 32-bit frames.

The app embeds those frames as both its native executable icon and WPF window
resource. `Package-Windows.ps1` gives the same ICO to the pinned Velopack tool
for setup, portable launcher and installed shell identity. The existing artifact
checks decode the ICO, compare real PE resources, inspect packaged `setup.ico`,
and check produced executable product/version metadata. They do not execute setup.
The isolated installed lifecycle additionally checks Desktop/Start shortcuts
and Installed Apps' actual icon targets after install, upgrade and reinstall.
Native icon pixels and existing window captures support hosted review; neither
packaging nor these assertions establishes small-size visual acceptance or
completion of the whole Person workspace refresh.

Branding does not add file associations, change the application ID or grant
publisher/update trust. Preserve the signing warnings and ordinary release gates.

## Publication gates and provenance

One non-cancelling production concurrency group covers planning, fresh scale
verification, packaging and publication. Every product attempt calls the same
`scale-verification.yml` used by nightly/manual checks, at the exact candidate.
That workflow runs non-UI performance, two isolated rich UI workers and their
strict union collector. The tail joins the prefix's actual complete logical
snapshot; it does not reseed equivalent data. Source-bound `ci-timing-v2`,
`ci-timing-v3` and `ci-timing-v4` use900s prefix safety/30m watchdog, while tail/non-UI keep660s/13m. Original candidate
sources retain their original660s/1050ms policy; artifacts cannot grant a newer
or higher ceiling. See the [canonical commands and artifact contract](testing/scale-verification.md#separate-scale-commands-and-results);
one rich worker cannot establish complete verification.

V4 changes only narrowly scoped post-verification native build-housekeeping
disposition: actual cleanup stays failed and may warn on an authenticated
disposable GitHub-hosted worker with intact raw/source proof and budget.
Fresh signed invocation provenance distinguishes checked-out candidate A from
its actual signer/controller B. Missing or rejected signatures, local/shared/
self-hosted scope, failed work, malformed artifacts and exhausted budgets still
fail. Signing overhead is not subtracted or given extra accepting time.
Build/DLL bytes are excluded from evidence; raw TRX, metrics, phases, lifecycle
and logical snapshots, cleanup errors and signed provenance remain.
No historical failure or release verdict is rewritten. See the
[exact scoped policy](ci-timing-policy-proposal.md).

The independent `lane-health.yml` observer reports release/renewal job phases
and available exact-attempt scale evidence after the source run completes.
Its history/comparisons never replace these fresh gates, delay publication or
rewrite a release verdict. A planning success with skipped scale/publication
remains a no-op, not executed release verification.

Current rich ordinary note durability retains its1,000-ms goal with the
owner-approved enforced1,500-ms inclusive p95 ceiling in both normal and held-export phases.
The collector requires honest goal/ceiling metadata and every original
during-typing/functional assertion. V3/v4 native rich-profile Save in both
phases also uses a1,000-ms goal/1,500-ms inclusive enforced p95 ceiling.
Historical v2 native-profile verdicts, ordinary/small-fixture and non-UI profile/
note one-second gates,
three-second stall and same-held capture proof remain unchanged. A known goal
miss within1,500ms is yellow even without a reference, not an absolute failure.
The release gate retains separate active timing records; no comparison or
collection availability replaces fresh proof or introduces a wait. See
[the exact result contract](testing/scale-verification.md#separate-scale-commands-and-results).

For active sources, `timing-comparison.json` retains the single fresh execution,
the already available compatible canonical reference (or explicit absence/read
error), policy, history snapshot and metric-specific envelope/headroom. Its one
execution cannot manufacture five-run serious-relative evidence. If a matching
complete five-execution cohort has already established approved serious red
against its pinned predecessor, the gate retains its evidence link and blocks
before publication. A running collection is never awaited. Later findings do
not rewrite earlier release artifacts or publication provenance. The ordinary
lane observer uses the same execution builder/evaluator for complete scale
unions; transfer/collection cost is not substituted for worker duration.

All jobs must succeed now. Publication downloads only this run/attempt's named
artifacts, verifies clean exact source and execution times, and revalidates the
complete named TRX/scenario results. Missing, stale, partial, skipped, failed,
cancelled or timed-out work blocks publication. Nightly success is diagnostic
evidence, not a deployment approval. Rerun **all** jobs after a failed attempt;
rerunning only the publisher cannot reuse previous-attempt scale artifacts.

The publisher checks main before planning and again before tag/draft creation
and immediately before promotion. It rechecks the successful-release baseline,
exact tag target, local inventory and GitHub-uploaded SHA256/lengths. An older
finishing candidate cannot deliberately replace a newer release/feed. GitHub
does not offer an atomic compare-main-and-publish API: the last remote check
immediately precedes promotion; the signed payload/tag still pin exact source
and bytes if main advances in that network interval. The serialization applies
to this workflow, not an owner concurrently editing GitHub Releases. Owners
must not manually move tags, replace assets or alter latest during publication.

Future app release descriptions begin with **Changes since the last successful
release**. They list every first-parent mainline commit subject, chronologically,
from the authenticated last published app source (exclusive) through the exact
authorized candidate (inclusive). Each entry links to its exact commit; a full
comparison link pins both source SHAs. Failed drafts/prereleases and intervening
metadata renewals never replace that original app baseline. Subjects are not
ranked or filtered by keywords or changed files: an earlier substantial product
change remains visible alongside its follow-up. First-parent history shows
squash/merge subjects without duplicating side-branch WIP commits.

A first product publication explicitly says there is no previous successful app
release and lists the complete mainline history through its candidate, without
inventing a comparison baseline. A separate **Technical provenance** section
retains `Source commit: <subject>` for the exact final candidate, plus the existing
source SHA, trusted CI, fresh complete scale-verification run, asset-provenance
reference and signing explanation. Subjects come from local Git at these exact
sources, never the checkout's HEAD, full commit bodies or fetched PR descriptions.
Padded inline code spans keep every subject's Unicode and Markdown-significant
punctuation literal, including embedded backticks, mentions and emoji syntax.
Git's UTF-8 history output is decoded explicitly, independently of the caller's
console code page; console replacement characters or mojibake are not valid
substitutes for the original subject.

Missing or shallow history, a non-ancestor/off-first-parent app baseline, an
empty range, or any empty/control-character subject stops publication explicitly
before any tag or draft is created. The process never manufactures a range or
silently drops an unusable entry. Historical release descriptions and
metadata-renewal descriptions are not changed.

Only a completely uploaded, verified **draft** becomes public/latest. Assets:

- Windows x64 setup, full `.nupkg`, and portable ZIP;
- `releases.win.json`, `assets.win.json`, `RELEASES`;
- unsigned `package-metadata.json` inventory;
- protocol-1 `org-explorer-update.win-x64.json`;
- `release-provenance.json`, recording source, comparison baseline, CI and fresh
  verification run IDs plus actual artifact SHA256/lengths.

The three feeds must identify the same full package/version. Legacy SHA1 is
checked for index consistency only; it is never authentication. There is no
unsigned feed fallback or second package selection.

Packaging accepts only normal product inputs. Archive checks reject Workspaces,
exports/configuration JSON, fixture/test assemblies, private-key formats and
debug material; compiled trust must byte-match the committed production public
resource and contain no controlled-effects marker. The private key stays in the
signing process, not a file, build property, artifact, log or package.

Tags and assets are never force-updated. An upload or stale-main failure leaves
an unpublished draft/tag; the next successful main attempt skips reserved tags
while still comparing against the last **published** product. Owners may inspect
and remove obsolete drafts after investigation, but automation does not overwrite
or promote them. A legacy/ambiguous public release without valid provenance
blocks planning and needs owner reconciliation, never an adjacent-commit guess.

## Owner-controlled prerequisites

Before real publication, the owner must:

1. Securely generate and retain the production NIST P-256 key outside repository,
   session and client outputs, using the separately supplied owner-run setup.
   This implementation does not generate/acquire a production key.
2. Set Actions secret **`ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8`** to **base64 DER
   PKCS#8** private-key bytes (not PEM, a certificate or public SPKI).
3. Set public Actions variable **`ORG_EXPLORER_UPDATE_KEY_ID`** to the active,
   case-sensitive embedded public-key ID.
4. Commit the matching **public-only** SPKI configuration in
   `src\OrgExplorer.Desktop\update-trust.json`, reviewed as part of the trusted
   bootstrap. The committed configuration contains the owner's public key; no
   private material is included. The signer derives public
   SPKI from the supplied private key and rejects absent, malformed, wrong-curve,
   unembedded or mismatched configuration before creating public artifacts.
   Adding the owner's public resource needs no signer-code change.
5. Merge the reviewed workflows to main so GitHub registers `workflow_run` and
   the reusable paths; allow Actions read and publication-job contents-write.
   Existing branch protection/required main CI is not bypassed or reconfigured.
6. Enable and monitor the daily metadata-renewal schedule below. Project-key authentication is not
   Windows publisher signing or initial-installer reputation. Never disable
   Windows protections, import a self-signed certificate or acquire a paid
   certificate as a hidden prerequisite.

### Expiry and safe renewal policy

Manifests are valid for **14 days**, within protocol 1's 31-day maximum.
`release.yml` evaluates renewal **daily at 09:17 UTC** once registered on main.
With no published app it does nothing: it cannot invent the first product release.
With more than seven days of authenticated validity remaining it also does
nothing. At seven days or less, including recovery after expiry, it renews
signed metadata without changing the app, Import, Workspace or protocol version.
Repeat evaluation of a successful renewal is a no-op until its next due window.

Renewal creates an immutable `metadata-v{appVersion}-{runId}-{attempt}` release
and lightweight tag pointing at the **original app source**, never current-main
binaries. The new signed payload still says `v{appVersion}` and pins the original
full package's exact versioned URL, filename, length and SHA256. Only issuance,
expiry and a signer already trusted by that original app may change. The original
app tag, package and all published assets remain untouched.

The latest-download bootstrap remains useful: setup, full package, portable ZIP,
all three Velopack indexes and `package-metadata.json` are copied byte-for-byte
from the original `v{appVersion}` release. Only the envelope and
`release-provenance.json` are new. Renewal provenance explicitly links the
original release ID/provenance SHA256, app source/version/tag/CI, current trusted
main controller/CI, preceding publication and fresh verification run.
Product-effect comparisons and generated app versions always use the last actual
app release, not intervening metadata releases.

The same non-cancelling production concurrency group covers product publication
and renewal, including fresh gates. Every due attempt freshly executes **both**
scale suites at the **original product SHA**; earlier release/nightly artifacts
cannot approve renewal. The controller must itself be current main with
successful required push CI. Original successful CI, tag/provenance, all remote
asset lengths/digests, signed original/current metadata and GitHub latest are
revalidated. Immediately before promotion it checks the controller and original/
latest snapshot again. Main moving, a competing product/renewal, missing/failed/
skipped scale work or partial upload leaves latest unchanged and any draft
unpublished. New daily runs/whole-run attempts allocate distinct metadata tags;
no force update, asset replacement or collision recovery overwrites anything.

The signer is checked against the public resource at the **original app commit**,
not a newer main resource. The downloaded original package's actual embedded
trust must match that source configuration (ignoring JSON formatting/line endings),
with no controlled-effects marker. The selected owner secret must derive a public
SPKI already embedded there. Current-main keys cannot substitute downloaded trust;
an unknown/new active key fails actionably and requires the ordinary bridge/
rebootstrap policy, not automatic rotation.

Scale fixtures persist an ordinary isolated `checkOnStartup: false` preference
before either scale scenario can launch a normal app. This prevents a historical,
production-trusted app from checking/downloading production updates during CI.
It changes no product default, runtime trust or test success path. The required
`update-settings` and installed-update scenarios are unchanged. Historical product
candidates lacking this runner regression are refused; ship a genuine bridge
product release rather than patching an historical candidate or weakening
exact-source verification.

Monitor schedule failures and signed expiry. GitHub schedules can be delayed or
disabled by repository inactivity/Actions policy; missing keys, unavailable
original provenance/assets, stale main or failed gates remain visible failures.
If renewal cannot complete before expiry, clients correctly report unverified
availability while local use remains available. Do not extend validity past
31 days, fabricate a docs-only app version, replace a public manifest in place,
or waive gates to hide that outage.
Old-key bridge/rebootstrap policy remains [unchanged](update-protocol.md#rotation-and-authenticated-automatic-application).

## Safe hosted proof before merge

**Product release rehearsal** (`release-verification.yml`) is a reusable,
non-publishing workflow. It has no separate **Run workflow** button. In Actions,
open **Continuous integration**, select **Run workflow**, choose the candidate
branch and enable `run_release_verification` ("Rehearse a product release with
test keys; never publish"). The option is **manual-only and defaults to false**.
Its jobs and evidence appear inside that CI run, not as separate runs on the
reusable workflow's page.

The equivalent command, on a pushed candidate branch with the
repository-authorized account, is:

```powershell
gh workflow run ci.yml --repo geevensingh/org-explorer --ref YOUR_PUSHED_BRANCH -f run_release_verification=true
gh run list --repo geevensingh/org-explorer --workflow ci.yml --event workflow_dispatch --limit 5
gh run view YOUR_RUN_ID --repo geevensingh/org-explorer --json headSha,status,conclusion,jobs
gh run watch YOUR_RUN_ID --repo geevensingh/org-explorer --exit-status
```

Do not also set the older scale flag: release verification already calls both
exact commands. Check `headSha`, all four required CI lanes, both fresh scale
jobs and the packaging job. `CI` alone still attests only its four smoke/core lanes,
not either complete scale workload.
The bridge uses no production secrets and has no contents-write permission.
It packages real runtime-included fixture binaries, signs with an in-memory
ephemeral key, validates all feeds/manifests and performs a genuine metadata-only
renewal of that exact package with identical bootstrap bytes and unchanged app
version. It verifies repeat evaluation is a no-op, then rebuilds and checks production
trust isolation. It never installs, downloads a production update, or publishes.
Only named JSON evidence is uploaded; test packages/private material are not.
This is not owner-key provisioning, public release, Windows publisher trust,
Windows 11 client certification or installed lifecycle evidence.

Local non-UI contract checks:

```powershell
.\tests\Release.Tests.ps1
.\tests\Release.Gates.Tests.ps1
.\tests\Release.Publication.Tests.ps1
.\tests\Release.Renewal.Tests.ps1
.\tests\Release.Payload.Tests.ps1
.\tests\Release.Workflow.Tests.ps1
.\tests\Update.TrustLifetime.Tests.ps1
```

Publication-effect tests use controlled fake GitHub responses and bytes, not
real public releases. Actual UI/scale/installer verification remains hosted only.
