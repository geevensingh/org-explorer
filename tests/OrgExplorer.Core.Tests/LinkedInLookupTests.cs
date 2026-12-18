using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OrgExplorer.LinkedInLookup;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Collection("RealOsProcessAndFilesystem")]
[Trait("Category", "Filesystem")]
public sealed class LinkedInLookupTests : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", ".test-workspaces",
        "linkedin-lookup-" + Guid.NewGuid().ToString("N")));

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));

    private string Local(string name) => Path.Combine(root, name);
    private string StateRoot => Local("state");
    private string ImportsRoot => Local("imports");

    private (string SyncFolder, string SnapshotFile, Guid WorkspaceId) CreateFictitiousSnapshot()
    {
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(Local("workspace")), workflow.Status);
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "98000000-0000-4000-8000-000000000001",
              "observedAt": "2026-12-01T17:00:00Z",
              "producer": "LinkedIn lookup test",
              "people": [
                {
                  "email": "manager@contoso.com",
                  "displayName": "Morgan Manager",
                  "alias": "mmgr",
                  "jobTitle": "Engineering Director",
                  "department": "Core Platform",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "linkedInProfileUrl": "https://www.linkedin.com/in/morgan-manager",
                  "managerEmail": null
                },
                {
                  "email": "priya@contoso.com",
                  "displayName": "Priyanka Rao (Cloud)",
                  "preferredName": "Priya",
                  "alias": "prao",
                  "jobTitle": "Principal PM Manager",
                  "department": "Cloud AI",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "managerEmail": "manager@contoso.com"
                },
                {
                  "email": "alex.a@contoso.com",
                  "displayName": "Alex Smith",
                  "jobTitle": "Software Engineer",
                  "officeState": "Texas",
                  "officeCountry": "United States",
                  "managerEmail": "manager@contoso.com"
                },
                {
                  "email": "alex.b@contoso.com",
                  "displayName": "Alex Smith",
                  "jobTitle": "Product Designer",
                  "officeState": "California",
                  "officeCountry": "United States",
                  "managerEmail": "manager@contoso.com"
                },
                {
                  "email": "v-sam@contoso.com",
                  "displayName": "Sam Vendor",
                  "jobTitle": "Security Consultant",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "managerEmail": "manager@contoso.com"
                },
                {
                  "email": "jordan@contoso.com",
                  "displayName": "Jordan Former",
                  "jobTitle": "Senior Engineer",
                  "managerEmail": "manager@contoso.com",
                  "archived": true
                }
              ]
            }
            """);
        Assert.True(import.CanApply, string.Join("; ", import.Errors));
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var snapshotFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));
        return (syncFolder, snapshotFile, workflow.Synchronization.WorkspaceId!.Value);
    }

    [Fact]
    public void StartPersonRun_resolves_targets_skips_existing_urls_flags_ambiguity_and_omits_empty_import()
    {
        var (syncFolder, _, workspaceId) = CreateFictitiousSnapshot();

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["MMGR", "Priya", "v-sam@contoso.com", "Jordan Former", "Alex Smith", "Nobody Real"],
            companyOverride: null,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.Equal(workspaceId, started.WorkspaceId);
        Assert.Single(started.SkippedExisting);
        Assert.Equal("manager@contoso.com", started.SkippedExisting[0].Email);
        Assert.Equal("https://www.linkedin.com/in/morgan-manager", started.SkippedExisting[0].ExistingLinkedInUrl);

        Assert.Equal(
            ["priya@contoso.com", "v-sam@contoso.com", "jordan@contoso.com"],
            started.Targets.Select(target => target.Email).ToArray());
        Assert.All(started.Targets, target => Assert.Equal("Contoso", target.ExpectedEmployer));

        Assert.Equal(2, started.UnresolvedTargets.Count);
        var ambiguous = started.UnresolvedTargets.Single(item => item.Query == "Alex Smith");
        Assert.Equal("ambiguous", ambiguous.Reason);
        Assert.Equal(["alex.a@contoso.com", "alex.b@contoso.com"],
            ambiguous.Matches.Select(match => match.Email).Order(StringComparer.Ordinal).ToArray());
        var missing = started.UnresolvedTargets.Single(item => item.Query == "Nobody Real");
        Assert.Equal("not-found", missing.Reason);
        Assert.Empty(missing.Matches);

        using var session = LinkedInLookupSession.Open(started.RunPath, clock);
        var published = session.Publish();

        Assert.Null(published.ImportPath);
        Assert.Equal(0, published.MatchedCount);
        Assert.Equal(1, published.SkippedExistingCount);
        Assert.False(Directory.Exists(ImportsRoot));
    }

    [Theory]
    [InlineData("https://www.linkedin.com/in/priya-rao", "https://www.linkedin.com/in/priya-rao")]
    [InlineData("https://uk.linkedin.com/in/Priya-Rao-123/?miniProfileUrn=urn%3Ali%3Afoo#top", "https://www.linkedin.com/in/priya-rao-123")]
    [InlineData("https://linkedin.com/in/jane-doe/details/experience/", "https://www.linkedin.com/in/jane-doe")]
    [InlineData("https://de.linkedin.com/in/hans-mueller/", "https://www.linkedin.com/in/hans-mueller")]
    public void LinkedInUrl_canonicalizes_valid_profile_urls(string input, string expected)
    {
        Assert.True(LinkedInUrl.TryCanonicalize(input, out var canonical, out var error), error);
        Assert.Equal(expected, canonical);
    }

    [Theory]
    [InlineData("https://www.linkedin.com/sales/lead/ACwAA123")]
    [InlineData("https://www.linkedin.com/pub/jane-doe/1/2/3")]
    [InlineData("https://www.linkedin.com/company/contoso")]
    [InlineData("https://www.linkedin.com/in/")]
    [InlineData("http://www.linkedin.com/in/jane-doe")]
    [InlineData("https://evil-linkedin.com/in/jane-doe")]
    [InlineData("not a url")]
    public void LinkedInUrl_rejects_non_profile_or_invalid_urls(string input)
    {
        Assert.False(LinkedInUrl.TryCanonicalize(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void EvaluateCandidates_enforces_four_part_high_confidence_bar_and_duplicate_url_guard()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["priya@contoso.com", "alex.a@contoso.com", "v-sam@contoso.com", "jordan@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        // 1. High-confidence match: preferred name + middle initial + employer + role + metro geography
        var priyaOutcome = session.EvaluateCandidates("priya@contoso.com",
        [
            new LinkedInCandidate(
                "https://uk.linkedin.com/in/Priya-Rao/?miniProfileUrn=urn%3Ali%3Atest",
                "Priya K. Rao",
                "Principal Product Manager at Contoso",
                "Contoso",
                "Greater Seattle Area",
                "Cloud AI leadership at Contoso")
        ]);
        Assert.Equal("matched", priyaOutcome.Outcome);
        Assert.Equal("https://www.linkedin.com/in/priya-rao", priyaOutcome.CanonicalUrl);
        Assert.False(priyaOutcome.NeedsProfileVerification);

        // 2. Multiple plausible name + employer candidates -> ambiguous (never guess)
        var alexOutcome = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-tx-1", "Alex Smith", "Software Engineer at Contoso", "Contoso", "Austin, Texas", null),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-tx-2", "Alex M. Smith", "Senior Software Engineer at Contoso", "Contoso", "Dallas, Texas", null)
        ]);
        Assert.Equal("ambiguous", alexOutcome.Outcome);
        Assert.Null(alexOutcome.CanonicalUrl);
        Assert.Equal(2, alexOutcome.Candidates.Count);

        // 3. Duplicate URL against existing snapshot Person -> forced ambiguous
        var snapshotCollision = session.EvaluateCandidates("v-sam@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/morgan-manager?trk=1", "Sam Vendor", "Security Consultant at Contoso", "Contoso", "Seattle, Washington", null)
        ]);
        Assert.Equal("ambiguous", snapshotCollision.Outcome);
        Assert.Contains("manager@contoso.com", snapshotCollision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(snapshotCollision.Warnings!, warning =>
            warning.Contains("Duplicate URL", StringComparison.Ordinal) &&
            warning.Contains("manager@contoso.com", StringComparison.OrdinalIgnoreCase));

        // 4. Duplicate URL against same-run confirmed match -> forced ambiguous
        var runCollision = session.EvaluateCandidates("jordan@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/PRIYA-RAO/", "Jordan Former", "Senior Engineer at Contoso", "Contoso", "Redmond, WA", null)
        ]);
        Assert.Equal("ambiguous", runCollision.Outcome);
        Assert.Contains("priya@contoso.com", runCollision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateCandidates_warns_about_duplicate_urls_on_every_returned_review_candidate()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["priya@contoso.com", "alex.a@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        // Neither candidate is owned by another Person, so no warning is invented.
        var clean = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-tx-1", "Alex Smith", "Software Engineer at Contoso", "Contoso", "Austin, Texas", null),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-tx-2", "Alex Smith", "Software Engineer at Contoso", "Contoso", "Dallas, Texas", null)
        ]);
        Assert.Equal("ambiguous", clean.Outcome);
        Assert.Null(clean.Warnings);

        // A multi-candidate ambiguity still reports a snapshot-owned URL.
        var snapshotOwned = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-tx-1", "Alex Smith", "Software Engineer at Contoso", "Contoso", "Austin, Texas", null),
            new LinkedInCandidate("https://www.linkedin.com/in/morgan-manager", "Alex Smith", "Software Engineer at Contoso", "Contoso", "Dallas, Texas", null)
        ]);
        Assert.Equal("ambiguous", snapshotOwned.Outcome);
        Assert.Equal(2, snapshotOwned.Candidates.Count);
        var snapshotWarning = Assert.Single(snapshotOwned.Warnings!);
        Assert.Contains("Duplicate URL", snapshotWarning, StringComparison.Ordinal);
        Assert.Contains("https://www.linkedin.com/in/morgan-manager", snapshotWarning, StringComparison.Ordinal);
        Assert.Contains("manager@contoso.com", snapshotWarning, StringComparison.OrdinalIgnoreCase);

        // So does a URL staged earlier in this run, even when employer corroboration is what keeps the result ambiguous.
        Assert.Equal("matched", session.EvaluateCandidates("priya@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/priya-rao", "Priya K. Rao", "Principal Product Manager at Contoso",
                "Contoso", "Greater Seattle Area", "Cloud AI leadership at Contoso")
        ]).Outcome);
        var runOwned = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/priya-rao", "Alex Smith", "Engineer at Fabrikam", "Fabrikam", "Austin, Texas", null),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-fab", "Alex Smith", "Engineer at Fabrikam", "Fabrikam", "Dallas, Texas", null)
        ]);
        Assert.Equal("ambiguous", runOwned.Outcome);
        Assert.Equal(2, runOwned.Candidates.Count);
        Assert.Contains("priya@contoso.com", Assert.Single(runOwned.Warnings!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateCandidates_supports_company_override_nicknames_missing_geography_and_profile_verification_hint()
    {
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(Local("override-ws")), workflow.Status);
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "98000000-0000-4000-8000-000000000002",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                {
                  "email": "rlee@subsidiary-corp.com",
                  "displayName": "Robert Lee (Platform)",
                  "jobTitle": "Staff Software Engineer",
                  "managerEmail": null
                },
                {
                  "email": "wei@subsidiary-corp.com",
                  "displayName": "Wei Chen",
                  "jobTitle": "Principal Architect",
                  "officeState": "Oregon",
                  "managerEmail": "rlee@subsidiary-corp.com"
                },
                {
                  "email": "nobody@subsidiary-corp.com",
                  "displayName": "Zoe Unique",
                  "managerEmail": "rlee@subsidiary-corp.com"
                }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("override-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["rlee@subsidiary-corp.com", "wei@subsidiary-corp.com", "nobody@subsidiary-corp.com"],
            companyOverride: "Fabrikam Cloud",
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        // Nickname Robert -> Bob, parenthetical stripped, --company override, missing snapshot geography
        var bobOutcome = session.EvaluateCandidates("rlee@subsidiary-corp.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/bob-lee-eng", "Bob Lee", "Staff Software Engineer at Fabrikam Cloud", "Fabrikam Cloud", "Seattle, WA", null)
        ]);
        Assert.Equal("matched", bobOutcome.Outcome);
        Assert.Equal("https://www.linkedin.com/in/bob-lee-eng", bobOutcome.CanonicalUrl);

        // Truncated card with name + employer match but zero secondary corroboration -> ambiguous + NeedsProfileVerification
        var weiOutcome = session.EvaluateCandidates("wei@subsidiary-corp.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/wei-chen-fc", "Wei Chen", "Fabrikam Cloud", "Fabrikam Cloud", null, null)
        ]);
        Assert.Equal("ambiguous", weiOutcome.Outcome);
        Assert.True(weiOutcome.NeedsProfileVerification);

        // Selective profile open for an ambiguous target still enforces the 4-10s pacing delay even as the final target.
        session.RecordNavigation();
        var profileTooEarly = session.PrepareNextNavigation("wei@subsidiary-corp.com");
        Assert.False(profileTooEarly.Allowed);
        Assert.Equal("wei@subsidiary-corp.com", profileTooEarly.Target!.Email);
        Assert.InRange(profileTooEarly.WaitMilliseconds, 4_000, 10_000);
        clock.Advance(TimeSpan.FromMilliseconds(profileTooEarly.WaitMilliseconds));
        var profileReady = session.PrepareNextNavigation("wei@subsidiary-corp.com");
        Assert.True(profileReady.Allowed);
        Assert.Equal("wei@subsidiary-corp.com", profileReady.Target!.Email);

        // Enriched profile read re-evaluates to high-confidence matched.
        var weiVerified = session.EvaluateCandidates("wei@subsidiary-corp.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/wei-chen-fc", "Wei Chen", "Principal Architect at Fabrikam Cloud", "Fabrikam Cloud", "Portland, Oregon", null)
        ]);
        Assert.Equal("matched", weiVerified.Outcome);

        // No name matches at all -> no-match
        var zoeOutcome = session.EvaluateCandidates("nobody@subsidiary-corp.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/unrelated-person", "Unrelated Person", "Manager at OtherCo", "OtherCo", "Boston", null)
        ]);
        Assert.Equal("no-match", zoeOutcome.Outcome);
    }

    [Fact]
    public void EvaluateCandidates_rejects_former_employers_distinct_unisex_names_and_conflicting_middle_names()
    {
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(Local("strict-ws")), workflow.Status);
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "98000000-0000-4000-8000-000000000004",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                {
                  "email": "samuel@contoso.com",
                  "displayName": "Samuel Karen Reed",
                  "preferredName": "Sam",
                  "alias": "sreed",
                  "jobTitle": "Principal Engineer",
                  "officeState": "Washington",
                  "managerEmail": null
                },
                {
                  "email": "other@contoso.com",
                  "displayName": "Taylor Vance",
                  "alias": "sam",
                  "jobTitle": "Program Manager",
                  "managerEmail": "samuel@contoso.com"
                }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("strict-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);

        // Alias ("sam" on Taylor) must not silently shadow Preferred name ("Sam" on Samuel).
        var ambiguousAlias = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["Sam"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        var collision = Assert.Single(ambiguousAlias.UnresolvedTargets);
        Assert.Equal("ambiguous", collision.Reason);
        Assert.Equal(["other@contoso.com", "samuel@contoso.com"],
            collision.Matches.Select(match => match.Email).Order(StringComparer.Ordinal).ToArray());

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["samuel@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        // Explicit CurrentEmployer at another company must not be overridden by "Past: Contoso" in snippet.
        var formerWithCurrent = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-former", "Samuel Reed",
                "Principal Engineer at Fabrikam | Ex-Contoso", "Fabrikam", "Seattle, WA", "Past: Principal Engineer at Contoso")
        ]);
        Assert.Equal("ambiguous", formerWithCurrent.Outcome);

        // Null CurrentEmployer with "Ex-Contoso" / "Past: Contoso" must not corroborate current employer.
        var formerNoCurrent = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-ex", "Samuel Reed",
                "Principal Engineer at Fabrikam | Ex-Contoso", null, "Seattle, WA", "Past: Contoso")
        ]);
        Assert.Equal("ambiguous", formerNoCurrent.Outcome);

        // Long role title between past-employer marker and company name (exceeding 3 tokens) must still be rejected.
        var formerLongTitle = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-prev", "Samuel Reed",
                "Engineer at Fabrikam, previously Senior Software Engineer at Contoso", null, "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", formerLongTitle.Outcome);

        // Historical/unclear affiliations ("Contoso alumni", closed experience date ranges) without CurrentEmployer must stay ambiguous.
        var alumniHeadline = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-alum", "Samuel Reed",
                "Contoso alumni | Principal Engineer", null, "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", alumniHeadline.Outcome);
        Assert.True(alumniHeadline.NeedsProfileVerification);

        var historicalSnippet = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-hist", "Samuel Reed",
                "Principal Engineer", null, "Seattle, WA", "Experience: Software Engineer at Contoso (2018–2020)")
        ]);
        Assert.Equal("ambiguous", historicalSnippet.Outcome);
        Assert.True(historicalSnippet.NeedsProfileVerification);

        // Explicit current clause after a past clause still corroborates current employment.
        var exThenCurrent = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-now", "Samuel Reed",
                "Ex-Fabrikam, now Principal Software Engineer at Contoso", null, "Seattle, WA", null)
        ]);
        Assert.Equal("matched", exThenCurrent.Outcome);

        // Country-only ("Germany") and city/country ("Berlin, Germany") locations without explicit normalized fields must still flag country conflict.
        var countryOnlyConflict = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-de-1", "Samuel Reed",
                "Principal Engineer at Contoso", "Contoso", "Germany", null)
        ]);
        Assert.Equal("ambiguous", countryOnlyConflict.Outcome);
        Assert.Contains("country conflict", countryOnlyConflict.Reason, StringComparison.OrdinalIgnoreCase);

        var cityCountryConflict = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-de-2", "Samuel Reed",
                "Principal Engineer at Contoso", "Contoso", "Berlin, Germany", null)
        ]);
        Assert.Equal("ambiguous", cityCountryConflict.Outcome);
        Assert.Contains("country conflict", cityCountryConflict.Reason, StringComparison.OrdinalIgnoreCase);

        // Distinct given name (Samantha != Samuel) must not match.
        var wrongGivenName = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/samantha-reed", "Samantha Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("no-match", wrongGivenName.Outcome);

        // Conflicting full middle name sharing first letter (Kevin != Karen) must not match even via single-token PreferredName "Sam".
        var wrongMiddleName = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-kevin-reed", "Sam Kevin Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("no-match", wrongMiddleName.Outcome);

        // Matching middle initial ("K") with single-token PreferredName ("Sam") DOES match.
        var validMiddleInitial = session.EvaluateCandidates("samuel@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-k-reed", "Sam K. Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("matched", validMiddleInitial.Outcome);
    }

    private LinkedInLookupSession OpenSessionForPeople(string name, string peopleJson, string target, string? company = null)
    {
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(Local(name + "-ws")), workflow.Status);
        var import = workflow.PreviewImport($$"""
            {
              "schemaVersion": 1,
              "batchId": "98000000-0000-4000-8000-000000000318",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [{{peopleJson}}]
            }
            """);
        Assert.True(import.CanApply, string.Join("; ", import.Errors));
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local(name + "-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: [target],
            companyOverride: company,
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        Assert.Empty(started.UnresolvedTargets);
        return LinkedInLookupSession.Open(started.RunPath, clock);
    }

    [Fact]
    public void EvaluateCandidates_keeps_directory_middle_names_when_a_two_part_preferred_name_matches()
    {
        using var session = OpenSessionForPeople("preferred-middle", """
            {
              "email": "samuel.reed@contoso.com",
              "displayName": "Samuel Karen Reed",
              "preferredName": "Sam Reed",
              "jobTitle": "Principal Engineer",
              "officeState": "Washington",
              "officeCountry": "United States",
              "managerEmail": null
            }
            """, "samuel.reed@contoso.com");

        // Employer and location agree, but Kevin conflicts with the directory's Karen: kept for review, never staged.
        var conflictingMiddle = session.EvaluateCandidates("samuel.reed@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-kevin-reed", "Sam Kevin Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", conflictingMiddle.Outcome);
        Assert.Null(conflictingMiddle.CanonicalUrl);
        Assert.Null(conflictingMiddle.RemainingSearches);
        var retained = Assert.Single(conflictingMiddle.Candidates);
        Assert.Equal("https://www.linkedin.com/in/sam-kevin-reed", retained.CanonicalUrl);
        Assert.Contains("middle name conflicts", retained.Note, StringComparison.OrdinalIgnoreCase);

        var omittedMiddle = session.EvaluateCandidates("samuel.reed@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-reed-plain", "Sam Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("matched", omittedMiddle.Outcome);

        var middleInitial = session.EvaluateCandidates("samuel.reed@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-k-reed-initial", "Sam K. Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("matched", middleInitial.Outcome);

        var sameMiddle = session.EvaluateCandidates("samuel.reed@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-karen-reed", "Sam Karen Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("matched", sameMiddle.Outcome);
    }

    [Fact]
    public void EvaluateCandidates_checks_candidate_middle_names_against_both_preferred_and_directory_names()
    {
        using var session = OpenSessionForPeople("preferred-middle-initial", """
            {
              "email": "samuel.reed@contoso.com",
              "displayName": "Samuel Karen Reed",
              "preferredName": "Sam K. Reed",
              "jobTitle": "Principal Engineer",
              "officeState": "Washington",
              "officeCountry": "United States",
              "managerEmail": null
            }
            """, "samuel.reed@contoso.com");

        // The preferred initial K is compatible with Kevin, but the directory's full Karen is not.
        var conflictingMiddle = session.EvaluateCandidates("samuel.reed@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/sam-kevin-reed", "Sam Kevin Reed",
                "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", conflictingMiddle.Outcome);
        Assert.Null(conflictingMiddle.CanonicalUrl);
        var retained = Assert.Single(conflictingMiddle.Candidates);
        Assert.Equal("https://www.linkedin.com/in/sam-kevin-reed", retained.CanonicalUrl);
        Assert.Contains("middle name conflicts", retained.Note, StringComparison.OrdinalIgnoreCase);

        foreach (var (handle, name) in new[] { ("sam-k-reed", "Sam K. Reed"), ("sam-karen-reed", "Sam Karen Reed"), ("sam-reed", "Sam Reed") })
        {
            var compatible = session.EvaluateCandidates("samuel.reed@contoso.com",
            [
                new LinkedInCandidate($"https://www.linkedin.com/in/{handle}", name,
                    "Principal Engineer at Contoso", "Contoso", "Seattle, WA", null)
            ]);
            Assert.True(compatible.Outcome == "matched", $"{name}: {compatible.Outcome}");
        }
    }

    [Fact]
    public void EvaluateCandidates_requires_an_exact_employer_name_not_a_longer_look_alike()
    {
        using var session = OpenSessionForPeople("employer-exact", """
            {
              "email": "casey.park@contoso.com",
              "displayName": "Casey Park",
              "jobTitle": "Principal Engineer",
              "officeState": "Washington",
              "officeCountry": "United States",
              "managerEmail": null
            }
            """, "casey.park@contoso.com", company: "Northwind");

        var lookAlikeEmployer = session.EvaluateCandidates("casey.park@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/casey-park-school", "Casey Park",
                "Principal Engineer at Northwind High School", "Northwind High School", "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", lookAlikeEmployer.Outcome);
        Assert.Null(lookAlikeEmployer.CanonicalUrl);

        var lookAlikeHeadline = session.EvaluateCandidates("casey.park@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/casey-park-headline", "Casey Park",
                "Principal Engineer at Northwind High School", null, "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", lookAlikeHeadline.Outcome);

        var exactEmployer = session.EvaluateCandidates("casey.park@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/casey-park-exact", "Casey Park",
                "Principal Engineer at NORTHWIND", "Northwind", "Seattle, WA", null)
        ]);
        Assert.Equal("matched", exactEmployer.Outcome);

        var exactHeadline = session.EvaluateCandidates("casey.park@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/casey-park-exact-headline", "Casey Park",
                "Principal Engineer at Northwind", null, "Seattle, WA", null)
        ]);
        Assert.Equal("matched", exactHeadline.Outcome);

        // A preposition inside a longer name does not start the employer: the whole name must be Northwind.
        var embeddedField = session.EvaluateCandidates("casey.park@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/casey-park-foundation-field", "Casey Park",
                "Principal Engineer", "Foundation for Northwind", "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", embeddedField.Outcome);
        Assert.Null(embeddedField.CanonicalUrl);

        var embeddedHeadline = session.EvaluateCandidates("casey.park@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/casey-park-foundation-headline", "Casey Park",
                "Principal Engineer at Foundation for Northwind", null, "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", embeddedHeadline.Outcome);
        Assert.Null(embeddedHeadline.CanonicalUrl);

        // A title that contains its own preposition still ends at the employer that follows "at".
        var titleWithPreposition = session.EvaluateCandidates("casey.park@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/casey-park-title-for", "Casey Park",
                "Principal Engineer for Azure at Northwind", null, "Seattle, WA", null)
        ]);
        Assert.Equal("matched", titleWithPreposition.Outcome);
    }

    [Fact]
    public void EvaluateCandidates_never_counts_past_employment_as_employer_corroboration()
    {
        using var session = OpenSessionForPeople("employer-past", """
            {
              "email": "robin.lee@contoso.com",
              "displayName": "Robin Lee",
              "jobTitle": "Principal Engineer",
              "officeState": "Washington",
              "officeCountry": "United States",
              "managerEmail": null
            }
            """, "robin.lee@contoso.com");

        string[] pastHeadlines =
        [
            "Principal Engineer at Contoso (Jan 2018 – Dec 2020)",
            "Principal Engineer at Contoso (January 2018 to December 2020)",
            "Principal Engineer at Contoso (2018–2020)",
            "Principal Engineer at Contoso (former)",
            "Former Principal Engineer at Contoso",
            "Ex-Contoso Principal Engineer",
            "Previously Principal Engineer at Contoso"
        ];
        foreach (var headline in pastHeadlines)
        {
            var past = session.EvaluateCandidates("robin.lee@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/robin-lee-past", "Robin Lee",
                    headline, null, "Seattle, WA", null)
            ]);
            Assert.True(past.Outcome == "ambiguous", $"'{headline}' should not corroborate: {past.Outcome}");
            Assert.Null(past.CanonicalUrl);
        }

        var pastEmployerField = session.EvaluateCandidates("robin.lee@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/robin-lee-past", "Robin Lee",
                "Principal Engineer", "Contoso (former)", "Seattle, WA", null)
        ]);
        Assert.Equal("ambiguous", pastEmployerField.Outcome);

        var stillCurrent = session.EvaluateCandidates("robin.lee@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/robin-lee-now", "Robin Lee",
                "Principal Engineer at Contoso (Jan 2018 – Present)", null, "Seattle, WA", null)
        ]);
        Assert.Equal("matched", stillCurrent.Outcome);
    }

    [Fact]
    public void EvaluateCandidates_needs_explicit_country_evidence_for_ambiguous_place_names()
    {
        using var usSession = OpenSessionForPeople("place-georgia-us", """
            {
              "email": "jules.hart@contoso.com",
              "displayName": "Jules Hart",
              "jobTitle": "Principal Engineer",
              "officeState": "Georgia",
              "officeCountry": "United States",
              "managerEmail": null
            }
            """, "jules.hart@contoso.com");

        LinkedInCandidate Candidate(string handle, string location, string? locationCountry = null) =>
            new($"https://www.linkedin.com/in/{handle}", "Jules Hart", "Principal Engineer at Contoso",
                "Contoso", location, null, LocationCountry: locationCountry);

        // "Tbilisi, Georgia" names the country or the US state; nothing says which, so no auto-match.
        var tbilisiNoEvidence = usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Candidate("jules-hart-tbilisi", "Tbilisi, Georgia")]);
        Assert.Equal("ambiguous", tbilisiNoEvidence.Outcome);
        Assert.Null(tbilisiNoEvidence.CanonicalUrl);
        Assert.True(tbilisiNoEvidence.NeedsProfileVerification);
        Assert.Contains("ambiguous place name", tbilisiNoEvidence.Reason, StringComparison.OrdinalIgnoreCase);

        var tbilisiCountry = usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Candidate("jules-hart-tbilisi-country", "Tbilisi, Georgia", "Georgia")]);
        Assert.Equal("ambiguous", tbilisiCountry.Outcome);
        Assert.Contains("country conflict", tbilisiCountry.Reason, StringComparison.OrdinalIgnoreCase);

        var atlantaWithCountry = usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Candidate("jules-hart-atlanta", "Atlanta, Georgia, United States")]);
        Assert.Equal("matched", atlantaWithCountry.Outcome);

        var atlantaCountryField = usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Candidate("jules-hart-atlanta-field", "Atlanta, Georgia", "United States")]);
        Assert.Equal("matched", atlantaCountryField.Outcome);

        var atlantaCode = usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Candidate("jules-hart-atlanta-code", "Atlanta, GA")]);
        Assert.Equal("matched", atlantaCode.Outcome);

        // A structured state field cannot bypass the check: "Georgia" needs country evidence, "GA" does not.
        LinkedInCandidate Structured(string handle, string state, string? country = null) =>
            new($"https://www.linkedin.com/in/{handle}", "Jules Hart", "Principal Engineer at Contoso",
                "Contoso", "Atlanta", null, LocationState: state, LocationCountry: country);
        var structuredNoCountry = usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Structured("jules-hart-structured", "Georgia")]);
        Assert.Equal("ambiguous", structuredNoCountry.Outcome);
        Assert.Null(structuredNoCountry.CanonicalUrl);
        Assert.Equal("matched", usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Structured("jules-hart-structured-us", "Georgia", "United States")]).Outcome);
        Assert.Equal("matched", usSession.EvaluateCandidates("jules.hart@contoso.com",
            [Structured("jules-hart-structured-code", "GA")]).Outcome);
        var jobStateNoCountry = usSession.EvaluateCandidates("jules.hart@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/jules-hart-job-state", "Jules Hart",
                "Principal Engineer at Contoso", "Contoso", "Atlanta", null, CurrentJobState: "Georgia")
        ]);
        Assert.Equal("ambiguous", jobStateNoCountry.Outcome);

        // Country evidence in the raw location counts even when only the state is structured.
        Assert.Equal("matched", usSession.EvaluateCandidates("jules.hart@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/jules-hart-structured-raw", "Jules Hart",
                "Principal Engineer at Contoso", "Contoso", "Atlanta, Georgia, United States", null,
                LocationState: "Georgia")
        ]).Outcome);
        Assert.Equal("matched", usSession.EvaluateCandidates("jules.hart@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/jules-hart-job-raw", "Jules Hart",
                "Principal Engineer at Contoso", "Contoso", "Atlanta", null,
                CurrentJobLocation: "Atlanta, Georgia, United States", CurrentJobState: "Georgia")
        ]).Outcome);

        using var georgiaSession = OpenSessionForPeople("place-georgia-country", """
            {
              "email": "nika.beridze@contoso.com",
              "displayName": "Nika Beridze",
              "jobTitle": "Principal Engineer",
              "officeState": "Tbilisi",
              "officeCountry": "Georgia",
              "managerEmail": null
            }
            """, "nika.beridze@contoso.com");

        LinkedInCandidate Local(string handle, string location, string? locationCountry = null) =>
            new($"https://www.linkedin.com/in/{handle}", "Nika Beridze", "Principal Engineer at Contoso",
                "Contoso", location, null, LocationCountry: locationCountry);

        // The reverse: a US "Atlanta, Georgia" must not support a Tbilisi-region target either.
        var atlantaNoEvidence = georgiaSession.EvaluateCandidates("nika.beridze@contoso.com",
            [Local("nika-beridze-atlanta", "Atlanta, Georgia")]);
        Assert.Equal("ambiguous", atlantaNoEvidence.Outcome);
        Assert.Null(atlantaNoEvidence.CanonicalUrl);

        var tbilisiAmbiguous = georgiaSession.EvaluateCandidates("nika.beridze@contoso.com",
            [Local("nika-beridze-tbilisi", "Tbilisi, Georgia")]);
        Assert.Equal("ambiguous", tbilisiAmbiguous.Outcome);

        var tbilisiResolved = georgiaSession.EvaluateCandidates("nika.beridze@contoso.com",
            [Local("nika-beridze-tbilisi-country", "Tbilisi, Georgia", "Georgia")]);
        Assert.Equal("matched", tbilisiResolved.Outcome);
    }

    [Fact]
    public void EvaluateCandidates_ignores_trailing_legal_entity_suffixes_but_not_longer_names()
    {
        const string dana = """
            {
              "email": "dana.wells@contoso.com",
              "displayName": "Dana Wells",
              "jobTitle": "Principal Engineer",
              "officeState": "Washington",
              "officeCountry": "United States",
              "managerEmail": null
            }
            """;
        using var session = OpenSessionForPeople("employer-suffix", dana, "dana.wells@contoso.com");

        LinkedInCandidate Candidate(string handle, string? currentEmployer, string headline) =>
            new($"https://www.linkedin.com/in/{handle}", "Dana Wells", headline, currentEmployer, "Seattle, WA", null);

        string[] employers =
        [
            "Contoso Inc", "Contoso Inc.", "Contoso Incorporated", "Contoso Corp", "Contoso Corp.",
            "Contoso Corporation", "Contoso LLC", "Contoso Ltd", "Contoso Ltd.", "Contoso Limited",
            "Contoso GmbH", "Contoso plc", "Contoso Co.", "Contoso Company", "Contoso Co Ltd"
        ];
        foreach (var employer in employers)
        {
            var viaEmployerField = session.EvaluateCandidates("dana.wells@contoso.com",
                [Candidate("dana-wells-field", employer, "Principal Engineer")]);
            Assert.True(viaEmployerField.Outcome == "matched", $"CurrentEmployer '{employer}': {viaEmployerField.Outcome}");

            var viaHeadline = session.EvaluateCandidates("dana.wells@contoso.com",
                [Candidate("dana-wells-headline", null, $"Principal Engineer at {employer}")]);
            Assert.True(viaHeadline.Outcome == "matched", $"Headline '{employer}': {viaHeadline.Outcome}");
        }

        // A suffix does not make a longer, different name acceptable, and past employment still never counts.
        string[] notCorroborating =
        [
            "Contoso Inc High School", "Contoso Corporation Academy", "Contoso Co (former)", "Contoso Ltd (Jan 2018 – Dec 2020)"
        ];
        foreach (var employer in notCorroborating)
        {
            var outcome = session.EvaluateCandidates("dana.wells@contoso.com",
                [Candidate("dana-wells-other", employer, "Principal Engineer")]);
            Assert.True(outcome.Outcome == "ambiguous", $"CurrentEmployer '{employer}': {outcome.Outcome}");
        }

        using var overrideSession = OpenSessionForPeople(
            "employer-suffix-override", dana, "dana.wells@contoso.com", company: "Northwind Inc.");
        var bareName = overrideSession.EvaluateCandidates("dana.wells@contoso.com",
            [Candidate("dana-wells-bare", "Northwind", "Principal Engineer")]);
        Assert.Equal("matched", bareName.Outcome);
        var lookAlike = overrideSession.EvaluateCandidates("dana.wells@contoso.com",
            [Candidate("dana-wells-school", "Northwind High School", "Principal Engineer")]);
        Assert.Equal("ambiguous", lookAlike.Outcome);
    }

    [Fact]
    public void StartPersonRun_resolves_preferred_name_plus_directory_last_name()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["Priya Rao"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        Assert.Empty(started.UnresolvedTargets);
        var target = Assert.Single(started.Targets);
        Assert.Equal("priya@contoso.com", target.Email);
    }

    [Fact]
    public void EvaluateCandidates_narrows_multiple_matches_only_when_others_positively_conflict_on_geography()
    {
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(Local("geo-narrow-ws")), workflow.Status);
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "98000000-0000-4000-8000-000000000005",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                {
                  "email": "marco@contoso.com",
                  "displayName": "Marco Alvarez",
                  "jobTitle": "Service Engineer",
                  "officeState": "Florida",
                  "officeCountry": "USA",
                  "managerEmail": null
                },
                {
                  "email": "dana@contoso.com",
                  "displayName": "Dana Park",
                  "jobTitle": "Program Manager",
                  "officeState": "Washington",
                  "officeCountry": "USA",
                  "managerEmail": "marco@contoso.com"
                },
                {
                  "email": "elena@contoso.com",
                  "displayName": "Elena Cruz",
                  "jobTitle": "Designer",
                  "officeCountry": "United States",
                  "managerEmail": "marco@contoso.com"
                }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("geo-narrow-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["marco@contoso.com", "dana@contoso.com", "elena@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        // 1. Positive conflict elimination via agent-supplied locationState: Florida vs Texas -> unique high-confidence match.
        var narrowedByState = session.EvaluateCandidates("marco@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/marco-fl", "Marco Alvarez",
                "Crisis Manager | TPM", "Contoso", "Greater Tampa Bay Area", "Current: Crisis Manager at Contoso",
                LocationState: "Florida", LocationCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/marco-tx", "Marco Alvarez",
                "Senior Data Center Technician at Contoso", "Contoso", "Grand Prairie, Texas, United States", null)
        ]);
        Assert.Equal("matched", narrowedByState.Outcome);
        Assert.Equal("https://www.linkedin.com/in/marco-fl", narrowedByState.CanonicalUrl);

        // 2. Rival with broad "United States" (unknown state) is NOT positively eliminated -> stays ambiguous.
        var broadRival = session.EvaluateCandidates("marco@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/marco-fl", "Marco Alvarez",
                "Crisis Manager | TPM", "Contoso", "Greater Tampa Bay Area", null,
                LocationState: "Florida", LocationCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/marco-us", "Marco Alvarez",
                "Service Engineer at Contoso", "Contoso", "United States", null)
        ]);
        Assert.Equal("ambiguous", broadRival.Outcome);

        // 3. "Washington DC-Baltimore Area" must NOT falsely match Washington state.
        var dcNotWaState = session.EvaluateCandidates("dana@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/dana-dc", "Dana Park",
                "Contoso", "Contoso", "Washington DC-Baltimore Area", null)
        ]);
        Assert.Equal("ambiguous", dcNotWaState.Outcome);
        Assert.True(dcNotWaState.NeedsProfileVerification);

        // 4. Country narrowing when officeState is absent: US vs Germany -> unique high-confidence match.
        var narrowedByCountry = session.EvaluateCandidates("elena@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/elena-us", "Elena Cruz",
                "Product Designer at Contoso", "Contoso", "Austin, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/elena-de", "Elena Cruz",
                "Product Designer at Contoso", "Contoso", "Munich, Bavaria, Germany", null,
                LocationState: "Bavaria", LocationCountry: "Germany")
        ]);
        Assert.Equal("matched", narrowedByCountry.Outcome);
        Assert.Equal("https://www.linkedin.com/in/elena-us", narrowedByCountry.CanonicalUrl);
    }

    [Fact]
    public void StartPersonRun_quotes_full_name_and_multiword_employers_and_supplies_fallback_search_urls()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();

        var singleWord = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["priya@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        var priya = Assert.Single(singleWord.Targets);
        Assert.Equal("https://www.linkedin.com/search/results/people/?keywords=%22Priyanka%20Rao%22%20Contoso", priya.SearchUrl);
        Assert.Equal(
            [
                "https://www.linkedin.com/search/results/people/?keywords=%22Priya%20Rao%22%20Contoso",
                "https://www.linkedin.com/search/results/people/?keywords=Priyanka%20Rao%20Contoso"
            ],
            priya.FallbackSearchUrls.ToArray());

        var multiWord = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["priya@contoso.com"],
            companyOverride: "Fabrikam Cloud",
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        var priyaMulti = Assert.Single(multiWord.Targets);
        Assert.Equal("https://www.linkedin.com/search/results/people/?keywords=%22Priyanka%20Rao%22%20%22Fabrikam%20Cloud%22",
            priyaMulti.SearchUrl);
        Assert.Contains("https://www.linkedin.com/search/results/people/?keywords=%22Priya%20Rao%22%20%22Fabrikam%20Cloud%22",
            priyaMulti.FallbackSearchUrls);
    }

    [Fact]
    public void EvaluateCandidates_picks_best_match_reports_state_mismatch_honestly_and_breaks_clear_role_ties()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["alex.a@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        // 1. Sole US match with stale/different state + role match succeeds with an honest state-differs note.
        var movedCandidate = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-va", "Alex Smith",
                "Site Reliability Engineer at Contoso", "Contoso", "Centreville, Virginia, United States", null,
                LocationState: "Virginia", LocationCountry: "United States")
        ]);
        Assert.Equal("matched", movedCandidate.Outcome);
        Assert.Contains("state differs", movedCandidate.Reason, StringComparison.OrdinalIgnoreCase);

        // 2. Sole candidate in a conflicting country stays ambiguous and requests profile verification.
        var wrongCountry = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-de", "Alex Smith",
                "Software Engineer at Contoso", "Contoso", "Munich, Bavaria, Germany", null,
                LocationState: "Bavaria", LocationCountry: "Germany")
        ]);
        Assert.Equal("ambiguous", wrongCountry.Outcome);
        Assert.True(wrongCountry.NeedsProfileVerification);

        // 3. Better Texas candidate beats Virginia candidate cleanly.
        var texasBeatsVirginia = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-tx-swe", "Alex Smith",
                "Software Engineer II at Contoso", "Contoso", "Greater Houston", null,
                LocationState: "Texas", LocationCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-va-sre", "Alex Smith",
                "Site Reliability Engineer at Contoso", "Contoso", "Centreville, Virginia, United States", null,
                LocationState: "Virginia", LocationCountry: "United States")
        ]);
        Assert.Equal("matched", texasBeatsVirginia.Outcome);
        Assert.Equal("https://www.linkedin.com/in/alex-tx-swe", texasBeatsVirginia.CanonicalUrl);

        // 4. Same-state tie with clear role dominance (Software Engineer vs Marketing Coordinator) picks best match.
        var roleTieBreaker = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-tx-eng", "Alex Smith",
                "Software Engineer at Contoso", "Contoso", "Austin, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-tx-mkt", "Alex Smith",
                "Marketing Coordinator at Contoso", "Contoso", "Dallas, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States")
        ]);
        Assert.Equal("matched", roleTieBreaker.Outcome);
        Assert.Equal("https://www.linkedin.com/in/alex-tx-eng", roleTieBreaker.CanonicalUrl);

        // Credential suffixes after a comma ("Alex Smith, PhD, PMP") match cleanly without corrupting the surname token.
        var credentialSuffix = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-phd", "Alex Smith, PhD, PMP",
                "Software Engineer at Contoso", "Contoso", "Austin, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States")
        ]);
        Assert.Equal("matched", credentialSuffix.Outcome);
        Assert.Equal("https://www.linkedin.com/in/alex-smith-phd", credentialSuffix.CanonicalUrl);

        // 5. Role-based tie-breaking must NOT fire when locations are broad/unknown (Unknown or CountryWithUnknownState).
        var broadLocationTie = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-us-eng", "Alex Smith",
                "Software Engineer at Contoso", "Contoso", "United States", null),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-us-trunc", "Alex Smith",
                "Contoso", "Contoso", "United States", null)
        ]);
        Assert.Equal("ambiguous", broadLocationTie.Outcome);

        var unknownLocationTie = session.EvaluateCandidates("alex.a@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-unk-eng", "Alex Smith",
                "Software Engineer at Contoso", "Contoso", null, null),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-unk-trunc", "Alex Smith",
                "Contoso", "Contoso", null, null)
        ]);
        Assert.Equal("ambiguous", unknownLocationTie.Outcome);

        // 6. Conflicting second middle token ("Alex James Robert Smith" vs "Alex James William Smith") must NOT match,
        // while matching middle initial ("Alex James R. Smith") DOES match.
        using var multiMidWf = ApplicationWorkflow.CreateFileBacked();
        Assert.True(multiMidWf.OpenWorkspace(Local("multi-mid-ws")), multiMidWf.Status);
        var mmImport = multiMidWf.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "98000000-0000-4000-8000-000000000019",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                {
                  "email": "ajr@contoso.com",
                  "displayName": "Alex James Robert Smith",
                  "jobTitle": "Software Engineer",
                  "officeState": "Texas",
                  "officeCountry": "USA",
                  "managerEmail": null
                }
              ]
            }
            """);
        Assert.True(multiMidWf.ApplyImport(mmImport.Id), multiMidWf.Status);
        var mmSync = Local("multi-mid-sync");
        Assert.True(multiMidWf.ConfigureSynchronizationFolder(mmSync), multiMidWf.Status);
        Assert.True(multiMidWf.SyncNow(), multiMidWf.Status);
        var mmStarted = LinkedInLookupSession.StartPersonRun(mmSync, ["ajr@contoso.com"], stateRoot: StateRoot, importsRoot: ImportsRoot, timeProvider: clock);
        using var mmSession = LinkedInLookupSession.Open(mmStarted.RunPath, clock);

        Assert.Equal("no-match", mmSession.EvaluateCandidates("ajr@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-james-william", "Alex James William Smith",
                "Software Engineer at Contoso", "Contoso", "Austin, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States")
        ]).Outcome);
        Assert.Equal("matched", mmSession.EvaluateCandidates("ajr@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-james-r", "Alex James R. Smith",
                "Software Engineer at Contoso", "Contoso", "Austin, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States")
        ]).Outcome);
    }

    [Fact]
    public void EvaluateCandidates_matches_parenthetical_candidate_aliases_and_uses_workspace_mutuals_and_current_job_location()
    {
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(Local("signals-ws")), workflow.Status);
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "98000000-0000-4000-8000-000000000006",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                {
                  "email": "morgan@contoso.com",
                  "displayName": "Morgan Patel",
                  "jobTitle": "VP Engineering",
                  "officeState": "Washington",
                  "officeCountry": "USA",
                  "managerEmail": null
                },
                {
                  "email": "jordan@contoso.com",
                  "displayName": "Jordan Lee",
                  "jobTitle": "Principal Engineer",
                  "officeState": "Washington",
                  "officeCountry": "USA",
                  "managerEmail": "morgan@contoso.com"
                },
                {
                  "email": "meilin@contoso.com",
                  "displayName": "Grace Lin",
                  "jobTitle": "Software Engineer II",
                  "officeState": "Washington",
                  "officeCountry": "USA",
                  "managerEmail": "morgan@contoso.com"
                },
                {
                  "email": "kavitarao@contoso.com",
                  "displayName": "Kavita Rao",
                  "jobTitle": "Software Engineer",
                  "officeState": "Washington",
                  "officeCountry": "USA",
                  "managerEmail": "morgan@contoso.com"
                },
                {
                  "email": "alex.tx@contoso.com",
                  "displayName": "Alex Smith",
                  "jobTitle": "Software Engineer",
                  "officeState": "Texas",
                  "officeCountry": "USA",
                  "managerEmail": "morgan@contoso.com"
                },
                {
                  "email": "mateo@contoso.com",
                  "displayName": "Mateo Vargas",
                  "jobTitle": "Senior Software Engineer",
                  "officeState": "Washington",
                  "officeCountry": "USA",
                  "managerEmail": "morgan@contoso.com"
                },
                {
                  "email": "daniel.ok@contoso.com",
                  "displayName": "Daniel Okafor",
                  "jobTitle": "Software Engineer II",
                  "officeState": "Washington",
                  "officeCountry": "USA",
                  "managerEmail": "morgan@contoso.com"
                }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("signals-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["meilin@contoso.com", "kavitarao@contoso.com", "alex.tx@contoso.com", "mateo@contoso.com", "daniel.ok@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);
        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        // 1. Parenthetical alias on LinkedIn candidate ("Mei (Grace) Lin") matches "Grace Lin".
        var grace = session.EvaluateCandidates("meilin@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/mei-grace-lin", "Mei (Grace) Lin",
                "Software Engineer at Contoso", "Contoso", "Redmond, Washington, United States", null,
                LocationState: "Washington", LocationCountry: "United States")
        ]);
        Assert.Equal("matched", grace.Outcome);
        Assert.Equal("https://www.linkedin.com/in/mei-grace-lin", grace.CanonicalUrl);

        // 2a. Search cards for Kavita: header says "Canada", but she has 2 Workspace mutuals while India rivals have 0 ->
        // triggers selective profile verification pointing at her exact URL.
        var kavitaSearchPass = session.EvaluateCandidates("kavitarao@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/kavita-rao-dev", "Kavita Rao",
                "Software Engineer @ Contoso | CS'25", "Contoso", "Canada", null,
                LocationCountry: "Canada", MutualConnections: ["Jordan Lee", "Morgan Patel"], MutualConnectionCount: 7),
            new LinkedInCandidate("https://www.linkedin.com/in/kavita-in-1", "Kavita Rao",
                "Software Engineer 2 at Contoso", "Contoso", "Hyderabad, Telangana, India", null,
                LocationState: "Telangana", LocationCountry: "India"),
            new LinkedInCandidate("https://www.linkedin.com/in/kavita-in-2", "Kavita Rao",
                "SWE@Contoso", "Contoso", "Bengaluru, Karnataka, India", null,
                LocationState: "Karnataka", LocationCountry: "India")
        ]);
        Assert.Equal("ambiguous", kavitaSearchPass.Outcome);
        Assert.True(kavitaSearchPass.NeedsProfileVerification);
        Assert.Equal(["https://www.linkedin.com/in/kavita-rao-dev"], kavitaSearchPass.VerificationUrls!.ToArray());

        // 2b. After opening /in/kavita-rao-dev, current-job location is Redmond, Washington, United States -> matched without duplicated reason note!
        var kavitaProfilePass = session.EvaluateCandidates("kavitarao@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/kavita-rao-dev", "Kavita Rao",
                "Software Engineer @ Contoso | CS'25", "Contoso", "Canada", null,
                LocationCountry: "Canada", MutualConnections: ["Jordan Lee", "Morgan Patel"], MutualConnectionCount: 7,
                CurrentJobLocation: "Redmond, Washington, United States · On-site",
                CurrentJobState: "Washington", CurrentJobCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/kavita-in-1", "Kavita Rao",
                "Software Engineer 2 at Contoso", "Contoso", "Hyderabad, Telangana, India", null,
                LocationState: "Telangana", LocationCountry: "India"),
            new LinkedInCandidate("https://www.linkedin.com/in/kavita-in-2", "Kavita Rao",
                "SWE@Contoso", "Contoso", "Bengaluru, Karnataka, India", null,
                LocationState: "Karnataka", LocationCountry: "India")
        ]);
        Assert.Equal("matched", kavitaProfilePass.Outcome);
        Assert.Equal("https://www.linkedin.com/in/kavita-rao-dev", kavitaProfilePass.CanonicalUrl);
        Assert.Contains("mutual", kavitaProfilePass.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("current-job location, current-job location", kavitaProfilePass.Reason, StringComparison.OrdinalIgnoreCase);

        // 3. Same-state equal-role tie broken cleanly when only one candidate has Workspace colleague mutuals.
        var mutualTieBreaker = session.EvaluateCandidates("alex.tx@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/alex-tx-mutual", "Alex Smith",
                "Software Engineer at Contoso", "Contoso", "Austin, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States",
                MutualConnections: ["Morgan Patel"], MutualConnectionCount: 3),
            new LinkedInCandidate("https://www.linkedin.com/in/alex-tx-none", "Alex Smith",
                "Senior Software Engineer at Contoso", "Contoso", "Dallas, Texas, United States", null,
                LocationState: "Texas", LocationCountry: "United States")
        ]);
        Assert.Equal("matched", mutualTieBreaker.Outcome);
        Assert.Equal("https://www.linkedin.com/in/alex-tx-mutual", mutualTieBreaker.CanonicalUrl);

        // 4. Two-surname LinkedIn name ("Mateo Vargas Silva") matches directory "Mateo Vargas" and beats out-of-country rival.
        var twoSurname = session.EvaluateCandidates("mateo@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/mateo-vargas-silva", "Mateo Vargas Silva",
                "Sr. Software Engineer at Contoso", "Contoso", "Redmond, Washington, United States", null,
                LocationState: "Washington", LocationCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/mateo-vargas-es", "Matéo Vargas",
                "Engineer at Contoso", "Contoso", "Madrid, Spain", null,
                LocationCountry: "Spain")
        ]);
        Assert.Equal("matched", twoSurname.Outcome);
        Assert.Equal("https://www.linkedin.com/in/mateo-vargas-silva", twoSurname.CanonicalUrl);

        // 5. Alternate first-name spelling sharing initial + exact surname + employer + state surfaces as ambiguous (never auto-matched),
        // while out-of-state surname matches are not surfaced as noise.
        var surnameFallback = session.EvaluateCandidates("daniel.ok@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/danyel-okafor", "Danyel Isaac Okafor",
                "Software Engineer at Contoso", "Contoso", "Bellevue, Washington, United States", null,
                LocationState: "Washington", LocationCountry: "United States"),
            new LinkedInCandidate("https://www.linkedin.com/in/darius-okafor-ca", "Darius Okafor",
                "Software Engineer at Contoso", "Contoso", "San Francisco, California, United States", null,
                LocationState: "California", LocationCountry: "United States")
        ]);
        Assert.Equal("ambiguous", surnameFallback.Outcome);
        Assert.False(surnameFallback.NeedsProfileVerification);
        var fallbackOption = Assert.Single(surnameFallback.Candidates);
        Assert.Equal("https://www.linkedin.com/in/danyel-okafor", fallbackOption.CanonicalUrl);
    }

    [Fact]
    public void Pacing_enforces_four_to_ten_second_delay_and_hard_stop_halts_navigations_while_publishing_verified_matches()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["priya@contoso.com", "v-sam@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        using var session = LinkedInLookupSession.Open(started.RunPath, clock);

        var first = session.PrepareNextNavigation();
        Assert.True(first.Allowed);
        Assert.Equal(0, first.WaitMilliseconds);
        Assert.Equal("priya@contoso.com", first.Target!.Email);

        session.RecordNavigation();
        var matched = session.EvaluateCandidates("priya@contoso.com",
        [
            new LinkedInCandidate("https://www.linkedin.com/in/priya-rao", "Priya Rao", "Principal PM Manager at Contoso", "Contoso", "Seattle, WA", null)
        ]);
        Assert.Equal("matched", matched.Outcome);

        var tooEarly = session.PrepareNextNavigation();
        Assert.False(tooEarly.Allowed);
        Assert.False(tooEarly.Stopped);
        Assert.InRange(tooEarly.WaitMilliseconds, 4_000, 10_000);
        Assert.Equal(clock.GetUtcNow().AddMilliseconds(tooEarly.WaitMilliseconds), tooEarly.NextAllowedAt);

        clock.Advance(TimeSpan.FromMilliseconds(tooEarly.WaitMilliseconds - 1));
        Assert.False(session.PrepareNextNavigation().Allowed);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var second = session.PrepareNextNavigation();
        Assert.True(second.Allowed);
        Assert.Equal(0, second.WaitMilliseconds);
        Assert.Equal("v-sam@contoso.com", second.Target!.Email);

        // Any /checkpoint or /signup path and "Verify your identity" text trigger hard stop.
        Assert.NotNull(LinkedInHardStopDetector.Detect("https://www.linkedin.com/checkpoint/", "Verify your identity", null));
        Assert.NotNull(LinkedInHardStopDetector.Detect("https://www.linkedin.com/checkpoint/verify", "Continue", null));
        Assert.NotNull(LinkedInHardStopDetector.Detect("https://www.linkedin.com/signup/cold-join", "Join LinkedIn", null));
        Assert.NotNull(LinkedInHardStopDetector.Detect("https://www.linkedin.com/feed/", "Please verify your identity to continue", null));

        session.RecordNavigation();
        var stopCheck = session.CheckPageForHardStop(
            "https://www.linkedin.com/checkpoint/challenge/AgE123",
            "Let's do a quick security check",
            httpStatusCode: null);
        Assert.True(stopCheck.Stopped);
        Assert.False(string.IsNullOrWhiteSpace(stopCheck.Reason));

        // Subsequent navigations remain halted with no automatic retry.
        clock.Advance(TimeSpan.FromSeconds(30));
        var halted = session.PrepareNextNavigation();
        Assert.False(halted.Allowed);
        Assert.True(halted.Stopped);
        Assert.Equal(stopCheck.Reason, halted.StopReason);

        // Partial publication still publishes priya@contoso.com's verified match.
        var published = session.Publish();
        Assert.NotNull(published.ImportPath);
        Assert.True(File.Exists(published.ImportPath));

        // Same session instance must reject mutations and re-publication once sealed.
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Throws<InvalidOperationException>(() => session.ConfirmSelection("priya@contoso.com", "https://www.linkedin.com/in/other-handle"));
        Assert.Throws<InvalidOperationException>(() => session.Publish());
        Assert.Equal(1, published.MatchedCount);
        Assert.Equal("stopped-on-challenge", published.CompletionReason);
        Assert.Equal(stopCheck.Reason, published.StopReason);
        Assert.Single(published.Matches);
        Assert.Equal("https://www.linkedin.com/in/priya-rao", published.Matches[0].LinkedInProfileUrl);
    }

    private const string CaseyAccount = "https://www.linkedin.com/in/casey-rivera-1a2b/";
    private const string DakotaAccount = "https://www.linkedin.com/in/dakota-lopez-3c4d/";

    private readonly TimerObservingTimeProvider timers;

    public LinkedInLookupTests() => timers = new TimerObservingTimeProvider(clock);

    // Signals each time a wait arms a delay timer so a test never races the waiting task.
    private sealed class TimerObservingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private readonly SemaphoreSlim armed = new(0);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            armed.Release();
            return timer;
        }

        public Task WaitForArmedTimerAsync(CancellationToken cancellationToken) => armed.WaitAsync(cancellationToken);
    }

    private LinkedInLookupSession OpenPacingRun(string syncFolder, string target)
    {
        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: [target],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: timers);
        return LinkedInLookupSession.Open(started.RunPath, timers);
    }

    [Fact]
    public void Runs_of_the_same_signed_in_account_share_one_next_allowed_time_after_either_records_a_navigation()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var first = OpenPacingRun(syncFolder, "priya@contoso.com");
        using var second = OpenPacingRun(syncFolder, "v-sam@contoso.com");

        var firstRecorded = first.RecordNavigation(CaseyAccount);
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.True(first.PrepareNextNavigation().Allowed);

        // The identity may be written as a profile URL or a bare handle for the same account.
        var secondRecorded = second.RecordNavigation("Casey-Rivera-1A2B");
        Assert.True(secondRecorded > firstRecorded);
        clock.Advance(TimeSpan.FromSeconds(11));
        var firstRecordedAgain = first.RecordNavigation();

        var secondView = second.PrepareNextNavigation();
        var firstView = first.PrepareNextNavigation();
        Assert.False(secondView.Allowed);
        Assert.False(firstView.Allowed);
        Assert.Equal(firstRecordedAgain, secondView.NextAllowedAt);
        Assert.Equal(firstRecordedAgain, firstView.NextAllowedAt);

        clock.Advance(firstRecordedAgain - clock.GetUtcNow());
        Assert.True(second.PrepareNextNavigation().Allowed);
    }

    [Fact]
    public void Runs_of_different_signed_in_accounts_do_not_delay_each_other()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var caseyRun = OpenPacingRun(syncFolder, "priya@contoso.com");
        using var dakotaRun = OpenPacingRun(syncFolder, "v-sam@contoso.com");

        dakotaRun.RecordNavigation(DakotaAccount);
        clock.Advance(TimeSpan.FromSeconds(11));
        caseyRun.RecordNavigation(CaseyAccount);

        var dakotaView = dakotaRun.PrepareNextNavigation();
        Assert.True(dakotaView.Allowed);
        Assert.Equal(0, dakotaView.WaitMilliseconds);
        Assert.False(caseyRun.PrepareNextNavigation().Allowed);
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("empty")]
    [InlineData("stale")]
    [InlineData("far-future")]
    [InlineData("missing")]
    public void An_unreadable_stale_or_far_future_shared_timestamp_file_does_not_block_lookup(string condition)
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var writer = OpenPacingRun(syncFolder, "priya@contoso.com");
        using var reader = OpenPacingRun(syncFolder, "v-sam@contoso.com");
        writer.RecordNavigation(CaseyAccount);
        reader.RecordNavigation(CaseyAccount);
        clock.Advance(TimeSpan.FromSeconds(11));
        var sharedFile = Assert.Single(Directory.GetFiles(Path.Combine(StateRoot, "pacing")));
        File.WriteAllText(sharedFile, condition switch
        {
            "corrupt" => "{ not json",
            "empty" => "",
            "stale" => $$"""{ "nextAllowedAt": "{{clock.GetUtcNow().AddDays(-3):O}}" }""",
            "far-future" => $$"""{ "nextAllowedAt": "{{clock.GetUtcNow().AddYears(50):O}}" }""",
            _ => "{}"
        });
        if (condition == "missing") File.Delete(sharedFile);

        var view = reader.PrepareNextNavigation();
        Assert.True(view.Allowed);
        Assert.Equal(0, view.WaitMilliseconds);

        // The next recorded navigation repairs the file and paces the other run again.
        var repaired = reader.RecordNavigation();
        Assert.Equal(repaired, writer.PrepareNextNavigation().NextAllowedAt);
    }

    [Theory]
    [InlineData("https://www.linkedin.com/in/casey-rivera-1a2b/", "Casey-Rivera-1A2B")]
    [InlineData("/in/casey-rivera-1a2b", "linkedin.com/in/casey-rivera-1a2b/?trk=nav")]
    public void Account_identities_naming_the_same_profile_handle_share_pacing(string identityA, string identityB)
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var first = OpenPacingRun(syncFolder, "priya@contoso.com");
        using var second = OpenPacingRun(syncFolder, "v-sam@contoso.com");

        first.RecordNavigation(identityA);
        clock.Advance(TimeSpan.FromSeconds(11));
        var secondRecorded = second.RecordNavigation(identityB);

        Assert.Equal(secondRecorded, first.PrepareNextNavigation().NextAllowedAt);
    }

    [Fact]
    public void A_run_cannot_switch_to_a_different_signed_in_account()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var run = OpenPacingRun(syncFolder, "priya@contoso.com");

        run.RecordNavigation(CaseyAccount);
        clock.Advance(TimeSpan.FromSeconds(11));

        Assert.Throws<InvalidOperationException>(() => run.RecordNavigation(DakotaAccount));
    }

    private async Task<NextNavigationResult> FireTimersUntilCompleted(Task<NextNavigationResult> waiting)
    {
        for (var step = 0; step < 20; step++)
        {
            using var stopListening = new CancellationTokenSource();
            var armed = timers.WaitForArmedTimerAsync(stopListening.Token);
            await Task.WhenAny(waiting, armed);
            stopListening.Cancel();
            if (waiting.IsCompleted) return await waiting;
            clock.Advance(TimeSpan.FromSeconds(11));
        }
        Assert.Fail("The wait kept re-arming its timer and never finished.");
        return await waiting;
    }

    [Fact]
    public async Task Waiting_for_the_next_navigation_repeats_after_an_early_wake_until_navigation_is_allowed()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var waiter = OpenPacingRun(syncFolder, "priya@contoso.com");
        using var other = OpenPacingRun(syncFolder, "v-sam@contoso.com");
        waiter.RecordNavigation(CaseyAccount);
        var firstDeadline = other.RecordNavigation(CaseyAccount);
        var started = clock.GetUtcNow();
        Assert.Equal(firstDeadline, waiter.PrepareNextNavigation().NextAllowedAt);

        var waiting = waiter.WaitForNextNavigationAsync();
        await timers.WaitForArmedTimerAsync(CancellationToken.None);

        // Another run of the same account navigates just before the wait would end.
        clock.Advance(firstDeadline - started - TimeSpan.FromSeconds(1));
        var laterDeadline = other.RecordNavigation();
        Assert.True(laterDeadline > firstDeadline);
        clock.Advance(TimeSpan.FromSeconds(1));

        var result = await FireTimersUntilCompleted(waiting);

        Assert.True(result.Allowed);
        Assert.True(clock.GetUtcNow() >= laterDeadline);
        Assert.Equal("priya@contoso.com", result.Target!.Email);
    }

    [Fact]
    public async Task Waiting_for_the_next_navigation_ends_when_the_run_stops()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var run = OpenPacingRun(syncFolder, "priya@contoso.com");
        run.RecordNavigation(CaseyAccount);

        var waiting = run.WaitForNextNavigationAsync();
        run.RecordHardStop("Test security checkpoint");
        var result = await FireTimersUntilCompleted(waiting);

        Assert.True(result.Stopped);
        Assert.False(result.Allowed);
    }

    [Fact]
    public async Task Waiting_for_the_next_navigation_ends_when_no_target_remains()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        using var run = OpenPacingRun(syncFolder, "v-sam@contoso.com");
        run.RecordNavigation(CaseyAccount);

        var waiting = run.WaitForNextNavigationAsync();
        run.DeclinePerson("v-sam@contoso.com");
        var result = await FireTimersUntilCompleted(waiting);

        Assert.False(result.Allowed);
        Assert.False(result.Stopped);
        Assert.Null(result.Target);
    }

    [Theory]
    [InlineData("https://www.linkedin.com/login?session_redirect=%2Fsearch", "Sign in to LinkedIn", null)]
    [InlineData("https://www.linkedin.com/authwall", "Sign in to view", null)]
    [InlineData("https://www.linkedin.com/search/results/people/", "You've reached the commercial use limit on search", null)]
    [InlineData("https://www.linkedin.com/search/results/people/", "Please complete this CAPTCHA to continue", null)]
    [InlineData("https://www.linkedin.com/search/results/people/", "OK", 429)]
    [InlineData("https://www.linkedin.com/search/results/people/", "OK", 999)]
    public void HardStopDetector_detects_authwalls_challenges_limits_and_rate_status_codes(
        string url, string text, int? statusCode)
    {
        var reason = LinkedInHardStopDetector.Detect(url, text, statusCode);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void ConfirmSelection_Decline_and_Publish_produces_v1_import_preserving_notes_photos_and_other_fields()
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var workspaceDir = Local("e2e-workspace");
        var syncFolder = Local("e2e-sync");
        Directory.CreateDirectory(root);
        var photoFile = Local("priya.png");
        File.WriteAllBytes(photoFile, png);

        using (var setup = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(setup.OpenWorkspace(workspaceDir), setup.Status);
            var import = setup.PreviewImport("""
                {
                  "schemaVersion": 1,
                  "batchId": "98000000-0000-4000-8000-000000000003",
                  "observedAt": "2026-12-01T17:00:00Z",
                  "people": [
                    {
                      "email": "manager@contoso.com",
                      "displayName": "Morgan Manager",
                      "linkedInProfileUrl": "https://www.linkedin.com/in/morgan-manager",
                      "managerEmail": null
                    },
                    {
                      "email": "priya@contoso.com",
                      "displayName": "Priyanka Rao (Cloud)",
                      "preferredName": "Priya",
                      "jobTitle": "Principal PM Manager",
                      "department": "Cloud AI",
                      "officeState": "Washington",
                      "officeCountry": "United States",
                      "managerEmail": "manager@contoso.com",
                      "isFavorite": true
                    },
                    {
                      "email": "alex.a@contoso.com",
                      "displayName": "Alex Smith",
                      "jobTitle": "Software Engineer",
                      "officeState": "Texas",
                      "managerEmail": "manager@contoso.com"
                    },
                    {
                      "email": "jordan@contoso.com",
                      "displayName": "Jordan Former",
                      "managerEmail": "manager@contoso.com",
                      "archived": true
                    }
                  ]
                }
                """);
            Assert.True(setup.ApplyImport(import.Id), setup.Status);
            Assert.True(setup.EditPhoto("priya@contoso.com", photoFile), setup.Status);
            Assert.NotNull(setup.CreatePersonNote("priya@contoso.com", "Private", "Keep this private note"));
            Assert.NotNull(setup.CreateTeamNote("manager@contoso.com", "Team", "Keep this team note"));
            Assert.True(setup.BeginProfileEdit("manager@contoso.com"), setup.Status);
            Assert.True(setup.StageProfileTeamName("Private Platform Team"), setup.Status);
            Assert.True(setup.SaveProfileEdit(), setup.Status);
            Assert.True(setup.ConfigureSynchronizationFolder(syncFolder), setup.Status);
            Assert.True(setup.SyncNow(), setup.Status);
        }

        var started = LinkedInLookupSession.StartPersonRun(
            syncPath: syncFolder,
            targets: ["priya@contoso.com", "alex.a@contoso.com", "jordan@contoso.com"],
            stateRoot: StateRoot,
            importsRoot: ImportsRoot,
            timeProvider: clock);

        PublishResult published;
        using (var session = LinkedInLookupSession.Open(started.RunPath, clock))
        {
            Assert.Equal("matched", session.EvaluateCandidates("priya@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/priya-rao", "Priya Rao", "Principal PM Manager at Contoso", "Contoso", "Seattle, WA", null)
            ]).Outcome);

            Assert.Equal("ambiguous", session.EvaluateCandidates("alex.a@contoso.com",
            [
                new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-1", "Alex Smith", "Software Engineer at Contoso", "Contoso", "Austin, TX", null),
                new LinkedInCandidate("https://www.linkedin.com/in/alex-smith-2", "Alex Smith", "Software Engineer at Contoso", "Contoso", "Dallas, TX", null)
            ]).Outcome);

            // Manual confirmation rejects non-/in/ URLs and duplicate URL collisions.
            Assert.Throws<FormatException>(() => session.ConfirmSelection("alex.a@contoso.com", "https://www.linkedin.com/sales/lead/123"));
            Assert.Throws<InvalidOperationException>(() => session.ConfirmSelection("alex.a@contoso.com", "https://www.linkedin.com/in/morgan-manager"));
            Assert.Throws<InvalidOperationException>(() => session.ConfirmSelection("alex.a@contoso.com", "https://www.linkedin.com/in/PRIYA-RAO/"));

            var confirmed = session.ConfirmSelection("alex.a@contoso.com", "https://uk.linkedin.com/in/Alex-Smith-2/?trk=inline");
            Assert.Equal("https://www.linkedin.com/in/alex-smith-2", confirmed.LinkedInProfileUrl);

            session.DeclinePerson("jordan@contoso.com");
            published = session.Publish();
        }

        Assert.NotNull(published.ImportPath);
        Assert.Equal(2, published.MatchedCount);
        Assert.Equal(1, published.DeclinedCount);
        Assert.Equal("complete", published.CompletionReason);

        using (var doc = JsonDocument.Parse(File.ReadAllText(published.ImportPath!)))
        {
            var rootEl = doc.RootElement;
            Assert.Equal(1, rootEl.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(published.BatchId.ToString("D"), rootEl.GetProperty("batchId").GetString());
            Assert.Equal("2026-12-16T18:00:00Z", rootEl.GetProperty("observedAt").GetString());
            Assert.Equal("org-explorer-find-linkedin-person", rootEl.GetProperty("producer").GetString());
            var people = rootEl.GetProperty("people").EnumerateArray().ToArray();
            Assert.Equal(2, people.Length);
            foreach (var entry in people)
            {
                var props = entry.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(["email", "linkedInProfileUrl"], props);
            }
        }

        // Apply the published updates.json to the real Workspace and verify all other fields & private context stay intact.
        using (var targetApp = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(targetApp.OpenWorkspace(workspaceDir, WorkspaceOpenMode.ExistingOnly), targetApp.Status);
            var preview = targetApp.PreviewImportFile(published.ImportPath!);
            Assert.True(preview.CanApply, string.Join("; ", preview.Errors));
            Assert.True(targetApp.ApplyImport(preview.Id), targetApp.Status);

            var priya = targetApp.GetRelationships("priya@contoso.com")!.Person;
            Assert.Equal("https://www.linkedin.com/in/priya-rao", priya.LinkedInProfileUrl);
            Assert.Equal("Priya", priya.PreferredName);
            Assert.Equal("Principal PM Manager", priya.JobTitle);
            Assert.True(priya.IsFavorite);
            Assert.Equal(png, targetApp.GetPhoto("priya@contoso.com")!.Bytes.ToArray());
            Assert.Equal("Keep this private note", Assert.Single(targetApp.GetPersonNotes("priya@contoso.com")).Markdown);

            var manager = targetApp.GetRelationships("manager@contoso.com")!.Person;
            Assert.Equal("Private Platform Team", manager.TeamName);
            Assert.Equal("Keep this team note", Assert.Single(targetApp.GetTeamNotes("manager@contoso.com")).Markdown);

            var alex = targetApp.GetRelationships("alex.a@contoso.com")!.Person;
            Assert.Equal("https://www.linkedin.com/in/alex-smith-2", alex.LinkedInProfileUrl);
            Assert.Null(targetApp.GetRelationships("jordan@contoso.com")!.Person.LinkedInProfileUrl);
        }
    }

    [Fact]
    public async Task Cli_end_to_end_starts_person_run_evaluates_confirms_declines_and_publishes_validated_updates_json()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();

        var start = await RunCli("start-person", "--sync", syncFolder,
            "--target", "Priya", "--target", "alex.a@contoso.com", "--target", "Jordan Former",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(start.ExitCode == 0, start.Error);
        using var startDoc = JsonDocument.Parse(start.Output);
        var runPath = startDoc.RootElement.GetProperty("runPath").GetString()!;

        var next = await RunCli("next", runPath);
        Assert.True(next.ExitCode == 0, next.Error);
        using (var nextDoc = JsonDocument.Parse(next.Output))
        {
            Assert.True(nextDoc.RootElement.GetProperty("allowed").GetBoolean());
            Assert.Equal("priya@contoso.com", nextDoc.RootElement.GetProperty("target").GetProperty("email").GetString());
        }

        var recorded = await RunCli("record-navigation", runPath);
        Assert.True(recorded.ExitCode == 0, recorded.Error);

        var okPage = await RunCli("check-page", runPath,
            "--url", "https://www.linkedin.com/search/results/people/?keywords=Priya+Rao",
            "--text", "Priya Rao Principal PM Manager at Contoso");
        Assert.True(okPage.ExitCode == 0, okPage.Error);
        Assert.False(JsonDocument.Parse(okPage.Output).RootElement.GetProperty("stopped").GetBoolean());

        var candidatesFile = Local("priya-candidates.json");
        File.WriteAllText(candidatesFile, """
            [
              {
                "url": "https://uk.linkedin.com/in/Priya-Rao/?miniProfileUrn=1",
                "name": "Priya Rao",
                "headline": "Principal PM Manager at Contoso",
                "currentEmployer": "Contoso",
                "location": "Greater Seattle Area"
              }
            ]
            """);
        var eval = await RunCli("evaluate", runPath, "priya@contoso.com", candidatesFile);
        Assert.True(eval.ExitCode == 0, eval.Error);
        using (var evalDoc = JsonDocument.Parse(eval.Output))
        {
            Assert.Equal("matched", evalDoc.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("https://www.linkedin.com/in/priya-rao", evalDoc.RootElement.GetProperty("canonicalUrl").GetString());
        }

        var confirm = await RunCli("confirm", runPath, "alex.a@contoso.com", "https://www.linkedin.com/in/Alex-Smith-2/?trk=abc");
        Assert.True(confirm.ExitCode == 0, confirm.Error);
        Assert.Equal("https://www.linkedin.com/in/alex-smith-2",
            JsonDocument.Parse(confirm.Output).RootElement.GetProperty("linkedInProfileUrl").GetString());

        var decline = await RunCli("decline", runPath, "jordan@contoso.com");
        Assert.True(decline.ExitCode == 0, decline.Error);

        var publish = await RunCli("publish", runPath);
        Assert.True(publish.ExitCode == 0, publish.Error);
        using var pubDoc = JsonDocument.Parse(publish.Output);
        var importPath = pubDoc.RootElement.GetProperty("importPath").GetString();
        Assert.NotNull(importPath);
        Assert.True(File.Exists(importPath));
        Assert.Equal(2, pubDoc.RootElement.GetProperty("matchedCount").GetInt32());
        Assert.Equal(1, pubDoc.RootElement.GetProperty("declinedCount").GetInt32());
        Assert.Equal("complete", pubDoc.RootElement.GetProperty("completionReason").GetString());
    }

    [Fact]
    public async Task Cli_reports_json_error_on_bad_arguments_and_halts_on_rate_limit_check()
    {
        var invalid = await RunCli();
        Assert.Equal(1, invalid.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(JsonDocument.Parse(invalid.Error).RootElement.GetProperty("error").GetString()));

        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        var start = await RunCli("start-person", "--sync", syncFolder, "--target", "priya@contoso.com",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(start.ExitCode == 0, start.Error);
        var runPath = JsonDocument.Parse(start.Output).RootElement.GetProperty("runPath").GetString()!;

        var stop = await RunCli("check-page", runPath,
            "--url", "https://www.linkedin.com/search/results/people/",
            "--status", "429");
        Assert.True(stop.ExitCode == 0, stop.Error);
        Assert.True(JsonDocument.Parse(stop.Output).RootElement.GetProperty("stopped").GetBoolean());

        var halted = await RunCli("next", runPath);
        Assert.True(halted.ExitCode == 0, halted.Error);
        using var haltedDoc = JsonDocument.Parse(halted.Output);
        Assert.False(haltedDoc.RootElement.GetProperty("allowed").GetBoolean());
        Assert.True(haltedDoc.RootElement.GetProperty("stopped").GetBoolean());
    }

    [Fact]
    public async Task Cli_abandon_discards_the_run_without_recording_outcomes()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        var start = await RunCli("start-person", "--sync", syncFolder, "--target", "priya@contoso.com",
            "--state-root", StateRoot, "--imports-root", ImportsRoot);
        Assert.True(start.ExitCode == 0, start.Error);
        var runPath = JsonDocument.Parse(start.Output).RootElement.GetProperty("runPath").GetString()!;
        Assert.True((await RunCli("decline", runPath, "priya@contoso.com")).ExitCode == 0);

        var abandon = await RunCli("abandon", runPath);
        Assert.True(abandon.ExitCode == 0, abandon.Error);
        Assert.True(JsonDocument.Parse(abandon.Output).RootElement.GetProperty("abandoned").GetBoolean());
        Assert.False(Directory.Exists(runPath));
        Assert.False(Directory.Exists(Path.Combine(StateRoot, "ledgers")) &&
            Directory.EnumerateFiles(Path.Combine(StateRoot, "ledgers"), "*.json").Any());

        var reopened = await RunCli("next", runPath);
        Assert.Equal(1, reopened.ExitCode);
    }

    [Fact]
    public async Task Cli_record_navigation_binds_the_signed_in_account_and_next_wait_honours_the_shared_time()
    {
        var (syncFolder, _, _) = CreateFictitiousSnapshot();
        async Task<string> StartRun(string target)
        {
            var start = await RunCli("start-person", "--sync", syncFolder, "--target", target,
                "--state-root", StateRoot, "--imports-root", ImportsRoot);
            Assert.True(start.ExitCode == 0, start.Error);
            return JsonDocument.Parse(start.Output).RootElement.GetProperty("runPath").GetString()!;
        }
        var firstRun = await StartRun("priya@contoso.com");
        var secondRun = await StartRun("v-sam@contoso.com");

        var first = await RunCli("record-navigation", firstRun, "--account", CaseyAccount);
        Assert.True(first.ExitCode == 0, first.Error);
        var second = await RunCli("record-navigation", secondRun, "--account", CaseyAccount);
        Assert.True(second.ExitCode == 0, second.Error);
        var sharedUntil = JsonDocument.Parse(second.Output).RootElement.GetProperty("nextAllowedAt").GetDateTimeOffset();
        Assert.True(sharedUntil >= JsonDocument.Parse(first.Output).RootElement.GetProperty("nextAllowedAt").GetDateTimeOffset());

        var waited = await RunCli("next", firstRun, "--wait");
        Assert.True(waited.ExitCode == 0, waited.Error);
        using (var waitedDoc = JsonDocument.Parse(waited.Output))
        {
            Assert.True(waitedDoc.RootElement.GetProperty("allowed").GetBoolean());
            Assert.True(TimeProvider.System.GetUtcNow() >= sharedUntil);
        }

        var switched = await RunCli("record-navigation", firstRun, "--account", DakotaAccount);
        Assert.Equal(1, switched.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(JsonDocument.Parse(switched.Error).RootElement.GetProperty("error").GetString()));
    }

    internal static async Task<(int ExitCode, string Output, string Error)> RunCli(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "exec", "--runtimeconfig",
            Path.ChangeExtension(typeof(LinkedInLookupTests).Assembly.Location, ".runtimeconfig.json"),
            typeof(LinkedInLookupSession).Assembly.Location
        }.Concat(arguments))
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (!process.WaitForExit(30_000))
                throw new TimeoutException($"LinkedInLookup CLI process {process.Id} did not exit within 30 seconds.");
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.WaitForExit(0))
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
