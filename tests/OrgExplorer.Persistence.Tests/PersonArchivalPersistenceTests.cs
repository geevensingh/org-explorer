using OrgExplorer.Workflow;
using OrgExplorer.TestFixtures;
using System.Text.Json.Nodes;
using Xunit;

namespace OrgExplorer.Persistence.Tests;

public sealed class PersonArchivalPersistenceTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY/jP8P8/AAb+Av4jsC+eAAAAAElFTkSuQmCC");
    private readonly string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        ".test-workspaces", Guid.NewGuid().ToString("N")));
    private readonly List<IApplicationWorkflow> workflows = [];
    private string Workspace => Path.Combine(root, "workspace");

    private static string Batch(string records, int id) => $$"""
        {"schemaVersion":1,"batchId":"10000000-0012-4000-8000-{{id:000000000000}}",
         "observedAt":"2026-11-06T17:00:00Z","people":[{{records}}]}
        """;

    private IApplicationWorkflow Open()
    {
        var app = ApplicationWorkflow.CreateFileBacked();
        workflows.Add(app);
        Assert.True(app.OpenWorkspace(Workspace), app.Status);
        return app;
    }

    private static void Apply(IApplicationWorkflow app, string json)
    {
        var preview = app.PreviewImport(json);
        Assert.True(preview.CanApply, app.Status);
        Assert.True(app.ApplyImport(preview.Id), app.Status);
    }

    private IApplicationWorkflow Seed()
    {
        var app = Open();
        Apply(app, Batch("""
            {"email":"avery@example.com","displayName":"Avery","preferredName":"Ave","alias":"avery",
             "jobTitle":"Engineer","officeNumber":"007B","managerEmail":"morgan@example.com"},
            {"email":"morgan@example.com","displayName":"Morgan","managerEmail":"casey@example.com"},
            {"email":"casey@example.com","displayName":"Casey","managerEmail":null}
            """, 1));
        var photo = Path.Combine(root, "producer.png");
        File.WriteAllBytes(photo, Png);
        Assert.True(app.EditPhoto("avery@example.com", photo), app.Status);
        File.Delete(photo);
        return app;
    }

    [Fact]
    public void Confirmed_archive_and_reactivation_save_the_profile_first_and_reopen_retained_context()
    {
        using var app = new WorkspaceViewModel(Seed());
        const string email = "avery@example.com";
        var note = app.CreatePersonNote(email, "Retained", "Independent writing")!;
        app.CreateTeamNote("morgan@example.com", "Manager", "Frozen writing");
        foreach (var archived in new[] { true, false })
        {
            Assert.True(app.BeginProfileEdit(email));
            Assert.True(app.StageProfileText(PersonTextField.OfficeCountry, archived ? "Canada" : "France"));
            var draft = app.ProfileEdit;
            var pointer = app.Synchronization.LocalRevision;
            Assert.False(app.EditPersonArchived(email, archived, confirmed: false, ProfileLeaveDecision.Save));
            Assert.Equal(draft, app.ProfileEdit);
            Assert.Equal(pointer, app.Synchronization.LocalRevision);
            using (WorkspaceFixtures.LockLocalStore(Workspace))
            {
                Assert.False(app.EditPersonArchived(email, archived, confirmed: true, ProfileLeaveDecision.Save));
                Assert.Equal(draft, app.ProfileEdit);
                Assert.Equal(LocalSaveOutcome.NotCommitted, app.LocalSave.Outcome);
                Assert.True(app.LocalSave.EditsPaused);
                Assert.Equal(pointer, app.Synchronization.LocalRevision);
                Assert.Equal(!archived, Open().GetRelationships(email)!.Person.Archived);
            }
            Assert.True(app.ReconcileLocalSaves(), app.Status);
            Assert.True(app.EditPersonArchived(email, archived, confirmed: true, ProfileLeaveDecision.Save), app.Status);
            Assert.Null(app.ProfileEdit);
            Assert.True(app.CanSafelyClose);
            var reopened = Open();
            Assert.Equal(archived, reopened.GetRelationships(email)!.Person.Archived);
            Assert.Equal(archived ? "Canada" : "France", reopened.GetRelationships(email)!.Person.OfficeCountry);
            Assert.Equal(Png, reopened.GetPhoto(email)!.Bytes.ToArray());
            Assert.Equal(note, Assert.Single(reopened.GetPersonNotes(email)));
            Assert.Equal("Frozen writing", Assert.Single(Assert.Single(reopened.GetHistoricalTeamContexts(email)).TeamNotes).Markdown);
            Assert.Equal(archived ? 0 : 1, reopened.GetInheritedTeamNotes(email).Count);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stale_leave_save_and_retry_cannot_apply_archival_or_overwrite_delivered_profile(bool archived)
    {
        using var app = new WorkspaceViewModel(Seed());
        const string email = "avery@example.com";
        if (!archived) Assert.True(app.EditPersonArchived(email, true));
        Assert.True(app.BeginProfileEdit(email));
        Assert.True(app.StageProfileText(PersonTextField.JobTitle, "Retained local draft"));
        using (var provider = Open())
            Assert.True(provider.EditPersonText(email, PersonTextField.Department, "Delivered department"));
        using var deliveredReader = Open();
        var delivered = deliveredReader.GetRelationships(email)!.Person;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.False(app.EditPersonArchived(email, archived, confirmed: true, ProfileLeaveDecision.Save));
            Assert.Contains("changed externally", app.Status);
            Assert.Equal(email, app.ProfileEdit!.Basis.Email);
            Assert.Equal("Retained local draft", app.ProfileEdit.Draft.JobTitle);
            Assert.Equal(delivered, Open().GetRelationships(email)!.Person);
            Assert.Equal(!archived, Open().GetRelationships(email)!.Person.Archived);
        }
        Assert.True(app.EditPersonArchived(email, archived, confirmed: true, ProfileLeaveDecision.Discard), app.Status);
        var reopened = Open();
        Assert.Equal(archived, reopened.GetRelationships(email)!.Person.Archived);
        Assert.Equal("Engineer", reopened.GetRelationships(email)!.Person.JobTitle);
        Assert.Equal("Delivered department", reopened.GetRelationships(email)!.Person.Department);
        Assert.Equal(Png, reopened.GetPhoto(email)!.Bytes.ToArray());
    }

    [Fact]
    public void Archived_profile_photo_notes_and_frozen_context_reopen_without_the_producer_and_later_edits_cannot_rewrite_history()
    {
        var app = Seed();
        var before = app.GetRelationships("avery@example.com")!.Person;
        var personNote = app.CreatePersonNote("avery@example.com", "Individual", "# Retained individual writing")!;
        var owned = app.CreateTeamNote("avery@example.com", "Owned", "Owned writing")!;
        var managerNote = app.CreateTeamNote("morgan@example.com", "Manager", "# Frozen Manager writing")!;
        app.CreateTeamNote("casey@example.com", "Ancestor", "Frozen ancestor writing");
        Apply(app, Batch("""{"email":"avery@example.com","archived":true}""", 2));
        var original = Assert.Single(app.GetHistoricalTeamContexts("avery@example.com"));
        app.Dispose();

        var reopened = Open();
        Assert.Equal(before with { Archived = true }, reopened.GetRelationships("avery@example.com")!.Person);
        Assert.Equal(Png, reopened.GetPhoto("avery@example.com")!.Bytes.ToArray());
        Assert.Equal(personNote, Assert.Single(reopened.GetPersonNotes("avery@example.com")));
        Assert.Equal(owned.Markdown, Assert.Single(reopened.GetTeamNotes("avery@example.com")).Markdown);
        Assert.Empty(reopened.GetInheritedTeamNotes("avery@example.com"));
        var capture = Assert.Single(reopened.GetHistoricalTeamContexts("avery@example.com"));
        Assert.Equal(original.Id, capture.Id);
        Assert.Equal("# Frozen Manager writing", capture.TeamNotes[0].Markdown);
        Assert.Equal("archived", Assert.Single(capture.Transitions).Change.Field);
        Assert.True(reopened.EditTeamNote(managerNote.Id, "Changed later", "Later Manager writing"));
        Apply(reopened, Batch("""{"email":"avery@example.com","officeCountry":"Canada"}""", 3));
        Apply(reopened, Batch("""{"email":"avery@example.com","archived":false}""", 4));
        var active = Open();
        Assert.False(active.GetRelationships("avery@example.com")!.Person.Archived);
        Assert.Equal(Png, active.GetPhoto("avery@example.com")!.Bytes.ToArray());
        Assert.Equal("Later Manager writing", Assert.Single(active.GetInheritedTeamNotes("avery@example.com"),
            n => n.Owner.Email == "morgan@example.com").Note.Markdown);
        Assert.Equal(original.Id, Assert.Single(active.GetHistoricalTeamContexts("avery@example.com")).Id);
        Assert.Equal("# Frozen Manager writing", active.GetHistoricalTeamContexts("avery@example.com")[0].TeamNotes[0].Markdown);
        Assert.Equal("Canada", active.GetRelationships("avery@example.com")!.Person.OfficeCountry);
        Assert.Equal(personNote, Assert.Single(active.GetPersonNotes("avery@example.com")));
    }

    [Fact]
    public void Failed_local_archive_and_reactivation_publish_no_partial_state_and_retry_preserves_retained_data()
    {
        var app = Seed();
        var direct = app.CreatePersonNote("avery@example.com", "Individual", "Retained writing")!;
        var owned = app.CreateTeamNote("avery@example.com", "Owned", "Owned writing")!;
        app.CreateTeamNote("morgan@example.com", "Manager", "Current Manager writing");
        var before = app.GetRelationships("avery@example.com")!.Person;
        using (WorkspaceFixtures.LockLocalStore(Workspace))
        {
            Assert.False(app.EditPersonArchived("avery@example.com", true));
            Assert.False(app.CanSafelyClose);
            Assert.Equal(LocalSaveOutcome.NotCommitted, app.LocalSave.Outcome);
            Assert.True(app.LocalSave.EditsPaused);
            Assert.Equal(before, app.GetRelationships("avery@example.com")!.Person);
            Assert.Empty(app.GetHistoricalTeamContexts("avery@example.com"));
            Assert.False(Assert.Single(app.GetTeamNotes("avery@example.com")).NeedsReview);
            Assert.Empty(Open().GetHistoricalTeamContexts("avery@example.com"));
        }
        Assert.True(app.ReconcileLocalSaves(), app.Status);
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        Assert.True(app.CanSafelyClose);
        var archived = Open();
        Assert.Equal(before with { Archived = true }, Assert.Single(archived.ArchivedPeople));
        var capture = Assert.Single(archived.GetHistoricalTeamContexts("avery@example.com"));
        Assert.Equal("Current Manager writing", Assert.Single(capture.TeamNotes).Markdown);
        Assert.Equal(direct, Assert.Single(archived.GetPersonNotes("avery@example.com")));
        Assert.Equal(owned.Markdown, Assert.Single(archived.GetTeamNotes("avery@example.com")).Markdown);
        Assert.Equal(Png, archived.GetPhoto("avery@example.com")!.Bytes.ToArray());
        using (WorkspaceFixtures.LockLocalStore(Workspace))
        {
            Assert.False(archived.EditPersonArchived("avery@example.com", false));
            Assert.True(Assert.Single(archived.ArchivedPeople).Archived);
            Assert.Empty(archived.GetInheritedTeamNotes("avery@example.com"));
            Assert.True(Open().GetRelationships("avery@example.com")!.Person.Archived);
        }
        Assert.True(archived.ReconcileLocalSaves(), archived.Status);
        Assert.True(archived.EditPersonArchived("avery@example.com", false), archived.Status);
        Assert.True(archived.CanSafelyClose);
        var active = Open();
        Assert.Empty(active.ArchivedPeople);
        Assert.Equal(capture.Id, Assert.Single(active.GetHistoricalTeamContexts("avery@example.com")).Id);
        Assert.Equal(Png, active.GetPhoto("avery@example.com")!.Bytes.ToArray());
        Assert.Equal(direct, Assert.Single(active.GetPersonNotes("avery@example.com")));
    }

    [Fact]
    public void Complete_imported_Manager_and_report_archival_refreshes_coherently_without_duplicate_captures()
    {
        var writer = Seed();
        var direct = writer.CreatePersonNote("avery@example.com", "Individual", "Retained writing")!;
        var note = writer.CreateTeamNote("morgan@example.com", "Manager", "Frozen writing")!;
        var reader = Open();
        var before = writer.People;
        var invalid = writer.PreviewImport(Batch("""{"email":"morgan@example.com","archived":true}""", 2));
        Assert.False(invalid.CanApply);
        Assert.False(writer.ApplyImport(invalid.Id));
        Assert.Equal(before, Open().People);
        var archive = Batch("""
            {"email":"morgan@example.com","archived":true},
            {"email":"avery@example.com","managerEmail":null,"archived":true}
            """, 3);
        Apply(writer, archive);
        Assert.True(reader.RefreshWorkspace(), reader.Status);
        Assert.Equal(2, reader.ArchivedPeople.Count);
        Assert.Single(reader.GetHistoricalTeamContexts("avery@example.com"));
        Assert.True(reader.IsWorkspaceCurrent);
        Assert.Empty(reader.GetInheritedTeamNotes("avery@example.com"));
        Assert.Equal(Png, reader.GetPhoto("avery@example.com")!.Bytes.ToArray());
        Assert.Equal(direct, Assert.Single(reader.GetPersonNotes("avery@example.com")));
        var capture = Assert.Single(reader.GetHistoricalTeamContexts("avery@example.com"));
        Assert.Equal(2, capture.Transitions.Count);
        Assert.Equal("Frozen writing", Assert.Single(capture.TeamNotes).Markdown);
        Assert.True(writer.EditTeamNote(note.Id, "Manager", "Later writing"));
        Assert.True(reader.RefreshWorkspace(), reader.Status);
        Assert.Equal("Later writing", reader.GetTeamNotes("morgan@example.com")[0].Markdown);
        Assert.Equal("Frozen writing", Assert.Single(reader.GetHistoricalTeamContexts("avery@example.com")).TeamNotes[0].Markdown);
        Apply(writer, archive);
        Apply(writer, Batch("""{"email":"avery@example.com","archived":false}""", 4));
        Assert.True(reader.RefreshWorkspace(), reader.Status);
        Assert.False(reader.GetRelationships("avery@example.com")!.Person.Archived);
        Assert.Equal(capture.Id, Assert.Single(reader.GetHistoricalTeamContexts("avery@example.com")).Id);
        var reopened = Open();
        Assert.Equal(capture.Id, Assert.Single(reopened.GetHistoricalTeamContexts("avery@example.com")).Id);
        Assert.Equal(2, reopened.GetHistoricalTeamContexts("avery@example.com")[0].Transitions.Count);
        Assert.Null(reopened.GetRelationships("avery@example.com")!.Person.ManagerEmail);
        Assert.True(reopened.GetRelationships("morgan@example.com")!.Person.Archived);
        Assert.Equal(direct, Assert.Single(reopened.GetPersonNotes("avery@example.com")));
    }

    [Theory]
    [InlineData("personEmail", "\"morgan@example.com\"")]
    [InlineData("change.oldValue", "true")]
    [InlineData("change.newValue", "false")]
    [InlineData("change.newValue", "null")]
    [InlineData("change.evidence.value", "false")]
    [InlineData("change.evidence.field", "\"managerEmail\"")]
    public void Invalid_snapshot_archival_evidence_is_not_silently_accepted_and_valid_delivery_recovers(string path, string value)
    {
        var app = Seed();
        app.CreateTeamNote("morgan@example.com", "Manager", "Frozen writing");
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        using var receiver = ApplicationWorkflow.CreateFileBacked();
        Assert.True(receiver.OpenWorkspace(Path.Combine(root, "receiver")), receiver.Status);
        WorkspaceFixtures.JoinSnapshot(app, receiver, Path.Combine(root, "transport"));
        var capture = Assert.Single(receiver.GetHistoricalTeamContexts("avery@example.com"));
        Assert.True(app.EditPersonText("avery@example.com", PersonTextField.OfficeCountry, "Canada"));
        Assert.True(app.SyncNow(), app.Synchronization.Error);
        var file = WorkspaceFixtures.LatestSnapshot(app);
        var original = File.ReadAllBytes(file);
        WorkspaceFixtures.RewriteSnapshot(file, content => WorkspaceFixtures.EditSnapshotRow(content,
            "historicalContexts", "avery@example.com", document =>
            {
                var segments = path.Split('.');
                JsonNode node = document[0]!["transitions"]![0]!;
                foreach (var segment in segments.SkipLast(1)) node = node[segment]!;
                node[segments.Last()] = JsonNode.Parse(value);
            }));
        var rejected = File.ReadAllBytes(file);
        Assert.False(receiver.SyncNow());
        Assert.True(receiver.GetRelationships("avery@example.com")!.Person.Archived);
        Assert.Equal(capture.Id, Assert.Single(receiver.GetHistoricalTeamContexts("avery@example.com")).Id);
        Assert.Equal(Png, receiver.GetPhoto("avery@example.com")!.Bytes.ToArray());
        Assert.Equal(rejected, File.ReadAllBytes(file));
        File.WriteAllBytes(file, original);
        Assert.True(receiver.SyncNow(), receiver.Synchronization.Error);
        Assert.Equal(capture.Id, Assert.Single(receiver.GetHistoricalTeamContexts("avery@example.com")).Id);
        Assert.True(receiver.EditPersonArchived("avery@example.com", false), receiver.Status);
        Assert.Equal(capture.Id, Assert.Single(receiver.GetHistoricalTeamContexts("avery@example.com")).Id);
    }

    [Fact]
    public void Archived_people_visibility_resets_on_refresh_external_sync_and_workspace_switch_including_all_archived()
    {
        var workspaceA = Path.Combine(root, "workspace-a");
        var peerWorkspace = Path.Combine(root, "peer-a");
        var syncFolder = Path.Combine(root, "sync");
        var allArchivedWorkspace = Path.Combine(root, "all-archived");
        var settingsPath = Path.Combine(root, "workspace-settings.json");
        Directory.CreateDirectory(syncFolder);

        var settings = new WorkspaceSettings(settingsPath);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(), settings);
        Assert.True(settings.OpenWorkspace(app, workspaceA));
        Apply(app, Batch("""
            {"email":"alex@example.com","displayName":"Alex","managerEmail":null},
            {"email":"avery@example.com","displayName":"Avery","managerEmail":"alex@example.com"}
            """, 1));
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        // External writer reactivates the last archived person; RefreshWorkspace normalizes to false.
        using (var external = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(external.OpenWorkspace(workspaceA));
            Assert.True(external.EditPersonArchived("avery@example.com", false));
        }
        Assert.True(app.RefreshWorkspace());
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // Re-archive stays collapsed, then expand and clear via external synchronization adoption.
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.ConfigureSynchronizationFolder(syncFolder));
        Assert.True(app.SyncNow());
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        using (var peer = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(peer.OpenWorkspace(peerWorkspace));
            Assert.True(peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true));
            Assert.True(peer.SyncNow());
            Assert.True(peer.EditPersonArchived("avery@example.com", false));
            Assert.True(peer.SyncNow());
        }
        Assert.True(app.SyncNow());
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // Seed an all-archived Workspace, expand disclosure in A, and switch to B: must start collapsed.
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(seed.OpenWorkspace(allArchivedWorkspace));
            Apply(seed, Batch("""
                {"email":"former-one@example.com","displayName":"Former One","managerEmail":null,"archived":true},
                {"email":"former-two@example.com","displayName":"Former Two","managerEmail":null,"archived":true}
                """, 2));
        }
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        Assert.True(settings.OpenWorkspace(app, allArchivedWorkspace));
        Assert.Empty(app.ReportingRoots);
        Assert.Equal(2, app.ArchivedPeople.Count);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // Expanding in all-archived Workspace and switching back does not persist the disclosure state.
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.DoesNotContain("ArchivedPeopleVisible", File.ReadAllText(settingsPath), StringComparison.OrdinalIgnoreCase);
        Assert.True(settings.OpenWorkspace(app, workspaceA));
        Assert.Single(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
    }

    [Fact]
    public void Local_save_population_reloads_normalize_archived_people_visibility_before_rearchive()
    {
        using var app = new WorkspaceViewModel(Seed());
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        // 1. Successful Preferred-name draft save reloads another writer's reactivation of the last archived person.
        var morganBasis = app.GetRelationships("morgan@example.com")!.Person;
        app.RetainPersonTextDraft(morganBasis, PersonTextField.PreferredName, "Mo");
        using (var external = Open())
            Assert.True(external.EditPersonArchived("avery@example.com", false), external.Status);

        var savedMorgan = app.SavePersonTextDraft(morganBasis, PersonTextField.PreferredName, "Mo");
        Assert.NotNull(savedMorgan);
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // 2. Rejected Preferred-name draft save (conflict) still reloaded the external reactivation first.
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);
        var conflictBasis = app.GetRelationships("morgan@example.com")!.Person;
        app.RetainPersonTextDraft(conflictBasis, PersonTextField.PreferredName, "Local Mo");
        using (var external = Open())
        {
            Assert.True(external.EditPersonText("morgan@example.com", PersonTextField.PreferredName, "External Mo"), external.Status);
            Assert.True(external.EditPersonArchived("avery@example.com", false), external.Status);
        }

        Assert.Null(app.SavePersonTextDraft(conflictBasis, PersonTextField.PreferredName, "Local Mo"));
        app.DiscardPersonTextDraft(conflictBasis, PersonTextField.PreferredName);
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // 3. Favorite edit reloading another writer's reactivation also normalizes before rearchive.
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);
        using (var external = Open())
            Assert.True(external.EditPersonArchived("avery@example.com", false), external.Status);

        Assert.True(app.EditFavorite("morgan@example.com", true), app.Status);
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // 4. Profile save reloading another writer's reactivation also normalizes before rearchive.
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.BeginProfileEdit("casey@example.com"), app.Status);
        Assert.True(app.StageProfileText(PersonTextField.Department, "Leadership"), app.Status);
        using (var external = Open())
            Assert.True(external.EditPersonArchived("avery@example.com", false), external.Status);

        Assert.True(app.SaveProfileEdit(), app.Status);
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
    }

    public void Dispose()
    {
        foreach (var workflow in workflows) workflow.Dispose();
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
