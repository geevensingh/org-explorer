using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using OrgExplorer.LinkedInLookup;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Collection("RealOsProcessAndFilesystem")]
[Trait("Category", "Filesystem")]
public sealed class LinkedInOrgLookupTests : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", ".test-workspaces",
        "linkedin-org-" + Guid.NewGuid().ToString("N")));

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));

    private string Local(string name) => Path.Combine(root, name);
    private string StateRoot => Local("state");
    private string ImportsRoot => Local("imports");

    private (string WorkspaceDir, string SyncFolder, Guid WorkspaceId) CreateOrgSnapshot(string name = "org")
    {
        var workspaceDir = Local(name + "-ws");
        var syncFolder = Local(name + "-sync");
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(workspaceDir), workflow.Status);
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "99000000-0000-4000-8000-000000000001",
              "observedAt": "2026-12-01T17:00:00Z",
              "producer": "LinkedIn org test",
              "people": [
                {
                  "email": "ceo@contoso.com",
                  "displayName": "Casey Executive",
                  "jobTitle": "Chief Executive Officer",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "linkedInProfileUrl": "https://www.linkedin.com/in/casey-exec",
                  "managerEmail": null
                },
                {
                  "email": "vp@contoso.com",
                  "displayName": "Morgan VP",
                  "jobTitle": "VP Engineering",
                  "department": "Cloud Platform",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "managerEmail": "ceo@contoso.com"
                },
                {
                  "email": "dir.a@contoso.com",
                  "displayName": "Alice Director",
                  "jobTitle": "Engineering Director",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "linkedInProfileUrl": "https://www.linkedin.com/in/alice-director",
                  "managerEmail": "vp@contoso.com"
                },
                {
                  "email": "dir.b@contoso.com",
                  "displayName": "Bob Director",
                  "jobTitle": "Product Director",
                  "officeState": "Texas",
                  "officeCountry": "United States",
                  "managerEmail": "vp@contoso.com"
                },
                {
                  "email": "v-lead@contoso.com",
                  "displayName": "Victor Vendor",
                  "jobTitle": "Vendor Lead",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "managerEmail": "vp@contoso.com"
                },
                {
                  "email": "archived.rep@contoso.com",
                  "displayName": "Jordan Archived",
                  "jobTitle": "Former Engineer",
                  "managerEmail": "vp@contoso.com",
                  "archived": true
                },
                {
                  "email": "ic.a1@contoso.com",
                  "displayName": "Avery Engineer",
                  "jobTitle": "Senior Software Engineer",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "managerEmail": "dir.a@contoso.com"
                },
                {
                  "email": "ic.b1@contoso.com",
                  "displayName": "Brianna Analyst",
                  "jobTitle": "Senior Program Manager",
                  "officeState": "Texas",
                  "officeCountry": "United States",
                  "managerEmail": "dir.b@contoso.com"
                },
                {
                  "email": "ic.under.vendor@contoso.com",
                  "displayName": "Devon Employee",
                  "jobTitle": "Software Engineer",
                  "officeState": "California",
                  "officeCountry": "United States",
                  "managerEmail": "v-lead@contoso.com"
                },
                {
                  "email": "outside@contoso.com",
                  "displayName": "Olivia Outside",
                  "jobTitle": "Finance VP",
                  "officeState": "New York",
                  "officeCountry": "United States",
                  "managerEmail": "ceo@contoso.com"
                }
              ]
            }
            """);
        Assert.True(import.CanApply, string.Join("; ", import.Errors));
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        return (workspaceDir, syncFolder, workflow.Synchronization.WorkspaceId!.Value);
    }

    [Fact]
    public void StartOrgRun_traverses_breadth_first_filters_archived_vendors_and_existing_and_applies_limit_to_eligible_only()
    {
        var (_, syncFolder, workspaceId) = CreateOrgSnapshot();

        // Default run (Vendors excluded, --limit 2):
        // Subtree under vp@contoso.com:
        // Tier 0: vp@contoso.com (eligible #1)
        // Tier 1: archived.rep (skipped-archived), dir.a (skipped-existing), dir.b (eligible #2), v-lead (skipped-vendor)
        // Tier 2: ic.a1 (eligible #3), ic.b1 (eligible #4), ic.under.vendor (eligible #5 — active Employee under Vendor Manager!)
        var capped = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "Morgan VP",
            limit: 2,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.Equal(workspaceId, capped.WorkspaceId);
        Assert.Empty(capped.UnresolvedTargets);
        Assert.Equal(["vp@contoso.com", "dir.b@contoso.com"], capped.Targets.Select(t => t.Email).ToArray());
        Assert.Single(capped.SkippedExisting);
        Assert.Equal("dir.a@contoso.com", capped.SkippedExisting[0].Email);
        Assert.Equal(1, capped.SkippedArchivedCount);
        Assert.Equal(1, capped.SkippedVendorCount);
        Assert.Equal(0, capped.SkippedCooldownCount);
        Assert.Equal(3, capped.RemainingInSubtree);

        // Opt-in --include-vendors with high limit returns exact breadth-first order including v-lead at Tier 1.
        var withVendors = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            includeVendors: true,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.Equal(
            ["vp@contoso.com", "dir.b@contoso.com", "v-lead@contoso.com", "ic.a1@contoso.com", "ic.b1@contoso.com", "ic.under.vendor@contoso.com"],
            withVendors.Targets.Select(t => t.Email).ToArray());
        Assert.Equal(0, withVendors.SkippedVendorCount);
        Assert.Equal(1, withVendors.SkippedArchivedCount);
        Assert.Equal(0, withVendors.RemainingInSubtree);
    }

    [Fact]
    public void StartOrgRun_rejects_archived_root_and_handles_zero_eligible_people_cleanly()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("zero-check");

        var error = Assert.Throws<InvalidOperationException>(() => LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "archived.rep@contoso.com",
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock));
        Assert.Contains("/find-linkedin-person", error.Message, StringComparison.OrdinalIgnoreCase);

        // A subtree whose sole active Person (dir.a) already has a LinkedIn URL except ic.a1 -> make a fresh 1-person populated snapshot.
        using var populated = ApplicationWorkflow.CreateFileBacked();
        Assert.True(populated.OpenWorkspace(Local("all-done-ws")), populated.Status);
        var import = populated.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "99000000-0000-4000-8000-000000000002",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                {
                  "email": "boss@contoso.com",
                  "displayName": "Boss Person",
                  "linkedInProfileUrl": "https://www.linkedin.com/in/boss-person",
                  "managerEmail": null
                },
                {
                  "email": "v-helper@contoso.com",
                  "displayName": "Vendor Helper",
                  "managerEmail": "boss@contoso.com"
                },
                {
                  "email": "past@contoso.com",
                  "displayName": "Past Employee",
                  "managerEmail": "boss@contoso.com",
                  "archived": true
                }
              ]
            }
            """);
        Assert.True(populated.ApplyImport(import.Id), populated.Status);
        var doneSync = Local("all-done-sync");
        Assert.True(populated.ConfigureSynchronizationFolder(doneSync), populated.Status);
        Assert.True(populated.SyncNow(), populated.Status);

        var emptyRun = LinkedInLookupSession.StartOrgRun(
            syncPath: doneSync,
            rootTarget: "boss@contoso.com",
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.Empty(emptyRun.Targets);
        Assert.Single(emptyRun.SkippedExisting);
        Assert.Equal(1, emptyRun.SkippedArchivedCount);
        Assert.Equal(1, emptyRun.SkippedVendorCount);
        Assert.Equal(0, emptyRun.RemainingInSubtree);

        // A run with nothing to search is not persisted, so there is nothing to open or publish.
        Assert.Null(emptyRun.RunPath);
        Assert.False(Directory.Exists(Path.Combine(StateRoot, ".staging")));
        Assert.False(Directory.Exists(ImportsRoot));
    }

    [Fact]
    public void OutcomeLedger_enforces_30_day_cooldown_supersedes_staged_on_snapshot_url_and_isolates_workspaces()
    {
        var (workspaceDir, syncFolder, _) = CreateOrgSnapshot("ledger");

        // Run 1: stage vp, mark dir.b ambiguous, mark ic.a1 no-match.
        var run1 = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 3,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(["vp@contoso.com", "dir.b@contoso.com", "ic.a1@contoso.com"],
            run1.Targets.Select(t => t.Email).ToArray());

        PublishResult pub1;
        using (var s1 = LinkedInLookupSession.Open(run1.RunPath, clock))
        {
            Assert.Equal("matched", s1.EvaluateCandidates("vp@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]).Outcome);
            Assert.Equal("ambiguous", s1.EvaluateCandidates("dir.b@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/bob-dir-1", "Bob Director",
                    "Product Director at Contoso", "Contoso", "Austin, Texas, United States", null),
                new LinkedInCandidate("https://www.linkedin.com/in/bob-dir-2", "Bob Director",
                    "Product Director at Contoso", "Contoso", "Dallas, Texas, United States", null)
            ]).Outcome);
            Assert.Equal("no-match", EvaluateEverySearch(s1, "ic.a1@contoso.com", []).Outcome);
            pub1 = s1.Publish();
        }
        Assert.NotNull(pub1.ImportPath);

        // At t + 29 days, all 3 are still suppressed by the 30-day cooldown.
        clock.Advance(TimeSpan.FromDays(29));
        var run2 = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(3, run2.SkippedCooldownCount);
        Assert.Equal(["ic.b1@contoso.com", "ic.under.vendor@contoso.com"],
            run2.Targets.Select(t => t.Email).ToArray());

        // Apply Run 1's updates.json to the real Workspace and sync -> vp now has a snapshot URL,
        // automatically superseding vp's staged ledger entry.
        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
            var preview = app.PreviewImportFile(pub1.ImportPath!);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
            Assert.True(app.ApplyImport(preview.Id), app.Status);
            Assert.True(app.SyncNow(), app.Status);
        }

        var runAfterSync = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Contains(runAfterSync.SkippedExisting, p => p.Email == "vp@contoso.com");
        Assert.Equal(2, runAfterSync.SkippedCooldownCount);

        // A separate Workspace with identical emails has its own isolated ledger (zero cooldowns at t + 29 days).
        var (_, otherSync, _) = CreateOrgSnapshot("isolated");
        var otherRun = LinkedInLookupSession.StartOrgRun(
            syncPath: otherSync,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(0, otherRun.SkippedCooldownCount);
        Assert.Contains(otherRun.Targets, t => t.Email == "vp@contoso.com");

        // At t + 30 days, ambiguous and no-match cooldowns expire; vp remains skipped as existing.
        clock.Advance(TimeSpan.FromDays(1));
        var runExpired = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(0, runExpired.SkippedCooldownCount);
        Assert.Contains(runExpired.Targets, t => t.Email == "dir.b@contoso.com");
        Assert.Contains(runExpired.Targets, t => t.Email == "ic.a1@contoso.com");
        Assert.DoesNotContain(runExpired.Targets, t => t.Email == "vp@contoso.com");
    }

    [Fact]
    public void OutcomeLedger_shares_state_with_person_skill_keeps_no_cross_run_url_ownership_and_honors_declined_and_recheck()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("shared");

        // /find-linkedin-person stages vp and declines dir.b, writing both to the shared ledger.
        var personRun = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["vp@contoso.com", "dir.b@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        using (var ps = LinkedInLookupSession.Open(personRun.RunPath, clock))
        {
            Assert.Equal("matched", ps.EvaluateCandidates("vp@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]).Outcome);
            ps.DeclinePerson("dir.b@contoso.com");
            ps.Publish();
        }

        // vp's staged URL is not reserved across runs: only the snapshot and the current run are checked, and a
        // collision between unapplied exports is caught at the user's Import preview.
        var personRun2 = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["ic.a1@contoso.com", "dir.b@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        // /find-linkedin-person ignores declined/cooldown skips for explicit targets.
        Assert.Equal(["ic.a1@contoso.com", "dir.b@contoso.com"],
            personRun2.Targets.Select(t => t.Email).ToArray());

        using (var ps2 = LinkedInLookupSession.Open(personRun2.RunPath, clock))
        {
            var crossRun = ps2.EvaluateCandidates("ic.a1@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/MORGAN-VP/?trk=1", "Avery Engineer",
                    "Senior Software Engineer at Contoso", "Contoso", "Seattle, WA", null)
            ]);
            Assert.Equal("matched", crossRun.Outcome);
            Assert.Equal("https://www.linkedin.com/in/morgan-vp",
                ps2.ConfirmSelection("ic.a1@contoso.com", "https://www.linkedin.com/in/morgan-vp").LinkedInProfileUrl);
        }

        // /find-linkedin-person with unresolved ambiguous or no-match writes NO review files and does NOT suppress /find-linkedin-org.
        var personUnresolved = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["ic.a1@contoso.com", "ic.b1@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        PublishResult personPub;
        using (var pu = LinkedInLookupSession.Open(personUnresolved.RunPath, clock))
        {
            Assert.Equal("no-match", EvaluateEverySearch(pu, "ic.a1@contoso.com", []).Outcome);
            Assert.Equal("ambiguous", pu.EvaluateCandidates("ic.b1@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/brianna-1", "Brianna Analyst",
                    "Senior Program Manager at Contoso", "Contoso", "Austin, Texas, United States", null),
                new LinkedInCandidate("https://www.linkedin.com/in/brianna-2", "Brianna Analyst",
                    "Senior Program Manager at Contoso", "Contoso", "Dallas, Texas, United States", null)
            ]).Outcome);
            personPub = pu.Publish();
        }
        Assert.Null(personPub.ImportPath);
        Assert.Null(personPub.ReviewMarkdownPath);
        Assert.Null(personPub.ReviewJsonPath);

        // Immediately (within 30-day window), vp (staged) and dir.b (declined) are suppressed on -org,
        // while ic.a1 (no-match) and ic.b1 (ambiguous) from -person were NOT suppressed.
        var immediateOrg = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(2, immediateOrg.SkippedCooldownCount);
        Assert.Contains(immediateOrg.Targets, t => t.Email == "ic.a1@contoso.com");
        Assert.Contains(immediateOrg.Targets, t => t.Email == "ic.b1@contoso.com");

        // After 40 days, vp's 30-day staged cooldown expires, while dir.b stays skipped as declined.
        clock.Advance(TimeSpan.FromDays(40));
        var orgWithoutRecheck = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(1, orgWithoutRecheck.SkippedCooldownCount);
        Assert.Contains(orgWithoutRecheck.Targets, t => t.Email == "vp@contoso.com");
        Assert.Contains(orgWithoutRecheck.Targets, t => t.Email == "ic.a1@contoso.com");
        Assert.Contains(orgWithoutRecheck.Targets, t => t.Email == "ic.b1@contoso.com");
        Assert.DoesNotContain(orgWithoutRecheck.Targets, t => t.Email == "dir.b@contoso.com");

        // --recheck overrides declined (and all ledger skips) while still skipping existing snapshot URLs (dir.a).
        var orgWithRecheck = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            recheck: true,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(0, orgWithRecheck.SkippedCooldownCount);
        Assert.Contains(orgWithRecheck.Targets, t => t.Email == "dir.b@contoso.com");
        Assert.Single(orgWithRecheck.SkippedExisting);
        Assert.Equal("dir.a@contoso.com", orgWithRecheck.SkippedExisting[0].Email);
    }

    [Fact]
    public void OutcomeLedger_loads_legacy_url_reservations_ignores_them_and_never_writes_url_ownership()
    {
        var (_, syncFolder, workspaceId) = CreateOrgSnapshot("legacy-ledger");
        var ledgerFile = Path.Combine(StateRoot, "ledgers", $"{workspaceId:D}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(ledgerFile)!);
        File.WriteAllText(ledgerFile, $$"""
            {
              "schemaVersion": 1,
              "workspaceId": "{{workspaceId:D}}",
              "entries": {
                "dir.b@contoso.com": { "email": "dir.b@contoso.com", "state": "no-match", "recordedAt": "2026-12-16T17:00:00+00:00" },
                "vp@contoso.com": { "email": "vp@contoso.com", "state": "staged", "recordedAt": "2026-12-16T17:00:00+00:00", "linkedInProfileUrl": "https://www.linkedin.com/in/legacy-vp", "batchId": "99000000-0000-4000-8000-0000000000aa" }
              },
              "publishedUrlReservations": { "https://www.linkedin.com/in/legacy-vp": "vp@contoso.com" }
            }
            """);

        // Cooldown entries from the legacy file still apply.
        var org = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder, rootTarget: "vp@contoso.com", limit: 25,
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(2, org.SkippedCooldownCount);

        // The legacy reservation no longer reserves the URL for vp: another Person's evaluation matches it.
        var person = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["ic.a1@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        PublishResult published;
        using (var session = LinkedInLookupSession.Open(person.RunPath, clock))
        {
            Assert.Equal("matched", session.EvaluateCandidates("ic.a1@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/legacy-vp", "Avery Engineer",
                    "Senior Software Engineer at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]).Outcome);
            published = session.Publish();
        }
        Assert.NotNull(published.ImportPath);

        // Saving the ledger drops the reservation data and stores only per-email outcomes.
        using var saved = JsonDocument.Parse(File.ReadAllText(ledgerFile));
        Assert.Equal(["schemaVersion", "workspaceId", "entries"],
            saved.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(["dir.b@contoso.com", "ic.a1@contoso.com", "vp@contoso.com"],
            saved.RootElement.GetProperty("entries").EnumerateObject().Select(property => property.Name).ToArray());
    }

    [Fact]
    public void Publish_review_report_warns_when_a_candidate_url_is_already_used_in_the_snapshot_or_earlier_in_the_run()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("duplicate-warning");
        var pub = PublishOrgReview(syncFolder, 3,
            ("vp@contoso.com", "matched",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]),
            ("dir.b@contoso.com", "ambiguous",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/ALICE-DIRECTOR/?trk=1", "Bob Director",
                    "Product Director at Contoso", "Contoso", "Austin, Texas, United States", null)
            ]),
            ("ic.a1@contoso.com", "ambiguous",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Avery Engineer",
                    "Senior Software Engineer at Contoso", "Contoso", "Redmond, Washington, United States", null)
            ]));

        var markdown = File.ReadAllText(pub.ReviewMarkdownPath!);
        Assert.Contains("**Warning:** Duplicate URL", markdown, StringComparison.Ordinal);
        Assert.Contains("dir.a@contoso.com", markdown, StringComparison.Ordinal);
        Assert.Contains("vp@contoso.com", markdown, StringComparison.Ordinal);
        Assert.Equal(2, markdown.Split("**Warning:**").Length - 1);

        var loaded = LinkedInReviewResolver.Load(pub.BatchId.ToString("D"), stateRoot: StateRoot, importsRoot: ImportsRoot);
        Assert.All(loaded.Items, item => Assert.Single(item.Item.Warnings!));
    }

    [Fact]
    public void OutcomeLedger_keeps_an_explicit_decline_over_stale_runs_and_automatic_outcomes_until_recheck_or_a_new_decision()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("decline-precedence");
        var avery = new[]
        {
            new LinkedInCandidate("https://www.linkedin.com/in/avery-1", "Avery Engineer",
                "Senior Software Engineer at Contoso", "Contoso", "Redmond, Washington, United States", null),
            new LinkedInCandidate("https://www.linkedin.com/in/avery-2", "Avery Engineer",
                "Senior Software Engineer at Contoso", "Contoso", "Bellevue, Washington, United States", null)
        };

        // Org run A starts before any decline and records an automatic outcome for dir.b.
        var runA = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var sessionA = LinkedInLookupSession.Open(runA.RunPath, clock))
        {
            Assert.Equal("no-match", EvaluateEverySearch(sessionA, "dir.b@contoso.com", []).Outcome);

            // The user then declines dir.b and ic.a1 through /find-linkedin-person.
            clock.Advance(TimeSpan.FromMinutes(1));
            var declineRun = LinkedInLookupSession.StartPersonRun(
                syncFolder, ["dir.b@contoso.com", "ic.a1@contoso.com"],
                stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
            using (var declineSession = LinkedInLookupSession.Open(declineRun.RunPath, clock))
            {
                declineSession.DeclinePerson("dir.b@contoso.com");
                declineSession.DeclinePerson("ic.a1@contoso.com");
                declineSession.Publish();
            }

            // Stale run A evaluates ic.a1 afterwards and then completes: neither its older dir.b outcome nor its
            // newer automatic ic.a1 outcome may overwrite the decline.
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal("ambiguous", sessionA.EvaluateCandidates("ic.a1@contoso.com", avery).Outcome);
            sessionA.Publish();
        }

        clock.Advance(TimeSpan.FromDays(40));
        var afterStaleRun = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(2, afterStaleRun.SkippedCooldownCount);
        Assert.DoesNotContain(afterStaleRun.Targets, t => t.Email is "dir.b@contoso.com" or "ic.a1@contoso.com");

        // --recheck supersedes the decline for dir.b.
        var recheckRun = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, recheck: true,
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var recheckSession = LinkedInLookupSession.Open(recheckRun.RunPath, clock))
        {
            Assert.Equal("no-match", EvaluateEverySearch(recheckSession, "dir.b@contoso.com", []).Outcome);
            recheckSession.Publish();
        }

        // A new explicit user decision supersedes the decline for ic.a1.
        clock.Advance(TimeSpan.FromMinutes(1));
        var confirmRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["ic.a1@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var confirmSession = LinkedInLookupSession.Open(confirmRun.RunPath, clock))
        {
            confirmSession.ConfirmSelection("ic.a1@contoso.com", "https://www.linkedin.com/in/avery-confirmed");
            confirmSession.Publish();
        }

        // Once their 30-day cooldowns lapse both are searchable again; a surviving decline would keep them skipped.
        clock.Advance(TimeSpan.FromDays(31));
        var afterSupersede = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(0, afterSupersede.SkippedCooldownCount);
        Assert.Contains(afterSupersede.Targets, t => t.Email == "dir.b@contoso.com");
        Assert.Contains(afterSupersede.Targets, t => t.Email == "ic.a1@contoso.com");
    }

    [Fact]
    public void OutcomeLedger_orders_decisions_by_decision_time_so_a_stale_decline_never_overwrites_a_newer_staged_decision()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("decision-order");

        var staleRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["dir.b@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using var staleSession = LinkedInLookupSession.Open(staleRun.RunPath, clock);
        staleSession.DeclinePerson("dir.b@contoso.com");

        clock.Advance(TimeSpan.FromMinutes(1));
        var newerRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["dir.b@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var newerSession = LinkedInLookupSession.Open(newerRun.RunPath, clock))
        {
            newerSession.ConfirmSelection("dir.b@contoso.com", "https://www.linkedin.com/in/bob-newer-pick");
            newerSession.Publish();
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        staleSession.Publish();

        // The staged decision is the latest: its 30-day cooldown lapses, whereas a decline would persist.
        clock.Advance(TimeSpan.FromDays(31));
        var later = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Contains(later.Targets, t => t.Email == "dir.b@contoso.com");
    }

    [Fact]
    public void ResolveReview_history_never_overrides_a_newer_decline_or_staged_decision_made_through_the_person_skill()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("history-precedence");
        var pub = PublishOrgReview(syncFolder, 3,
            ("vp@contoso.com", "ambiguous", AmbiguousMorganCandidates),
            ("dir.b@contoso.com", "ambiguous", AmbiguousBobCandidates),
            ("ic.a1@contoso.com", "no-match", []));

        clock.Advance(TimeSpan.FromHours(1));
        var pass1 = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [
                new ReviewDecision("vp@contoso.com", "accept", CandidateIndex: 1),
                new ReviewDecision("dir.b@contoso.com", "accept", CandidateIndex: 1)
            ],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(2, pass1.FullMatchCount);

        // Later, /find-linkedin-person declines vp and stages a different URL for dir.b.
        clock.Advance(TimeSpan.FromHours(1));
        var personRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["vp@contoso.com", "dir.b@contoso.com"],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var personSession = LinkedInLookupSession.Open(personRun.RunPath, clock))
        {
            personSession.DeclinePerson("vp@contoso.com");
            personSession.ConfirmSelection("dir.b@contoso.com", "https://www.linkedin.com/in/bob-person-pick");
            personSession.Publish();
        }

        clock.Advance(TimeSpan.FromHours(1));
        var pass2 = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://www.linkedin.com/in/avery-found")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);

        Assert.Equal(2, pass2.FullMatchCount);
        using var full = JsonDocument.Parse(File.ReadAllText(pass2.FullImportPath!));
        var people = full.RootElement.GetProperty("people").EnumerateArray()
            .ToDictionary(p => p.GetProperty("email").GetString()!, p => p.GetProperty("linkedInProfileUrl").GetString()!);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["dir.b@contoso.com"] = "https://www.linkedin.com/in/bob-person-pick",
                ["ic.a1@contoso.com"] = "https://www.linkedin.com/in/avery-found"
            },
            people);
    }

    [Fact]
    public void ResolveReview_source_run_matches_never_override_a_newer_decline_or_staged_decision_made_through_the_person_skill()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("source-precedence");
        var bobCandidate = new LinkedInCandidate("https://www.linkedin.com/in/bob-source", "Bob Director",
            "Product Director at Contoso", "Contoso", "Austin, Texas, United States", null,
            LocationState: "Texas", LocationCountry: "United States");
        var pub = PublishOrgReview(syncFolder, 3,
            ("vp@contoso.com", "matched", [MorganCandidate]),
            ("dir.b@contoso.com", "matched", [bobCandidate]),
            ("ic.a1@contoso.com", "no-match", []));
        Assert.Equal(2, pub.MatchedCount);

        // Later, /find-linkedin-person declines vp and stages a different URL for dir.b.
        clock.Advance(TimeSpan.FromHours(1));
        var personRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["vp@contoso.com", "dir.b@contoso.com"],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var personSession = LinkedInLookupSession.Open(personRun.RunPath, clock))
        {
            personSession.DeclinePerson("vp@contoso.com");
            personSession.ConfirmSelection("dir.b@contoso.com", "https://www.linkedin.com/in/bob-person-pick");
            personSession.Publish();
        }

        clock.Advance(TimeSpan.FromHours(1));
        var resolved = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://www.linkedin.com/in/avery-found")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);

        Assert.Equal(2, resolved.FullMatchCount);
        using var full = JsonDocument.Parse(File.ReadAllText(resolved.FullImportPath!));
        var people = full.RootElement.GetProperty("people").EnumerateArray()
            .ToDictionary(p => p.GetProperty("email").GetString()!, p => p.GetProperty("linkedInProfileUrl").GetString()!);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["dir.b@contoso.com"] = "https://www.linkedin.com/in/bob-person-pick",
                ["ic.a1@contoso.com"] = "https://www.linkedin.com/in/avery-found"
            },
            people);
    }

    [Theory]
    [InlineData("decline", true)]
    [InlineData("decline", false)]
    [InlineData("confirm", true)]
    [InlineData("confirm", false)]
    public void OutcomeLedger_ranks_an_explicit_user_decision_over_an_automatic_outcome_whichever_is_published_first(
        string decision, bool userDecisionPublishesFirst)
    {
        var (_, syncFolder, _) = CreateOrgSnapshot($"class-precedence-{decision}-{userDecisionPublishesFirst}");
        var orgRun = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        var personRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["dir.b@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using var orgSession = LinkedInLookupSession.Open(orgRun.RunPath, clock);
        using var personSession = LinkedInLookupSession.Open(personRun.RunPath, clock);

        // The user decides first, but the automatic run decides, and may publish, afterwards.
        if (decision == "decline")
            personSession.DeclinePerson("dir.b@contoso.com");
        else
            personSession.ConfirmSelection("dir.b@contoso.com", "https://www.linkedin.com/in/bob-confirmed");
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("no-match", EvaluateEverySearch(orgSession, "dir.b@contoso.com", []).Outcome);

        clock.Advance(TimeSpan.FromMinutes(1));
        PublishResult orgPublished;
        if (userDecisionPublishesFirst)
        {
            personSession.Publish();
            clock.Advance(TimeSpan.FromMinutes(1));
            orgPublished = orgSession.Publish();
        }
        else
        {
            orgPublished = orgSession.Publish();
            clock.Advance(TimeSpan.FromMinutes(1));
            personSession.Publish();
        }

        var item = Assert.Single(
            LinkedInReviewResolver.Load(orgPublished.ReviewJsonPath!, stateRoot: StateRoot, importsRoot: ImportsRoot).Items,
            loaded => loaded.Item.Email == "dir.b@contoso.com");
        if (decision == "decline")
        {
            Assert.Equal("already-declined", item.Status);
        }
        else
        {
            Assert.Equal("already-staged", item.Status);
            Assert.Equal("https://www.linkedin.com/in/bob-confirmed", item.CurrentLinkedInUrl);
        }
    }

    [Fact]
    public void OutcomeLedger_lets_an_automatic_outcome_replace_a_user_confirmed_staged_decision_once_its_cooldown_has_lapsed()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("staged-cooldown-lapsed");
        var personRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["dir.b@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var personSession = LinkedInLookupSession.Open(personRun.RunPath, clock))
        {
            personSession.ConfirmSelection("dir.b@contoso.com", "https://www.linkedin.com/in/bob-confirmed");
            personSession.Publish();
        }

        clock.Advance(TimeSpan.FromDays(31));
        var orgRun = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Contains(orgRun.Targets, t => t.Email == "dir.b@contoso.com");
        using (var orgSession = LinkedInLookupSession.Open(orgRun.RunPath, clock))
        {
            Assert.Equal("no-match", EvaluateEverySearch(orgSession, "dir.b@contoso.com", []).Outcome);
            orgSession.Publish();
        }

        // The lapsed staged decision was replaced by the newer no-match, which now holds its own cooldown.
        var next = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.DoesNotContain(next.Targets, t => t.Email == "dir.b@contoso.com");
    }

    [Fact]
    public void Publish_on_hard_stop_writes_partial_import_and_review_reports_and_leaves_unsearched_targets_for_next_run()
    {
        var (workspaceDir, syncFolder, workspaceId) = CreateOrgSnapshot("hardstop");

        var run1 = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 3,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(["vp@contoso.com", "dir.b@contoso.com", "ic.a1@contoso.com"],
            run1.Targets.Select(t => t.Email).ToArray());

        PublishResult pub1;
        using (var s1 = LinkedInLookupSession.Open(run1.RunPath, clock))
        {
            Assert.Equal("matched", s1.EvaluateCandidates("vp@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]).Outcome);
            Assert.Equal("ambiguous", s1.EvaluateCandidates("dir.b@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/bob-dir-1", "Bob Director",
                    "Product Director at Contoso", "Contoso", "Austin, Texas, United States", null),
                new LinkedInCandidate("https://www.linkedin.com/in/bob-dir-2", "Bob Director",
                    "Product Director at Contoso", "Contoso", "Dallas, Texas, United States", null)
            ]).Outcome);
            Assert.True(s1.CheckPageForHardStop("https://www.linkedin.com/checkpoint/challenge/1", "CAPTCHA required", null).Stopped);
            pub1 = s1.Publish();
        }

        Assert.NotNull(pub1.ImportPath);
        Assert.True(File.Exists(pub1.ImportPath));
        Assert.NotNull(pub1.ReviewMarkdownPath);
        Assert.True(File.Exists(pub1.ReviewMarkdownPath));
        Assert.NotNull(pub1.ReviewJsonPath);
        Assert.True(File.Exists(pub1.ReviewJsonPath));
        Assert.Equal(Path.GetDirectoryName(pub1.ImportPath), Path.GetDirectoryName(pub1.ReviewMarkdownPath));
        Assert.Equal("stopped-on-challenge", pub1.CompletionReason);
        Assert.Equal(1, pub1.MatchedCount);
        Assert.Equal(1, pub1.AmbiguousCount);
        Assert.Equal(0, pub1.NoMatchCount);
        Assert.Equal(1, pub1.SkippedExistingCount);
        Assert.Equal(1, pub1.SkippedArchivedCount);
        Assert.Equal(1, pub1.SkippedVendorCount);
        Assert.Equal(3, pub1.RemainingInSubtree);

        var markdown = File.ReadAllText(pub1.ReviewMarkdownPath!);
        Assert.Contains("dir.b@contoso.com", markdown);
        Assert.Contains("[https://www.linkedin.com/in/bob-dir-1](https://www.linkedin.com/in/bob-dir-1)", markdown);
        Assert.Contains("[https://www.linkedin.com/in/bob-dir-2](https://www.linkedin.com/in/bob-dir-2)", markdown);
        Assert.Contains("stopped-on-challenge", markdown);

        using (var reviewDoc = JsonDocument.Parse(File.ReadAllText(pub1.ReviewJsonPath!)))
        {
            var rootEl = reviewDoc.RootElement;
            Assert.Equal(1, rootEl.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(pub1.BatchId.ToString("D"), rootEl.GetProperty("runId").GetString());
            Assert.Equal(workspaceId.ToString("D"), rootEl.GetProperty("workspaceId").GetString());
            var item = Assert.Single(rootEl.GetProperty("items").EnumerateArray());
            Assert.Equal("dir.b@contoso.com", item.GetProperty("email").GetString());
            Assert.Equal("ambiguous", item.GetProperty("outcome").GetString());
            Assert.Equal(2, item.GetProperty("candidates").GetArrayLength());
        }

        // Verify published partial updates.json applies cleanly to the real Workspace.
        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
            var preview = app.PreviewImportFile(pub1.ImportPath!);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
            Assert.True(app.ApplyImport(preview.Id), app.Status);
            Assert.Equal("https://www.linkedin.com/in/morgan-vp",
                app.GetRelationships("vp@contoso.com")!.Person.LinkedInProfileUrl);
        }

        // Unsearched target ic.a1 was NOT written to the ledger, so the next run picks it up first.
        var resumed = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(2, resumed.SkippedCooldownCount);
        Assert.Equal(["ic.a1@contoso.com", "ic.b1@contoso.com", "ic.under.vendor@contoso.com"],
            resumed.Targets.Select(t => t.Email).ToArray());
    }

    [Fact]
    public void Publish_on_limit_reached_with_zero_matches_omits_updates_json_but_writes_review_files()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("review-only");

        var run = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 2,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        PublishResult pub;
        using (var session = LinkedInLookupSession.Open(run.RunPath, clock))
        {
            Assert.Equal("no-match", EvaluateEverySearch(session, "vp@contoso.com", []).Outcome);
            Assert.Equal("ambiguous", session.EvaluateCandidates("dir.b@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/bob-1", "Bob Director",
                    "Product Director at Contoso", "Contoso", "Austin, Texas, United States", null),
                new LinkedInCandidate("https://www.linkedin.com/in/bob-2", "Bob Director",
                    "Product Director at Contoso", "Contoso", "Dallas, Texas, United States", null)
            ]).Outcome);
            pub = session.Publish();
        }

        Assert.Null(pub.ImportPath);
        Assert.NotNull(pub.ReviewMarkdownPath);
        Assert.True(File.Exists(pub.ReviewMarkdownPath));
        Assert.NotNull(pub.ReviewJsonPath);
        Assert.True(File.Exists(pub.ReviewJsonPath));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(pub.ReviewMarkdownPath!)!, "updates.json")));
        Assert.Equal("limit-reached", pub.CompletionReason);
        Assert.Equal(0, pub.MatchedCount);
        Assert.Equal(1, pub.AmbiguousCount);
        Assert.Equal(1, pub.NoMatchCount);
        Assert.Equal(3, pub.RemainingInSubtree);

        var markdown = File.ReadAllText(pub.ReviewMarkdownPath!);
        Assert.Contains("dir.b@contoso.com", markdown);
        Assert.Contains("[https://www.linkedin.com/in/bob-1](https://www.linkedin.com/in/bob-1)", markdown);
        Assert.Contains("[https://www.linkedin.com/in/bob-2](https://www.linkedin.com/in/bob-2)", markdown);
        Assert.Contains("vp@contoso.com", markdown);
        Assert.Contains("](https://www.linkedin.com/search/results/people/?keywords=%22Morgan%20VP%22%20Contoso)", markdown);
        Assert.Contains("](https://www.linkedin.com/search/results/people/?keywords=Morgan%20VP%20Contoso)", markdown);
        Assert.Contains("limit-reached", markdown);
    }

    [Fact]
    public async Task Cli_start_org_end_to_end_sweeps_subtree_writes_import_and_review_and_honors_flags()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("cli-org");

        // Archived root fails cleanly with JSON stderr diagnostic.
        var archivedRoot = await RunCli("start-org", "--sync", syncFolder, "--root", "archived.rep@contoso.com",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.Equal(1, archivedRoot.ExitCode);
        Assert.Contains("/find-linkedin-person",
            JsonDocument.Parse(archivedRoot.Error).RootElement.GetProperty("error").GetString(),
            StringComparison.OrdinalIgnoreCase);

        // Run 1: capped at 2 eligible targets.
        var start1 = await RunCli("start-org", "--sync", syncFolder, "--root", "Morgan VP", "--limit", "2",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(start1.ExitCode == 0, start1.Error);
        using var s1Doc = JsonDocument.Parse(start1.Output);
        var run1Path = s1Doc.RootElement.GetProperty("runPath").GetString()!;
        Assert.Equal(1, s1Doc.RootElement.GetProperty("skippedArchivedCount").GetInt32());
        Assert.Equal(1, s1Doc.RootElement.GetProperty("skippedVendorCount").GetInt32());
        Assert.Equal(3, s1Doc.RootElement.GetProperty("remainingInSubtree").GetInt32());

        var vpCandidates = Local("vp-candidates.json");
        File.WriteAllText(vpCandidates, """
            [
              {
                "url": "https://www.linkedin.com/in/morgan-vp/",
                "name": "Morgan VP",
                "headline": "VP Engineering at Contoso",
                "currentEmployer": "Contoso",
                "location": "Redmond, Washington, United States",
                "locationState": "Washington",
                "locationCountry": "United States"
              }
            ]
            """);
        var evalVp = await RunCli("evaluate", run1Path, "vp@contoso.com", vpCandidates);
        Assert.True(evalVp.ExitCode == 0, evalVp.Error);

        var dirBCandidates = Local("dirb-candidates.json");
        File.WriteAllText(dirBCandidates, """
            [
              { "url": "https://www.linkedin.com/in/bob-1", "name": "Bob Director", "headline": "Product Director at Contoso", "currentEmployer": "Contoso", "location": "Austin, Texas, United States" },
              { "url": "https://www.linkedin.com/in/bob-2", "name": "Bob Director", "headline": "Product Director at Contoso", "currentEmployer": "Contoso", "location": "Dallas, Texas, United States" }
            ]
            """);
        var evalDirB = await RunCli("evaluate", run1Path, "dir.b@contoso.com", dirBCandidates);
        Assert.True(evalDirB.ExitCode == 0, evalDirB.Error);

        var pub = await RunCli("publish", run1Path);
        Assert.True(pub.ExitCode == 0, pub.Error);
        using var pubDoc = JsonDocument.Parse(pub.Output);
        Assert.Equal("limit-reached", pubDoc.RootElement.GetProperty("completionReason").GetString());
        Assert.True(File.Exists(pubDoc.RootElement.GetProperty("importPath").GetString()));
        Assert.True(File.Exists(pubDoc.RootElement.GetProperty("reviewMarkdownPath").GetString()));
        Assert.True(File.Exists(pubDoc.RootElement.GetProperty("reviewJsonPath").GetString()));

        // Run 2: --include-vendors skips cooldown targets (2) and includes v-lead.
        var start2 = await RunCli("start-org", "--sync", syncFolder, "--root", "vp@contoso.com", "--include-vendors",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(start2.ExitCode == 0, start2.Error);
        using var s2Doc = JsonDocument.Parse(start2.Output);
        Assert.Equal(2, s2Doc.RootElement.GetProperty("skippedCooldownCount").GetInt32());
        Assert.Equal(0, s2Doc.RootElement.GetProperty("skippedVendorCount").GetInt32());
        var run2Emails = s2Doc.RootElement.GetProperty("targets").EnumerateArray()
            .Select(el => el.GetProperty("email").GetString()!).ToArray();
        Assert.Equal(["v-lead@contoso.com", "ic.a1@contoso.com", "ic.b1@contoso.com", "ic.under.vendor@contoso.com"], run2Emails);

        // Run 3: --recheck overrides ledger cooldowns.
        var start3 = await RunCli("start-org", "--sync", syncFolder, "--root", "vp@contoso.com", "--recheck",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(start3.ExitCode == 0, start3.Error);
        using var s3Doc = JsonDocument.Parse(start3.Output);
        Assert.Equal(0, s3Doc.RootElement.GetProperty("skippedCooldownCount").GetInt32());
        var run3Emails = s3Doc.RootElement.GetProperty("targets").EnumerateArray()
            .Select(el => el.GetProperty("email").GetString()!).ToArray();
        Assert.Contains("vp@contoso.com", run3Emails);
        Assert.Contains("dir.b@contoso.com", run3Emails);
    }

    private PublishResult PublishOrgReview(
        string syncFolder,
        int limit,
        params (string Email, string ExpectedOutcome, LinkedInCandidate[] Candidates)[] evaluations)
    {
        var run = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: limit,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        using var session = LinkedInLookupSession.Open(run.RunPath, clock);
        foreach (var (email, expectedOutcome, candidates) in evaluations)
            Assert.Equal(expectedOutcome, EvaluateEverySearch(session, email, candidates).Outcome);
        return session.Publish();
    }

    // A no-match is provisional until the primary and every fallback search have been evaluated.
    private static CandidateEvaluationResult EvaluateEverySearch(
        LinkedInLookupSession session, string email, LinkedInCandidate[] candidates)
    {
        var result = session.EvaluateCandidates(email, candidates);
        while (result.RemainingSearches is not null)
            result = session.EvaluateCandidates(email, candidates);
        return result;
    }

    private static LinkedInCandidate[] AmbiguousMorganCandidates =>
    [
        new LinkedInCandidate("https://www.linkedin.com/in/morgan-1", "Morgan VP",
            "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null),
        new LinkedInCandidate("https://www.linkedin.com/in/morgan-2", "Morgan VP",
            "VP Engineering at Contoso", "Contoso", "Seattle, Washington, United States", null)
    ];

    private static LinkedInCandidate[] AmbiguousBobCandidates =>
    [
        new LinkedInCandidate("https://www.linkedin.com/in/bob-1", "Bob Director",
            "Product Director at Contoso", "Contoso", "Austin, Texas, United States", null),
        new LinkedInCandidate("https://www.linkedin.com/in/bob-2", "Bob Director",
            "Product Director at Contoso", "Contoso", "Dallas, Texas, United States", null)
    ];

    [Fact]
    public void LoadReview_resolves_by_run_id_prefix_or_path_and_fails_closed_on_missing_corrupt_or_invalid_reviews()
    {
        var (_, syncFolder, workspaceId) = CreateOrgSnapshot("load-review");
        var (_, otherSync, _) = CreateOrgSnapshot("load-review-other");
        var pub = PublishOrgReview(syncFolder, 2,
            ("vp@contoso.com", "ambiguous", AmbiguousMorganCandidates),
            ("dir.b@contoso.com", "no-match", []));

        // Load by full GUID, 8-char prefix, exact review.json path, and export folder path.
        var byGuid = LinkedInReviewResolver.Load(pub.BatchId.ToString("D"), stateRoot: StateRoot, importsRoot: ImportsRoot);
        var byPrefix = LinkedInReviewResolver.Load(pub.BatchId.ToString("N")[..8], stateRoot: StateRoot, importsRoot: ImportsRoot);
        var byFile = LinkedInReviewResolver.Load(pub.ReviewJsonPath!, stateRoot: StateRoot, importsRoot: ImportsRoot);
        var byFolder = LinkedInReviewResolver.Load(Path.GetDirectoryName(pub.ReviewJsonPath!)!, stateRoot: StateRoot, importsRoot: ImportsRoot);

        foreach (var loaded in new[] { byGuid, byPrefix, byFile, byFolder })
        {
            Assert.Equal(pub.ReviewJsonPath, loaded.ReviewJsonPath);
            Assert.Equal(pub.ReviewMarkdownPath, loaded.ReviewMarkdownPath);
            Assert.Equal(pub.BatchId, loaded.Review.RunId);
            Assert.Equal(workspaceId, loaded.Review.WorkspaceId);
            Assert.Equal(2, loaded.Items.Count);
            Assert.All(loaded.Items, item => Assert.Equal("pending", item.Status));
        }

        // Missing run ID and missing file fail closed.
        Assert.Throws<FileNotFoundException>(() =>
            LinkedInReviewResolver.Load(Guid.NewGuid().ToString("D"), stateRoot: StateRoot, importsRoot: ImportsRoot));
        Assert.Throws<FileNotFoundException>(() =>
            LinkedInReviewResolver.Load(Local("does-not-exist-review.json"), stateRoot: StateRoot, importsRoot: ImportsRoot));

        // Corrupt JSON fails closed.
        var corruptPath = Local("corrupt-review.json");
        File.WriteAllText(corruptPath, "{ not valid json");
        Assert.ThrowsAny<Exception>(() =>
            LinkedInReviewResolver.Load(corruptPath, stateRoot: StateRoot, importsRoot: ImportsRoot));

        // Unsupported schemaVersion fails closed.
        var badSchemaPath = Local("bad-schema-review.json");
        File.WriteAllText(badSchemaPath, File.ReadAllText(pub.ReviewJsonPath!).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99", StringComparison.Ordinal));
        Assert.Throws<FormatException>(() =>
            LinkedInReviewResolver.Load(badSchemaPath, stateRoot: StateRoot, importsRoot: ImportsRoot));

        // Unknown property fails closed.
        var extraPropPath = Local("extra-prop-review.json");
        File.WriteAllText(extraPropPath, File.ReadAllText(pub.ReviewJsonPath!).Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"unexpectedField\": true,", StringComparison.Ordinal));
        Assert.Throws<JsonException>(() =>
            LinkedInReviewResolver.Load(extraPropPath, stateRoot: StateRoot, importsRoot: ImportsRoot));

        // Missing/null summary fails closed with FormatException (never NullReferenceException).
        var noSummaryPath = Local("no-summary-review.json");
        var parsedReview = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(pub.ReviewJsonPath!))!;
        parsedReview.Remove("summary");
        File.WriteAllText(noSummaryPath, JsonSerializer.Serialize(parsedReview));
        Assert.Throws<FormatException>(() =>
            LinkedInReviewResolver.Load(noSummaryPath, stateRoot: StateRoot, importsRoot: ImportsRoot));

        // Snapshot belonging to a different Workspace fails closed.
        Assert.Throws<InvalidOperationException>(() =>
            LinkedInReviewResolver.Load(pub.ReviewJsonPath!, syncPath: otherSync, stateRoot: StateRoot, importsRoot: ImportsRoot));
    }

    [Fact]
    public void ResolveReview_accepts_candidate_picks_and_custom_urls_supports_partial_resolution_and_applies_cleanly_to_workspace()
    {
        var (workspaceDir, syncFolder, workspaceId) = CreateOrgSnapshot("resolve-accept");
        var pub = PublishOrgReview(syncFolder, 3,
            ("vp@contoso.com", "ambiguous", AmbiguousMorganCandidates),
            ("dir.b@contoso.com", "no-match", []),
            ("ic.a1@contoso.com", "ambiguous",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/avery-1", "Avery Engineer",
                    "Senior Software Engineer at Contoso", "Contoso", "Redmond, Washington, United States", null),
                new LinkedInCandidate("https://www.linkedin.com/in/avery-2", "Avery Engineer",
                    "Senior Software Engineer at Contoso", "Contoso", "Bellevue, Washington, United States", null)
            ]));

        var originalReviewJsonBytes = File.ReadAllBytes(pub.ReviewJsonPath!);
        var originalReviewMdBytes = File.ReadAllBytes(pub.ReviewMarkdownPath!);
        var originalExportDir = Path.GetDirectoryName(pub.ReviewJsonPath!)!;

        clock.Advance(TimeSpan.FromHours(1));

        // Pass 1 (partial resolution): accept candidate #2 for vp, supply custom regional/tracking URL for dir.b, leave ic.a1 unresolved.
        var resolved = LinkedInReviewResolver.Resolve(
            runIdOrReviewPath: pub.BatchId.ToString("D"),
            decisions:
            [
                new ReviewDecision("vp@contoso.com", "accept", CandidateIndex: 2),
                new ReviewDecision("dir.b@contoso.com", "accept", Url: "https://uk.linkedin.com/in/Bob-Director-Found/?trk=public_profile#about")
            ],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.NotNull(resolved.ImportPath);
        Assert.True(File.Exists(resolved.ImportPath));
        Assert.NotEqual(originalExportDir, Path.GetDirectoryName(resolved.ImportPath));
        Assert.NotEqual(pub.BatchId, resolved.BatchId);
        Assert.Equal(pub.BatchId, resolved.SourceRunId);
        Assert.Equal(workspaceId, resolved.WorkspaceId);
        Assert.Equal(2, resolved.AcceptedCount);
        Assert.Equal(0, resolved.DeclinedCount);
        Assert.Equal(1, resolved.UnresolvedCount);
        Assert.Equal(["ic.a1@contoso.com"], resolved.UnresolvedEmails);

        // Verify v1 partial Import batch contains ONLY email and canonical linkedInProfileUrl.
        using (var doc = JsonDocument.Parse(File.ReadAllText(resolved.ImportPath!)))
        {
            var rootEl = doc.RootElement;
            Assert.Equal(1, rootEl.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(resolved.BatchId.ToString("D"), rootEl.GetProperty("batchId").GetString());
            Assert.Equal("2026-12-16T19:00:00Z", rootEl.GetProperty("observedAt").GetString());
            Assert.Equal("org-explorer-find-linkedin-org-resolve", rootEl.GetProperty("producer").GetString());
            var people = rootEl.GetProperty("people").EnumerateArray().ToArray();
            Assert.Equal(2, people.Length);
            Assert.All(people, p => Assert.Equal(2, p.EnumerateObject().Count()));
            Assert.Equal("dir.b@contoso.com", people[0].GetProperty("email").GetString());
            Assert.Equal("https://www.linkedin.com/in/bob-director-found", people[0].GetProperty("linkedInProfileUrl").GetString());
            Assert.Equal("vp@contoso.com", people[1].GetProperty("email").GetString());
            Assert.Equal("https://www.linkedin.com/in/morgan-2", people[1].GetProperty("linkedInProfileUrl").GetString());
        }

        // Earlier export folder remains completely untouched.
        Assert.Equal(originalReviewJsonBytes, File.ReadAllBytes(pub.ReviewJsonPath!));
        Assert.Equal(originalReviewMdBytes, File.ReadAllBytes(pub.ReviewMarkdownPath!));

        // Reloading review shows accepted items staged and unresolved item still pending.
        var reloaded = LinkedInReviewResolver.Load(pub.BatchId.ToString("D"), stateRoot: StateRoot, importsRoot: ImportsRoot);
        var byEmail = reloaded.Items.ToDictionary(i => i.Item.Email, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("already-staged", byEmail["vp@contoso.com"].Status);
        Assert.Equal("https://www.linkedin.com/in/morgan-2", byEmail["vp@contoso.com"].CurrentLinkedInUrl);
        Assert.Equal("already-staged", byEmail["dir.b@contoso.com"].Status);
        Assert.Equal("https://www.linkedin.com/in/bob-director-found", byEmail["dir.b@contoso.com"].CurrentLinkedInUrl);
        Assert.Equal("pending", byEmail["ic.a1@contoso.com"].Status);

        // Pass 2: resolving only the remaining pending item (ic.a1) reports unresolvedCount == 0 (already-staged items are NOT counted as unresolved).
        clock.Advance(TimeSpan.FromMinutes(15));
        var pass2 = LinkedInReviewResolver.Resolve(
            runIdOrReviewPath: pub.BatchId.ToString("D"),
            decisions: [new ReviewDecision("ic.a1@contoso.com", "decline")],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Null(pass2.ImportPath);
        Assert.Equal(0, pass2.AcceptedCount);
        Assert.Equal(1, pass2.DeclinedCount);
        Assert.Equal(0, pass2.UnresolvedCount);
        Assert.Empty(pass2.UnresolvedEmails);

        // Applying follow-up updates.json to the real Workspace updates only linkedInProfileUrl on accepted People.
        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
            var preview = app.PreviewImportFile(resolved.ImportPath!);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
            Assert.True(app.ApplyImport(preview.Id), app.Status);

            var vp = app.GetRelationships("vp@contoso.com")!.Person;
            Assert.Equal("https://www.linkedin.com/in/morgan-2", vp.LinkedInProfileUrl);
            Assert.Equal("VP Engineering", vp.JobTitle);
            Assert.Equal("Cloud Platform", vp.Department);

            var dirB = app.GetRelationships("dir.b@contoso.com")!.Person;
            Assert.Equal("https://www.linkedin.com/in/bob-director-found", dirB.LinkedInProfileUrl);
            Assert.Equal("Product Director", dirB.JobTitle);

            Assert.Null(app.GetRelationships("ic.a1@contoso.com")!.Person.LinkedInProfileUrl);
        }
    }

    [Fact]
    public void ResolveReview_all_declined_omits_updates_json_and_skips_in_subsequent_org_runs_until_recheck()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("resolve-decline");
        var pub = PublishOrgReview(syncFolder, 2,
            ("vp@contoso.com", "ambiguous", AmbiguousMorganCandidates),
            ("dir.b@contoso.com", "no-match", []));

        var foldersBefore = Directory.GetDirectories(ImportsRoot);
        Assert.Single(foldersBefore);

        clock.Advance(TimeSpan.FromHours(1));
        var resolved = LinkedInReviewResolver.Resolve(
            runIdOrReviewPath: pub.ReviewJsonPath!,
            decisions:
            [
                new ReviewDecision("vp@contoso.com", "decline"),
                new ReviewDecision("dir.b@contoso.com", "decline")
            ],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.Null(resolved.ImportPath);
        Assert.Equal(0, resolved.AcceptedCount);
        Assert.Equal(2, resolved.DeclinedCount);
        Assert.Equal(0, resolved.UnresolvedCount);
        Assert.Equal(["dir.b@contoso.com", "vp@contoso.com"], resolved.DeclinedEmails);
        Assert.Equal(foldersBefore, Directory.GetDirectories(ImportsRoot));

        var reloaded = LinkedInReviewResolver.Load(pub.BatchId.ToString("D"), stateRoot: StateRoot, importsRoot: ImportsRoot);
        Assert.All(reloaded.Items, item => Assert.Equal("already-declined", item.Status));

        // Even 40 days later (past the 30-day cooldown), declined People stay skipped until --recheck.
        clock.Advance(TimeSpan.FromDays(40));
        var laterWithoutRecheck = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(2, laterWithoutRecheck.SkippedCooldownCount);
        Assert.DoesNotContain(laterWithoutRecheck.Targets, t => t.Email == "vp@contoso.com");
        Assert.DoesNotContain(laterWithoutRecheck.Targets, t => t.Email == "dir.b@contoso.com");

        var laterWithRecheck = LinkedInLookupSession.StartOrgRun(
            syncPath: syncFolder,
            rootTarget: "vp@contoso.com",
            limit: 25,
            recheck: true,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Equal(0, laterWithRecheck.SkippedCooldownCount);
        Assert.Contains(laterWithRecheck.Targets, t => t.Email == "vp@contoso.com");
        Assert.Contains(laterWithRecheck.Targets, t => t.Email == "dir.b@contoso.com");
    }

    [Fact]
    public void ResolveReview_rejects_duplicate_urls_non_in_urls_and_existing_snapshot_urls_atomically()
    {
        var (workspaceDir, syncFolder, _) = CreateOrgSnapshot("resolve-guards");

        // Run 1: stage vp (morgan-vp) into the shared ledger, leave dir.b & ic.a1 in review.
        var pub = PublishOrgReview(syncFolder, 3,
            ("vp@contoso.com", "matched",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]),
            ("dir.b@contoso.com", "ambiguous", AmbiguousBobCandidates),
            ("ic.a1@contoso.com", "no-match", []));

        var foldersBefore = Directory.GetDirectories(ImportsRoot);

        // 1. Non-/in/ URLs rejected (paired with a valid decline to confirm all-or-nothing atomicity).
        Assert.Throws<FormatException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [
                new ReviewDecision("dir.b@contoso.com", "decline"),
                new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://www.linkedin.com/sales/people/12345")
            ],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));
        Assert.Throws<FormatException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://www.linkedin.com/pub/avery/1/2/3")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));

        // 2. Out-of-range candidate index rejected.
        Assert.Throws<ArgumentException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "accept", CandidateIndex: 99)],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));

        // 3. Collision with existing snapshot URL (dir.a@contoso.com owns alice-director).
        var snapshotCollision = Assert.Throws<InvalidOperationException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://www.linkedin.com/in/ALICE-DIRECTOR/?trk=1")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));
        Assert.Contains("dir.a@contoso.com", snapshotCollision.Message, StringComparison.OrdinalIgnoreCase);

        // 4. Collision with a match from the same source run (vp's morgan-vp URL in the run's own updates.json).
        var sourceRunCollision = Assert.Throws<InvalidOperationException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://www.linkedin.com/in/morgan-vp/")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));
        Assert.Contains("already assigned", sourceRunCollision.Message, StringComparison.OrdinalIgnoreCase);

        // 5. Collision between two picks in the SAME resolve batch.
        var batchCollision = Assert.Throws<InvalidOperationException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [
                new ReviewDecision("dir.b@contoso.com", "accept", CandidateIndex: 1),
                new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://uk.linkedin.com/in/BOB-1/?trk=dup")
            ],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));
        Assert.Contains("dir.b@contoso.com", batchCollision.Message, StringComparison.OrdinalIgnoreCase);

        // Atomicity check: none of the failed resolves created exports or mutated dir.b's ledger state.
        Assert.Equal(foldersBefore, Directory.GetDirectories(ImportsRoot));
        var stillPending = LinkedInReviewResolver.Load(pub.BatchId.ToString("D"), stateRoot: StateRoot, importsRoot: ImportsRoot);
        Assert.All(stillPending.Items, item => Assert.Equal("pending", item.Status));

        // 6. Existing snapshot URL on a reviewed Person blocks overwriting.
        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
            var manualImport = app.PreviewImport("""
                {
                  "schemaVersion": 1,
                  "batchId": "99000000-0000-4000-8000-000000000099",
                  "observedAt": "2026-12-16T18:30:00Z",
                  "producer": "manual-update",
                  "people": [
                    { "email": "dir.b@contoso.com", "linkedInProfileUrl": "https://www.linkedin.com/in/bob-existing" }
                  ]
                }
                """);
            Assert.True(manualImport.CanApply, string.Join("; ", manualImport.Errors));
            Assert.True(app.ApplyImport(manualImport.Id), app.Status);
            Assert.True(app.SyncNow(), app.Status);
        }

        var loadedAfterSync = LinkedInReviewResolver.Load(pub.BatchId.ToString("D"), stateRoot: StateRoot, importsRoot: ImportsRoot);
        var dirBStatus = loadedAfterSync.Items.Single(i => i.Item.Email == "dir.b@contoso.com");
        Assert.Equal("already-in-snapshot", dirBStatus.Status);
        Assert.Equal("https://www.linkedin.com/in/bob-existing", dirBStatus.CurrentLinkedInUrl);

        var overwriteError = Assert.Throws<InvalidOperationException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "accept", CandidateIndex: 1)],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));
        Assert.Contains("already has LinkedIn URL", overwriteError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cli_inspect_review_and_resolve_end_to_end_validates_updates_ledger_and_applies_to_workspace()
    {
        var (workspaceDir, syncFolder, _) = CreateOrgSnapshot("cli-resolve");

        // Publish a review with vp (ambiguous) and dir.b (no-match).
        var start = await RunCli("start-org", "--sync", syncFolder, "--root", "vp@contoso.com", "--limit", "2",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(start.ExitCode == 0, start.Error);
        var runPath = JsonDocument.Parse(start.Output).RootElement.GetProperty("runPath").GetString()!;

        var vpCandidates = Local("cli-res-vp.json");
        File.WriteAllText(vpCandidates, """
            [
              { "url": "https://www.linkedin.com/in/morgan-1", "name": "Morgan VP", "headline": "VP Engineering at Contoso", "currentEmployer": "Contoso", "location": "Redmond, Washington, United States" },
              { "url": "https://www.linkedin.com/in/morgan-2", "name": "Morgan VP", "headline": "VP Engineering at Contoso", "currentEmployer": "Contoso", "location": "Seattle, Washington, United States" }
            ]
            """);
        var emptyCandidates = Local("cli-res-empty.json");
        File.WriteAllText(emptyCandidates, "[]");

        Assert.Equal(0, (await RunCli("evaluate", runPath, "vp@contoso.com", vpCandidates)).ExitCode);
        // An empty primary search is a provisional no-match; the empty fallback search makes it final.
        var primarySearch = await RunCli("evaluate", runPath, "dir.b@contoso.com", emptyCandidates);
        Assert.Equal(0, primarySearch.ExitCode);
        Assert.Equal(1, JsonDocument.Parse(primarySearch.Output).RootElement.GetProperty("remainingSearches").GetInt32());
        var fallbackSearch = await RunCli("evaluate", runPath, "dir.b@contoso.com", emptyCandidates);
        Assert.Equal(0, fallbackSearch.ExitCode);
        Assert.False(JsonDocument.Parse(fallbackSearch.Output).RootElement.TryGetProperty("remainingSearches", out _));

        var pub = await RunCli("publish", runPath);
        Assert.True(pub.ExitCode == 0, pub.Error);
        using var pubDoc = JsonDocument.Parse(pub.Output);
        var runId = pubDoc.RootElement.GetProperty("batchId").GetString()!;
        var reviewJsonPath = pubDoc.RootElement.GetProperty("reviewJsonPath").GetString()!;

        // 1. inspect-review by run ID succeeds and reports 2 pending items.
        var inspect = await RunCli("inspect-review", runId, "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(inspect.ExitCode == 0, inspect.Error);
        using (var inspectDoc = JsonDocument.Parse(inspect.Output))
        {
            Assert.Equal(reviewJsonPath, inspectDoc.RootElement.GetProperty("reviewJsonPath").GetString());
            var items = inspectDoc.RootElement.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(2, items.Length);
            Assert.All(items, i => Assert.Equal("pending", i.GetProperty("status").GetString()));
        }

        // 2. Non-/in/ URL in resolve fails closed with exit code 1 and JSON error on stderr.
        var badDecisions = Local("cli-bad-decisions.json");
        File.WriteAllText(badDecisions, """
            [
              { "email": "dir.b@contoso.com", "action": "accept", "url": "https://www.linkedin.com/sales/people/999" }
            ]
            """);
        var badResolve = await RunCli("resolve", runId, badDecisions, "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.Equal(1, badResolve.ExitCode);
        Assert.Contains("/in/", JsonDocument.Parse(badResolve.Error).RootElement.GetProperty("error").GetString(),
            StringComparison.OrdinalIgnoreCase);

        // 3. Partial resolve pass 1 (accept candidate #1 for vp only; dir.b remains pending) publishes updates.json.
        var goodDecisions = Local("cli-good-decisions.json");
        File.WriteAllText(goodDecisions, """
            [
              { "email": "vp@contoso.com", "action": "accept", "candidateIndex": 1 }
            ]
            """);
        var resolved = await RunCli("resolve", runId, goodDecisions, "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(resolved.ExitCode == 0, resolved.Error);
        using var resDoc = JsonDocument.Parse(resolved.Output);
        var importPath = resDoc.RootElement.GetProperty("importPath").GetString()!;
        Assert.True(File.Exists(importPath));
        Assert.Equal(importPath, resDoc.RootElement.GetProperty("fullImportPath").GetString());
        Assert.Equal(1, resDoc.RootElement.GetProperty("fullMatchCount").GetInt32());
        Assert.Equal(1, resDoc.RootElement.GetProperty("acceptedCount").GetInt32());
        Assert.Equal(0, resDoc.RootElement.GetProperty("declinedCount").GetInt32());
        Assert.Equal(1, resDoc.RootElement.GetProperty("unresolvedCount").GetInt32());

        // 4. Apply published follow-up updates.json to the real Workspace.
        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
            var preview = app.PreviewImportFile(importPath);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
            Assert.True(app.ApplyImport(preview.Id), app.Status);
            Assert.Equal("https://www.linkedin.com/in/morgan-1",
                app.GetRelationships("vp@contoso.com")!.Person.LinkedInProfileUrl);
            Assert.Null(app.GetRelationships("dir.b@contoso.com")!.Person.LinkedInProfileUrl);
        }

        // 5. Partial resolve pass 2 (all-declined for remaining pending dir.b) omits updates.json and reports 0 unresolved.
        var declineOnly = Local("cli-decline-only.json");
        File.WriteAllText(declineOnly, """
            [
              { "email": "dir.b@contoso.com", "action": "decline" }
            ]
            """);
        var declinedOnlyRes = await RunCli("resolve", reviewJsonPath, declineOnly, "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(declinedOnlyRes.ExitCode == 0, declinedOnlyRes.Error);
        using var declDoc = JsonDocument.Parse(declinedOnlyRes.Output);
        Assert.False(declDoc.RootElement.TryGetProperty("importPath", out _));
        Assert.Equal(0, declDoc.RootElement.GetProperty("acceptedCount").GetInt32());
        Assert.Equal(1, declDoc.RootElement.GetProperty("declinedCount").GetInt32());
        Assert.Equal(0, declDoc.RootElement.GetProperty("unresolvedCount").GetInt32());
    }

    [Fact]
    public void ResolveReview_also_writes_full_run_import_combining_source_matches_and_resolved_picks_across_passes()
    {
        var (workspaceDir, syncFolder, _) = CreateOrgSnapshot("resolve-full");

        // Source run auto-matches vp@contoso.com (1 match in original updates.json) and leaves dir.b + ic.a1 in review.
        var pub = PublishOrgReview(syncFolder, 3,
            ("vp@contoso.com", "matched",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]),
            ("dir.b@contoso.com", "ambiguous", AmbiguousBobCandidates),
            ("ic.a1@contoso.com", "no-match", []));
        Assert.NotNull(pub.ImportPath);

        var originalUpdatesBytes = File.ReadAllBytes(pub.ImportPath!);

        // Pass 1: accept dir.b (leave ic.a1 unresolved) -> updates.json has 1 person, full-updates.json has 2 (vp + dir.b).
        clock.Advance(TimeSpan.FromHours(1));
        var pass1 = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "accept", CandidateIndex: 1)],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.NotNull(pass1.ImportPath);
        Assert.NotNull(pass1.FullImportPath);
        Assert.NotEqual(pass1.ImportPath, pass1.FullImportPath);
        Assert.Equal(Path.GetDirectoryName(pass1.ImportPath), Path.GetDirectoryName(pass1.FullImportPath));
        Assert.Equal("full-updates.json", Path.GetFileName(pass1.FullImportPath));
        Assert.NotNull(pass1.FullBatchId);
        Assert.NotEqual(pass1.BatchId, pass1.FullBatchId.Value);
        Assert.NotEqual(pub.BatchId, pass1.FullBatchId.Value);
        Assert.Equal(2, pass1.FullMatchCount);

        using (var followUpDoc = JsonDocument.Parse(File.ReadAllText(pass1.ImportPath!)))
        {
            var people = followUpDoc.RootElement.GetProperty("people").EnumerateArray().ToArray();
            Assert.Single(people);
            Assert.Equal("dir.b@contoso.com", people[0].GetProperty("email").GetString());
        }

        using (var full1Doc = JsonDocument.Parse(File.ReadAllText(pass1.FullImportPath!)))
        {
            var rootEl = full1Doc.RootElement;
            Assert.Equal(1, rootEl.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(pass1.FullBatchId.Value.ToString("D"), rootEl.GetProperty("batchId").GetString());
            Assert.Equal("org-explorer-find-linkedin-org-resolve-full", rootEl.GetProperty("producer").GetString());
            var people = rootEl.GetProperty("people").EnumerateArray().ToArray();
            Assert.Equal(2, people.Length);
            Assert.Equal("dir.b@contoso.com", people[0].GetProperty("email").GetString());
            Assert.Equal("https://www.linkedin.com/in/bob-1", people[0].GetProperty("linkedInProfileUrl").GetString());
            Assert.Equal("vp@contoso.com", people[1].GetProperty("email").GetString());
            Assert.Equal("https://www.linkedin.com/in/morgan-vp", people[1].GetProperty("linkedInProfileUrl").GetString());
        }

        // Pass 2: accept ic.a1 -> updates.json has 1 person (ic.a1), full-updates.json has all 3 (vp + dir.b + ic.a1).
        clock.Advance(TimeSpan.FromMinutes(30));
        var pass2 = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "accept", Url: "https://www.linkedin.com/in/avery-found/")],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.NotNull(pass2.ImportPath);
        Assert.NotNull(pass2.FullImportPath);
        Assert.NotEqual(pass2.ImportPath, pass2.FullImportPath);
        Assert.Equal(3, pass2.FullMatchCount);
        Assert.Equal(0, pass2.UnresolvedCount);

        // Original export remains completely untouched.
        Assert.Equal(originalUpdatesBytes, File.ReadAllBytes(pub.ImportPath!));

        // Applying ONLY pass2's full-updates.json to the untouched Workspace imports all 3 matches in one shot.
        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
            var preview = app.PreviewImportFile(pass2.FullImportPath!);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
            Assert.True(app.ApplyImport(preview.Id), app.Status);

            Assert.Equal("https://www.linkedin.com/in/morgan-vp",
                app.GetRelationships("vp@contoso.com")!.Person.LinkedInProfileUrl);
            Assert.Equal("https://www.linkedin.com/in/bob-1",
                app.GetRelationships("dir.b@contoso.com")!.Person.LinkedInProfileUrl);
            Assert.Equal("https://www.linkedin.com/in/avery-found",
                app.GetRelationships("ic.a1@contoso.com")!.Person.LinkedInProfileUrl);
        }

        // All-declined resolve on a run with prior auto-matches omits follow-up updates.json, writes no new folder,
        // and still reports the untouched original updates.json as FullImportPath.
        var (_, declineSync, _) = CreateOrgSnapshot("resolve-full-decline");
        var declinePub = PublishOrgReview(declineSync, 2,
            ("vp@contoso.com", "matched",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]),
            ("dir.b@contoso.com", "no-match", []));
        var foldersBefore = Directory.GetDirectories(ImportsRoot);
        var declineOnly = LinkedInReviewResolver.Resolve(
            declinePub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "decline")],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Null(declineOnly.ImportPath);
        Assert.Equal(declinePub.ImportPath, declineOnly.FullImportPath);
        Assert.Equal(declinePub.BatchId, declineOnly.FullBatchId);
        Assert.Equal(1, declineOnly.FullMatchCount);
        Assert.Equal(foldersBefore, Directory.GetDirectories(ImportsRoot));
    }

    [Fact]
    public async Task Publish_and_resolve_enforce_workspace_lease_keep_no_cross_run_url_ownership_and_preserve_multi_pass_history()
    {
        // 1. Runs confirming the same URL for different People before either publishes: the helper keeps no cross-run
        // URL ownership, so both publish and the collision is caught at the user's Import preview.
        var (_, syncFolder, _) = CreateOrgSnapshot("concurrent-guards");
        var runA = LinkedInLookupSession.StartPersonRun(syncFolder, ["vp@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        var runB = LinkedInLookupSession.StartPersonRun(syncFolder, ["dir.b@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);

        using (var sA = LinkedInLookupSession.Open(runA.RunPath, clock))
        using (var sB = LinkedInLookupSession.Open(runB.RunPath, clock))
        {
            sA.ConfirmSelection("vp@contoso.com", "https://www.linkedin.com/in/shared-handle");
            sB.ConfirmSelection("dir.b@contoso.com", "https://www.linkedin.com/in/shared-handle");
            Assert.NotNull(sA.Publish().ImportPath);
            Assert.NotNull(sB.Publish().ImportPath);
            Assert.Equal(2, Directory.GetDirectories(ImportsRoot).Length);
        }

        // 2. Parallel publishes on distinct emails serialize under the Workspace lease with zero lost ledger updates.
        var runC = LinkedInLookupSession.StartPersonRun(syncFolder, ["ic.a1@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        var runD = LinkedInLookupSession.StartPersonRun(syncFolder, ["ic.b1@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var sC = LinkedInLookupSession.Open(runC.RunPath, clock))
        using (var sD = LinkedInLookupSession.Open(runD.RunPath, clock))
        {
            sC.ConfirmSelection("ic.a1@contoso.com", "https://www.linkedin.com/in/avery-unique");
            sD.ConfirmSelection("ic.b1@contoso.com", "https://www.linkedin.com/in/brianna-unique");
            await Task.WhenAll(Task.Run(() => sC.Publish()), Task.Run(() => sD.Publish()));
        }
        var afterParallel = LinkedInLookupSession.StartOrgRun(syncFolder, "vp@contoso.com", limit: 25, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.DoesNotContain(afterParallel.Targets, t => t.Email == "ic.a1@contoso.com");
        Assert.DoesNotContain(afterParallel.Targets, t => t.Email == "ic.b1@contoso.com");

        // 3. Mismatched sibling updates.json batchId fails closed.
        var (_, mismatchSync, _) = CreateOrgSnapshot("mismatch-sibling");
        var mismatchPub = PublishOrgReview(mismatchSync, 2,
            ("vp@contoso.com", "matched",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]),
            ("dir.b@contoso.com", "no-match", []));
        File.WriteAllText(mismatchPub.ImportPath!, File.ReadAllText(mismatchPub.ImportPath!)
            .Replace(mismatchPub.BatchId.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal));
        var mismatchError = Assert.Throws<FormatException>(() => LinkedInReviewResolver.Resolve(
            mismatchPub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "decline")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));
        Assert.Contains("does not match review runId", mismatchError.Message, StringComparison.OrdinalIgnoreCase);

        // 4. Multi-pass resolve across snapshot sync retains earlier accepted pick AND declining remaining item still returns aggregate FullImportPath.
        var (multiWs, multiSync, _) = CreateOrgSnapshot("multi-sync");
        var multiPub = PublishOrgReview(multiSync, 3,
            ("vp@contoso.com", "ambiguous", AmbiguousMorganCandidates),
            ("dir.b@contoso.com", "ambiguous", AmbiguousBobCandidates),
            ("ic.a1@contoso.com", "no-match", []));

        // Pass 1 accepts vp; apply & sync vp into the real Workspace (which removes vp from cooldown ledger!).
        clock.Advance(TimeSpan.FromMinutes(10));
        var mp1 = LinkedInReviewResolver.Resolve(
            multiPub.BatchId.ToString("D"),
            [new ReviewDecision("vp@contoso.com", "accept", CandidateIndex: 1)],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.NotNull(mp1.FullImportPath);

        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(multiWs, WorkspaceOpenMode.ExistingOnly), app.Status);
            var preview = app.PreviewImportFile(mp1.ImportPath!);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
            Assert.True(app.ApplyImport(preview.Id), app.Status);
            Assert.True(app.SyncNow(), app.Status);
        }

        // Pass 2 accepts dir.b -> full-updates.json MUST still contain BOTH vp (from persisted run history) and dir.b!
        clock.Advance(TimeSpan.FromMinutes(10));
        var mp2 = LinkedInReviewResolver.Resolve(
            multiPub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "accept", CandidateIndex: 2)],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.NotNull(mp2.FullImportPath);
        Assert.Equal(2, mp2.FullMatchCount);
        using (var mp2Full = JsonDocument.Parse(File.ReadAllText(mp2.FullImportPath!)))
        {
            var emails = mp2Full.RootElement.GetProperty("people").EnumerateArray()
                .Select(p => p.GetProperty("email").GetString()!).ToArray();
            Assert.Equal(["dir.b@contoso.com", "vp@contoso.com"], emails);
        }

        // Pass 3 declines remaining ic.a1 -> follow-up ImportPath is null, FullImportPath reuses mp2's matching aggregate export!
        clock.Advance(TimeSpan.FromMinutes(10));
        var mp3 = LinkedInReviewResolver.Resolve(
            multiPub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "decline")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Null(mp3.ImportPath);
        Assert.Equal(mp2.FullImportPath, mp3.FullImportPath);
        Assert.Equal(mp2.FullBatchId, mp3.FullBatchId);
        Assert.Equal(2, mp3.FullMatchCount);
        Assert.Equal(0, mp3.UnresolvedCount);

        // If the prior aggregate file was removed, a decline-only pass publishes a fresh validated full-only batch while keeping ImportPath null.
        File.Delete(mp2.FullImportPath!);
        clock.Advance(TimeSpan.FromMinutes(10));
        var mp4 = LinkedInReviewResolver.Resolve(
            multiPub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "decline")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Null(mp4.ImportPath);
        Assert.NotNull(mp4.FullImportPath);
        Assert.True(File.Exists(mp4.FullImportPath));
        Assert.NotNull(mp4.FullBatchId);
        Assert.Equal(2, mp4.FullMatchCount);

        // 5. Empty people array or count mismatch in sibling updates.json fails closed.
        var (_, emptyBatchSync, _) = CreateOrgSnapshot("empty-sibling-batch");
        var emptyBatchPub = PublishOrgReview(emptyBatchSync, 2,
            ("vp@contoso.com", "matched",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-vp-empty", "Morgan VP",
                    "VP Engineering at Contoso", "Contoso", "Redmond, Washington, United States", null,
                    LocationState: "Washington", LocationCountry: "United States")
            ]),
            ("dir.b@contoso.com", "no-match", []));
        File.WriteAllText(emptyBatchPub.ImportPath!, $$"""
            {
              "schemaVersion": 1,
              "batchId": "{{emptyBatchPub.BatchId:D}}",
              "observedAt": "2026-12-16T18:00:00Z",
              "producer": "org-explorer-find-linkedin-org",
              "people": []
            }
            """);
        Assert.Throws<FormatException>(() => LinkedInReviewResolver.Resolve(
            emptyBatchPub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "decline")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));

        // 6. LinkedIn-controlled profile text in review.md escapes Markdown links/HTML and collapses control characters.
        var (_, escapeSync, _) = CreateOrgSnapshot("escape-md");
        var escapePub = PublishOrgReview(escapeSync, 1,
            ("vp@contoso.com", "ambiguous",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/morgan-phish", "Morgan VP\n### Forged",
                    "[Confirm](https://phish.example) <script>x</script>", "OtherCo", "Seattle\r\nWA", null)
            ]));
        var escapedMd = File.ReadAllText(escapePub.ReviewMarkdownPath!);
        Assert.DoesNotContain("[Confirm](https://phish.example)", escapedMd, StringComparison.Ordinal);
        Assert.Contains("\\[Confirm\\](https://phish.example)", escapedMd, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", escapedMd, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", escapedMd, StringComparison.Ordinal);
        Assert.DoesNotContain("\n### Forged", escapedMd, StringComparison.Ordinal);
    }

    private static LinkedInCandidate MorganCandidate { get; } =
        new("https://www.linkedin.com/in/morgan-vp", "Morgan VP", "VP Engineering at Contoso", "Contoso",
            "Redmond, Washington, United States", null, LocationState: "Washington", LocationCountry: "United States");

    private static void TamperWithImport(string path, string tamper)
    {
        var batch = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var first = batch["people"]!.AsArray()[0]!.AsObject();
        switch (tamper)
        {
            case "archived": first["archived"] = true; break;
            case "observedAt": batch["observedAt"] = "2026-13-45T99:00:00Z"; break;
            case "batchId": batch["batchId"] = Guid.NewGuid().ToString("D"); break;
            case "url": first["linkedInProfileUrl"] = "https://www.linkedin.com/in/someone-else"; break;
            default: throw new ArgumentOutOfRangeException(nameof(tamper), tamper, null);
        }
        File.WriteAllText(path, batch.ToJsonString());
    }

    [Fact]
    public void Publish_records_outcomes_only_after_the_export_is_moved_so_a_failed_move_leaves_the_people_searchable()
    {
        var (_, syncFolder, workspaceId) = CreateOrgSnapshot("move-fails");
        var ledgerFile = Path.Combine(StateRoot, "ledgers", $"{workspaceId:D}.json");
        // A file where the Imports folder belongs makes moving the export fail.
        File.WriteAllText(ImportsRoot, "not a folder");

        var run = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 2, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using var session = LinkedInLookupSession.Open(run.RunPath, clock);
        Assert.Equal("matched", session.EvaluateCandidates("vp@contoso.com", [MorganCandidate]).Outcome);
        Assert.Equal("ambiguous", session.EvaluateCandidates("dir.b@contoso.com", AmbiguousBobCandidates).Outcome);

        Assert.ThrowsAny<IOException>(() => session.Publish());
        Assert.False(File.Exists(ledgerFile));

        var nextRun = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 2, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(0, nextRun.SkippedCooldownCount);
        Assert.Equal(["vp@contoso.com", "dir.b@contoso.com"], nextRun.Targets.Select(t => t.Email).ToArray());

        // Retrying the failed run once the folder is available publishes it and only then records outcomes.
        File.Delete(ImportsRoot);
        var published = session.Publish();
        Assert.True(File.Exists(published.ImportPath));
        Assert.Null(published.Warnings);
        Assert.True(File.Exists(ledgerFile));
    }

    [Fact]
    public void Publish_keeps_the_moved_export_valid_and_only_warns_when_the_ledger_cannot_be_saved()
    {
        var (workspaceDir, syncFolder, workspaceId) = CreateOrgSnapshot("ledger-fails");
        var run = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 1, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        // A folder where the ledger file belongs makes saving the ledger fail.
        Directory.CreateDirectory(Path.Combine(StateRoot, "ledgers", $"{workspaceId:D}.json"));

        PublishResult published;
        using (var session = LinkedInLookupSession.Open(run.RunPath, clock))
        {
            Assert.Equal("matched", session.EvaluateCandidates("vp@contoso.com", [MorganCandidate]).Outcome);
            published = session.Publish();
        }

        Assert.True(File.Exists(published.ImportPath));
        Assert.Contains("searched again", Assert.Single(published.Warnings!), StringComparison.Ordinal);
        using (var app = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
            var preview = app.PreviewImportFile(published.ImportPath!);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
        }
        var nextRun = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 1, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(0, nextRun.SkippedCooldownCount);
        Assert.Equal(["vp@contoso.com"], nextRun.Targets.Select(t => t.Email).ToArray());
    }

    [Fact]
    public void A_no_match_is_provisional_until_every_fallback_search_finishes_and_a_hard_stop_leaves_the_person_unsearched()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("provisional");
        var run = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 2, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        var fallbackSearches = run.Targets[0].FallbackSearchUrls.Count;
        Assert.True(fallbackSearches > 0);

        PublishResult interrupted;
        using (var session = LinkedInLookupSession.Open(run.RunPath, clock))
        {
            var primary = session.EvaluateCandidates("vp@contoso.com", []);
            Assert.Equal("no-match", primary.Outcome);
            Assert.Equal(fallbackSearches, primary.RemainingSearches);
            Assert.Equal("vp@contoso.com", session.PrepareNextNavigation().Target?.Email);
            Assert.True(session.CheckPageForHardStop(
                "https://www.linkedin.com/checkpoint/challenge/1", "CAPTCHA required", null).Stopped);
            interrupted = session.Publish();
        }
        Assert.Equal(0, interrupted.NoMatchCount);
        Assert.Null(interrupted.ReviewMarkdownPath);
        Assert.Equal(5, interrupted.RemainingInSubtree);

        var resumed = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 2, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(0, resumed.SkippedCooldownCount);
        Assert.Equal(["vp@contoso.com", "dir.b@contoso.com"], resumed.Targets.Select(t => t.Email).ToArray());

        PublishResult finished;
        using (var session = LinkedInLookupSession.Open(resumed.RunPath, clock))
        {
            // A fallback search that finds the Person settles it; only the last empty search is a final no-match.
            for (var search = 0; search < fallbackSearches; search++)
                Assert.NotNull(session.EvaluateCandidates("vp@contoso.com", []).RemainingSearches);
            Assert.Equal("matched", session.EvaluateCandidates("vp@contoso.com", [MorganCandidate]).Outcome);
            for (var search = 0; search < fallbackSearches; search++)
                Assert.NotNull(session.EvaluateCandidates("dir.b@contoso.com", []).RemainingSearches);
            var last = session.EvaluateCandidates("dir.b@contoso.com", []);
            Assert.Equal("no-match", last.Outcome);
            Assert.Null(last.RemainingSearches);
            finished = session.Publish();
        }
        Assert.Equal(1, finished.MatchedCount);
        Assert.Equal(1, finished.NoMatchCount);
        Assert.NotNull(finished.ReviewMarkdownPath);
    }

    [Fact]
    public void A_no_match_after_an_ambiguous_evaluation_stays_provisional_until_every_fallback_search_finishes()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("provisional-after-ambiguous");
        var run = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 2, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        var fallbackSearches = run.Targets[0].FallbackSearchUrls.Count;
        Assert.True(fallbackSearches > 0);

        PublishResult interrupted;
        using (var session = LinkedInLookupSession.Open(run.RunPath, clock))
        {
            Assert.Equal("ambiguous", session.EvaluateCandidates("vp@contoso.com", AmbiguousMorganCandidates).Outcome);

            // Profile verification eliminates the candidates, yet no fallback search has run.
            var verified = session.EvaluateCandidates("vp@contoso.com", []);
            Assert.Equal("no-match", verified.Outcome);
            Assert.Equal(fallbackSearches, verified.RemainingSearches);
            Assert.Equal("vp@contoso.com", session.PrepareNextNavigation().Target?.Email);
            Assert.True(session.CheckPageForHardStop(
                "https://www.linkedin.com/checkpoint/challenge/1", "CAPTCHA required", null).Stopped);
            interrupted = session.Publish();
        }
        Assert.Equal(0, interrupted.NoMatchCount);
        Assert.Equal(0, interrupted.AmbiguousCount);
        Assert.Equal(5, interrupted.RemainingInSubtree);

        var resumed = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 2, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Equal(0, resumed.SkippedCooldownCount);
        Assert.Equal("vp@contoso.com", resumed.Targets[0].Email);

        using var finishing = LinkedInLookupSession.Open(resumed.RunPath, clock);
        Assert.Equal("ambiguous", finishing.EvaluateCandidates("vp@contoso.com", AmbiguousMorganCandidates).Outcome);
        for (var search = 0; search <= fallbackSearches; search++)
        {
            var result = finishing.EvaluateCandidates("vp@contoso.com", []);
            Assert.Equal("no-match", result.Outcome);
            int? expectedRemaining = search < fallbackSearches ? fallbackSearches - search : null;
            Assert.Equal(expectedRemaining, result.RemainingSearches);
        }
        Assert.Equal(1, finishing.Publish().NoMatchCount);
    }

    [Fact]
    public void An_ambiguous_fallback_keeps_the_progress_of_earlier_empty_searches_so_verification_can_finish_the_no_match()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("ambiguous-fallback-progress");
        var run = LinkedInLookupSession.StartOrgRun(
            syncFolder, "vp@contoso.com", limit: 2, stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        var fallbackSearches = run.Targets[0].FallbackSearchUrls.Count;
        Assert.True(fallbackSearches > 0);

        using var session = LinkedInLookupSession.Open(run.RunPath, clock);
        Assert.Equal(fallbackSearches, session.EvaluateCandidates("vp@contoso.com", []).RemainingSearches);
        for (var search = 1; search < fallbackSearches; search++)
            Assert.NotNull(session.EvaluateCandidates("vp@contoso.com", []).RemainingSearches);

        // The last fallback is ambiguous and profile verification then eliminates every candidate: all searches ran.
        Assert.Equal("ambiguous", session.EvaluateCandidates("vp@contoso.com", AmbiguousMorganCandidates).Outcome);
        var verified = session.EvaluateCandidates("vp@contoso.com", []);
        Assert.Equal("no-match", verified.Outcome);
        Assert.Null(verified.RemainingSearches);
        Assert.Equal(1, session.Publish().NoMatchCount);
    }

    [Fact]
    public void Run_state_is_deleted_once_a_run_is_sealed_or_abandoned_and_a_run_with_no_targets_leaves_none()
    {
        var (_, syncFolder, workspaceId) = CreateOrgSnapshot("run-lifecycle");
        var ledgerFile = Path.Combine(StateRoot, "ledgers", $"{workspaceId:D}.json");

        var nothing = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["ceo@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        Assert.Empty(nothing.Targets);
        Assert.Null(nothing.RunPath);
        Assert.False(Directory.Exists(Path.Combine(StateRoot, ".staging")));

        var abandoned = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["dir.b@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var session = LinkedInLookupSession.Open(abandoned.RunPath, clock))
        {
            session.DeclinePerson("dir.b@contoso.com");
            session.Abandon();
            Assert.False(Directory.Exists(abandoned.RunPath));
        }
        Assert.False(File.Exists(ledgerFile));
        Assert.False(Directory.Exists(ImportsRoot));

        var sealedRun = LinkedInLookupSession.StartPersonRun(
            syncFolder, ["vp@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using (var session = LinkedInLookupSession.Open(sealedRun.RunPath, clock))
        {
            session.ConfirmSelection("vp@contoso.com", "https://www.linkedin.com/in/morgan-vp");
            Assert.NotNull(session.Publish().ImportPath);
            // The lease is released and the state deleted by Publish itself, not by disposing the session.
            Assert.False(Directory.Exists(sealedRun.RunPath));
            Assert.Throws<InvalidOperationException>(() => session.Publish());
        }
        Assert.Throws<FileNotFoundException>(() => LinkedInLookupSession.Open(sealedRun.RunPath, clock));
        Assert.Empty(Directory.GetDirectories(Path.Combine(StateRoot, ".staging")));
    }

    [Fact]
    public void Orphaned_run_state_older_than_seven_days_expires_when_the_next_run_starts()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("run-expiry");
        RunPathAfter(TimeSpan.Zero, "ic.a1@contoso.com", out var orphan);
        RunPathAfter(TimeSpan.FromDays(6), "ic.b1@contoso.com", out var recent);
        Assert.True(Directory.Exists(orphan));
        Assert.True(Directory.Exists(recent));

        RunPathAfter(TimeSpan.FromDays(2), "dir.b@contoso.com", out var current);
        Assert.False(Directory.Exists(orphan));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(current));

        void RunPathAfter(TimeSpan wait, string target, out string runPath)
        {
            clock.Advance(wait);
            runPath = LinkedInLookupSession.StartPersonRun(
                syncFolder, [target], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock).RunPath!;
        }
    }

    [Fact]
    public void Orphaned_run_directories_without_a_state_file_expire_by_age_unless_their_lease_is_held()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("run-expiry-no-state");
        var staging = Path.Combine(StateRoot, ".staging");
        var now = clock.GetUtcNow().UtcDateTime;
        FileStream? leaseHolder = null;
        try
        {
            // A resolve staging folder left by a crash and a run folder whose state write failed carry no start time.
            var crashedResolve = OrphanDirectory("resolve-" + Guid.NewGuid().ToString("D"), TimeSpan.FromDays(8));
            var failedStateWrite = OrphanDirectory(Guid.NewGuid().ToString("D"), TimeSpan.FromDays(8));
            var recent = OrphanDirectory(Guid.NewGuid().ToString("D"), TimeSpan.FromDays(6));
            var leased = OrphanDirectory(Guid.NewGuid().ToString("D"), TimeSpan.FromDays(8), holdLease: true);

            LinkedInLookupSession.StartPersonRun(
                syncFolder, ["dir.b@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);

            Assert.False(Directory.Exists(crashedResolve));
            Assert.False(Directory.Exists(failedStateWrite));
            Assert.True(Directory.Exists(recent));
            Assert.True(Directory.Exists(leased));
        }
        finally
        {
            leaseHolder?.Dispose();
        }

        string OrphanDirectory(string name, TimeSpan age, bool holdLease = false)
        {
            var directory = Path.Combine(staging, name);
            Directory.CreateDirectory(directory);
            if (holdLease)
                leaseHolder = new FileStream(Path.Combine(directory, ".lease"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Directory.SetLastWriteTimeUtc(directory, now - age);
            return directory;
        }
    }

    [Theory]
    [InlineData("untouched")]
    [InlineData("archived")]
    [InlineData("observedAt")]
    [InlineData("batchId")]
    [InlineData("url")]
    public void ResolveReview_reuses_a_cached_aggregate_only_while_it_still_validates_as_the_import_it_claims_to_be(string tamper)
    {
        var (workspaceDir, syncFolder, _) = CreateOrgSnapshot("cached-aggregate-" + tamper);
        var pub = PublishOrgReview(syncFolder, 3,
            ("vp@contoso.com", "matched", [MorganCandidate]),
            ("dir.b@contoso.com", "ambiguous", AmbiguousBobCandidates),
            ("ic.a1@contoso.com", "no-match", []));
        clock.Advance(TimeSpan.FromHours(1));
        var pass1 = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "accept", CandidateIndex: 1)],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        var cached = pass1.FullImportPath!;
        if (tamper != "untouched") TamperWithImport(cached, tamper);

        clock.Advance(TimeSpan.FromMinutes(10));
        var pass2 = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("ic.a1@contoso.com", "decline")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);

        Assert.Null(pass2.ImportPath);
        Assert.Equal(2, pass2.FullMatchCount);
        if (tamper == "untouched")
        {
            Assert.Equal(cached, pass2.FullImportPath);
            Assert.Equal(pass1.FullBatchId, pass2.FullBatchId);
            return;
        }

        Assert.NotEqual(cached, pass2.FullImportPath);
        Assert.NotEqual(pass1.FullBatchId, pass2.FullBatchId);
        using (var regenerated = JsonDocument.Parse(File.ReadAllText(pass2.FullImportPath!)))
        {
            Assert.Equal(pass2.FullBatchId!.Value.ToString("D"), regenerated.RootElement.GetProperty("batchId").GetString());
            Assert.All(regenerated.RootElement.GetProperty("people").EnumerateArray(), person =>
                Assert.Equal(["email", "linkedInProfileUrl"], person.EnumerateObject().Select(p => p.Name).ToArray()));
        }
        using var app = ApplicationWorkflow.CreateFileBacked();
        Assert.True(app.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), app.Status);
        var preview = app.PreviewImportFile(pass2.FullImportPath!);
        Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
    }

    [Fact]
    public void ResolveReview_fails_closed_when_the_source_run_batch_has_an_invalid_observedAt()
    {
        var (_, syncFolder, _) = CreateOrgSnapshot("source-observed-at");
        var pub = PublishOrgReview(syncFolder, 2,
            ("vp@contoso.com", "matched", [MorganCandidate]),
            ("dir.b@contoso.com", "no-match", []));
        TamperWithImport(pub.ImportPath!, "observedAt");

        Assert.Throws<FormatException>(() => LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("dir.b@contoso.com", "decline")],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock));
    }

    [Fact]
    public void ResolveReview_keeps_the_published_import_and_only_warns_when_the_ledger_cannot_be_saved()
    {
        var (_, syncFolder, workspaceId) = CreateOrgSnapshot("resolve-ledger-fails");
        var pub = PublishOrgReview(syncFolder, 1, ("vp@contoso.com", "ambiguous", AmbiguousMorganCandidates));
        var ledgerFile = Path.Combine(StateRoot, "ledgers", $"{workspaceId:D}.json");
        File.Delete(ledgerFile);
        Directory.CreateDirectory(ledgerFile);

        clock.Advance(TimeSpan.FromHours(1));
        var resolved = LinkedInReviewResolver.Resolve(
            pub.BatchId.ToString("D"),
            [new ReviewDecision("vp@contoso.com", "accept", CandidateIndex: 1)],
            stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);

        Assert.True(File.Exists(resolved.ImportPath));
        Assert.Contains("searched again", Assert.Single(resolved.Warnings!), StringComparison.Ordinal);
    }

    private static Task<(int ExitCode, string Output, string Error)> RunCli(params string[] arguments) =>
        LinkedInLookupTests.RunCli(arguments);

    public void Dispose()
    {
        if (Directory.Exists(root))
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
