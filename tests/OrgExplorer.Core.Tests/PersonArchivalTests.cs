using System.Reflection;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class PersonArchivalTests
{
    [Fact]
    public void Selected_category_follows_accepted_navigation_archival_and_reactivation_without_changing_identity()
    {
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateInMemory());
        Assert.True(app.OpenWorkspace("fictitious-category"));
        Apply(app, Batch("""
            {"email":"v-manager@example.com","displayName":"Manager","managerEmail":null},
            {"email":"person@example.com","displayName":"Vendor","managerEmail":"v-manager@example.com"},
            {"email":"V-contributor@example.com","displayName":"Employee","managerEmail":null}
            """, 1));
        var notifications = 0;
        app.PropertyChanged += (_, _) => notifications++;
        void AssertSelectedCategory(string expectedId, bool expectedIsDefault)
        {
            var category = app.GetRelationships(app.PeopleNavigation.SelectedEmail!)!.Category;
            Assert.Equal(expectedId, category.Id);
            Assert.Equal(expectedIsDefault, category.IsDefault);
        }
        Assert.True(app.NavigatePerson("v-manager@example.com"));
        AssertSelectedCategory("vendor", expectedIsDefault: false);
        Assert.Equal("person@example.com", Assert.Single(app.GetRelationships("v-manager@example.com")!.ImportedReports).Email);
        Assert.False(app.EditPersonArchived("v-manager@example.com", true));
        AssertSelectedCategory("vendor", expectedIsDefault: false);

        Assert.True(app.NavigatePerson("person@example.com"), app.Status);
        AssertSelectedCategory("employee", expectedIsDefault: true);
        Assert.True(app.EditPersonArchived("person@example.com", true), app.Status);
        Assert.True(app.GetRelationships(app.PeopleNavigation.SelectedEmail!)!.Person.Archived);
        AssertSelectedCategory("employee", expectedIsDefault: true);
        Assert.Empty(app.GetRelationships("v-manager@example.com")!.ImportedReports);
        Assert.True(app.EditPersonArchived("person@example.com", false), app.Status);
        AssertSelectedCategory("employee", expectedIsDefault: true);
        Assert.Single(app.GetRelationships("v-manager@example.com")!.ImportedReports);

        Assert.True(app.NavigatePerson("V-contributor@example.com"), app.Status);
        Assert.True(app.EditPersonArchived("V-contributor@example.com", true), app.Status);
        var archived = app.GetRelationships(app.PeopleNavigation.SelectedEmail!)!;
        Assert.Equal("V-contributor@example.com", archived.Person.Email);
        AssertSelectedCategory("vendor", expectedIsDefault: false);
        Assert.Empty(archived.ImportedReports);
        Apply(app, Batch("""{"email":"V-contributor@example.com","displayName":"Changed","alias":"t-alias"}""", 2));
        AssertSelectedCategory("vendor", expectedIsDefault: false);
        Assert.True(app.GetRelationships(app.PeopleNavigation.SelectedEmail!)!.Person.Archived);
        Assert.True(app.EditPersonArchived("V-contributor@example.com", false), app.Status);
        AssertSelectedCategory("vendor", expectedIsDefault: false);
        var invalid = app.PreviewImport(Batch("""{"email":"V-contributor@example.com","category":"employee"}""", 3));
        Assert.False(invalid.CanApply);
        AssertSelectedCategory("vendor", expectedIsDefault: false);
        Assert.True(notifications > 0);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-11-08T12:00:00Z");
    }

    private static string Batch(string records, int id, string observed = "2026-11-01T17:00:00Z") => $$"""
        {"schemaVersion":1,"batchId":"10000000-0012-4000-8000-{{id:000000000000}}",
         "observedAt":"{{observed}}","producer":"Fictitious directory","people":[{{records}}]}
        """;

    private static void Apply(IApplicationWorkflow app, string json)
    {
        var preview = app.PreviewImport(json);
        Assert.True(preview.CanApply, app.Status);
        Assert.True(app.ApplyImport(preview.Id), app.Status);
    }

    private static IApplicationWorkflow Open()
    {
        var app = new WorkspaceViewModel(ApplicationWorkflow.CreateInMemory(timeProvider: new Clock()));
        Assert.True(app.OpenWorkspace("fictitious-archival"));
        Apply(app, Batch("""
            {"email":"avery@example.com","displayName":"Avery","preferredName":"Ave","alias":"avery",
             "jobTitle":"Engineer","department":"Research","officeNumber":"007B","managerEmail":"morgan@example.com"},
            {"email":"morgan@example.com","displayName":"Morgan","managerEmail":"casey@example.com"},
            {"email":"casey@example.com","displayName":"Casey","managerEmail":null},
            {"email":"alex@example.com","displayName":"Alex","managerEmail":null}
            """, 1));
        return app;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Declined_archival_confirmation_preserves_the_profile_draft_saved_data_and_history(bool archived)
    {
        using var app = Open();
        const string email = "avery@example.com";
        if (!archived) Assert.True(app.EditPersonArchived(email, true));
        var saved = app.GetRelationships(email)!.Person;
        var timeline = app.GetProfileTimeline(email)!;
        var historical = app.GetHistoricalTeamContexts(email).Select(c => c.Id).ToArray();
        Assert.True(app.BeginProfileEdit(email));
        Assert.True(app.StageProfileText(PersonTextField.JobTitle, "Retained draft"));
        var draft = app.ProfileEdit;

        Assert.False(app.EditPersonArchived(email, archived, confirmed: false, ProfileLeaveDecision.Save));

        Assert.Contains("canceled", app.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(draft, app.ProfileEdit);
        Assert.Equal(saved, app.GetRelationships(email)!.Person);
        Assert.Equal(timeline.Observations, app.GetProfileTimeline(email)!.Observations);
        Assert.Equal(timeline.Changes, app.GetProfileTimeline(email)!.Changes);
        Assert.Equal(historical, app.GetHistoricalTeamContexts(email).Select(c => c.Id));
    }

    [Fact]
    public void Confirmed_archival_preserves_another_Persons_clean_profile_session()
    {
        using var app = Open();
        Assert.True(app.BeginProfileEdit("alex@example.com"));
        var other = app.ProfileEdit;
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        Assert.True(app.GetRelationships("avery@example.com")!.Person.Archived);
        Assert.Same(other, app.ProfileEdit);
    }

    [Fact]
    public void Confirmed_archival_preserves_another_Persons_unsubmitted_profile_writing()
    {
        using var app = Open();
        Assert.True(app.BeginProfileEdit("alex@example.com"));
        Assert.True(app.StageProfileText(PersonTextField.JobTitle, "Unsubmitted other owner"));
        var other = app.ProfileEdit;
        Assert.True(app.EditPersonArchived("avery@example.com", true), app.Status);
        Assert.True(app.GetRelationships("avery@example.com")!.Person.Archived);
        Assert.Same(other, app.ProfileEdit);
        Assert.Null(app.GetRelationships("alex@example.com")!.Person.JobTitle);
        Assert.False(app.CanSafelyClose);
    }

    [Fact]
    public void Confirmed_archival_cannot_bypass_a_dirty_profile_without_a_leave_decision()
    {
        using var app = Open();
        const string email = "avery@example.com";
        Assert.True(app.BeginProfileEdit(email));
        Assert.True(app.StageProfileText(PersonTextField.JobTitle, "Retained draft"));

        Assert.False(app.EditPersonArchived(email, true, confirmed: true));

        Assert.Equal(email, app.ProfileEdit!.Basis.Email);
        Assert.Equal("Retained draft", app.ProfileEdit.Draft.JobTitle);
        Assert.False(app.GetRelationships(email)!.Person.Archived);
        Assert.Empty(app.GetHistoricalTeamContexts(email));
        Assert.Contains("Stayed", app.Status);
    }

    [Fact]
    public void Failed_leave_save_cannot_archive_and_profile_discard_retains_independent_failed_note_writing()
    {
        using var app = Open();
        const string email = "avery@example.com";
        var note = app.CreatePersonNote(email, "Independent writing", "Saved note")!;
        var noteDraft = app.BeginNoteDraft(NoteScope.Person, email, note.Id)!;
        Assert.Null(app.SaveNoteDraft(noteDraft, "", "Retained note writing"));
        Assert.True(app.BeginProfileEdit(email));
        Assert.True(app.StageProfileText(PersonTextField.JobTitle, "Retained draft"));
        Assert.True(app.StageProfileManager(email));
        Assert.False(app.EditPersonArchived(email, true, confirmed: true, ProfileLeaveDecision.Save));
        Assert.Equal("Retained draft", app.ProfileEdit!.Draft.JobTitle);
        Assert.False(app.GetRelationships(email)!.Person.Archived);
        Assert.Contains("cycle", app.Status, StringComparison.OrdinalIgnoreCase);

        Assert.True(app.EditPersonArchived(email, true, confirmed: true, ProfileLeaveDecision.Discard), app.Status);

        Assert.Null(app.ProfileEdit);
        Assert.Equal("Engineer", app.GetRelationships(email)!.Person.JobTitle);
        Assert.True(app.GetRelationships(email)!.Person.Archived);
        Assert.False(app.CanSafelyClose);
        Assert.Contains("Person note", app.LocalSaveError);
        Assert.Equal(note, Assert.Single(app.GetPersonNotes(email)));
        Assert.NotNull(app.SaveNoteDraft(noteDraft, "Independent writing", "Retained note writing"));
        Assert.Equal("Retained note writing", Assert.Single(app.GetPersonNotes(email)).Markdown);
    }

    [Theory]
    [InlineData(true, ProfileLeaveDecision.Save, "Principal")]
    [InlineData(true, ProfileLeaveDecision.Discard, "Engineer")]
    [InlineData(false, ProfileLeaveDecision.Save, "Principal")]
    [InlineData(false, ProfileLeaveDecision.Discard, "Engineer")]
    public void Confirmed_action_applies_after_the_shared_decision_and_preserves_independent_quick_changes(
        bool archived, ProfileLeaveDecision decision, string savedTitle)
    {
        using var app = Open();
        const string email = "avery@example.com";
        if (!archived) Assert.True(app.EditPersonArchived(email, true));
        Assert.True(app.BeginProfileEdit(email));
        Assert.True(app.StageProfileText(PersonTextField.JobTitle, "Principal"));
        Assert.True(app.EditPreferredName(email, "My Avery"));
        Assert.True(app.EditFavorite(email, true));

        Assert.True(app.EditPersonArchived(email, archived, confirmed: true, decision), app.Status);

        Assert.Null(app.ProfileEdit);
        var person = app.GetRelationships(email)!.Person;
        Assert.Equal(archived, person.Archived);
        Assert.Equal(savedTitle, person.JobTitle);
        Assert.Equal("My Avery", person.PreferredName);
        Assert.True(person.IsFavorite);
        Assert.True(app.CanSafelyClose);
        Assert.Single(app.GetHistoricalTeamContexts(email));
    }

    [Fact]
    public void Imported_archival_closes_current_context_and_freezes_retained_writing_without_a_reporting_move()
    {
        using var app = Open();
        var direct = app.CreatePersonNote("avery@example.com", "Individual", "Private retained Person writing")!;
        var owned = app.CreateTeamNote("avery@example.com", "Owned", "Retained owned Team writing")!;
        var inherited = app.CreateTeamNote("morgan@example.com", "Manager", "# Original Manager writing")!;
        app.CreateTeamNote("casey@example.com", "Ancestor", "Original ancestor writing");
        var before = app.GetRelationships("avery@example.com")!.Person;
        var archive = Batch("""{"email":"AVERY@example.com","archived":true}""", 2, "2026-11-06T17:00:00Z");
        Apply(app, archive);

        Assert.Equal(before with { Archived = true }, app.GetRelationships("avery@example.com")!.Person);
        Assert.DoesNotContain(app.ReportingRoots.SelectMany(r => r.Reports).SelectMany(r => r.Reports),
            r => r.Person.Email == "avery@example.com");
        Assert.Empty(app.GetInheritedTeamNotes("avery@example.com"));
        var capture = Assert.Single(app.GetHistoricalTeamContexts("avery@example.com"));
        Assert.Equal(new[] { "morgan@example.com", "casey@example.com" }, capture.ReportingChain.Select(p => p.Email));
        Assert.Equal(new[] { "# Original Manager writing", "Original ancestor writing" }, capture.TeamNotes.Select(n => n.Markdown));
        var cause = Assert.Single(capture.Transitions);
        Assert.Equal("avery@example.com", cause.PersonEmail);
        Assert.Equal("archived", cause.Change.Field);
        Assert.False(cause.Change.OldValue.GetBoolean());
        Assert.True(cause.Change.NewValue.GetBoolean());
        Assert.Equal(ProfileChangeSource.Import, cause.Change.Evidence.Source);
        Assert.Equal(DateTimeOffset.Parse("2026-11-06T17:00:00Z"), cause.Change.Evidence.ObservedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-11-08T12:00:00Z"), capture.CapturedAt);
        Assert.Contains("Archival closure", capture.DisplayProvenance);
        Assert.Contains("effective date unknown", capture.DisplayProvenance);
        Assert.True(app.EditTeamNote(inherited.Id, "Changed later", "Later Manager writing"));
        Assert.Equal("# Original Manager writing", Assert.Single(app.GetHistoricalTeamContexts("avery@example.com")).TeamNotes[0].Markdown);
        Assert.Equal(direct, Assert.Single(app.GetPersonNotes("avery@example.com")));
        Assert.Equal(owned.Markdown, Assert.Single(app.GetTeamNotes("avery@example.com")).Markdown);
        Assert.True(Assert.Single(app.GetTeamNotes("avery@example.com")).NeedsReview);
        Apply(app, archive);
        Assert.Equal(capture.Id, Assert.Single(app.GetHistoricalTeamContexts("avery@example.com")).Id);
    }

    [Fact]
    public void Local_status_actions_validate_reports_without_cascade_and_explicit_Manager_changes_allow_safe_archival()
    {
        using var app = Open();
        var note = app.CreateTeamNote("morgan@example.com", "Manager", "Old team")!;
        var before = app.People.ToArray();
        Assert.False(app.EditPersonArchived("MORGAN@example.com", true));
        Assert.Contains("avery@example.com.managerEmail", app.Status);
        Assert.Equal(before, app.People);
        Assert.Empty(app.GetHistoricalTeamContexts("morgan@example.com"));
        Assert.Empty(app.GetProfileTimeline("morgan@example.com")!.Changes);
        Assert.False(Assert.Single(app.GetTeamNotes("morgan@example.com")).NeedsReview);
        Assert.True(app.CanSafelyClose);

        Assert.False(app.EditPersonManager("avery@example.com", "unknown@example.com"));
        Assert.False(app.EditPersonManager("morgan@example.com", "avery@example.com"));
        Assert.True(app.EditPersonManager("avery@example.com", "alex@example.com"), app.Status);
        Assert.True(app.EditPersonArchived("morgan@example.com", true), app.Status);
        Assert.Equal("alex@example.com", app.GetRelationships("avery@example.com")!.Person.ManagerEmail);
        Assert.False(app.GetRelationships("avery@example.com")!.Person.Archived);
        Assert.Equal("morgan@example.com", Assert.Single(app.ArchivedPeople).Email);
        Assert.Equal(note.Markdown, Assert.Single(app.GetTeamNotes("morgan@example.com")).Markdown);
        var closure = Assert.Single(app.GetHistoricalTeamContexts("morgan@example.com"));
        Assert.Equal(ProfileChangeSource.LocalEdit, Assert.Single(closure.Transitions).Change.Evidence.Source);
        Assert.Null(closure.Transitions[0].Change.Evidence.ObservedAt);
        var count = app.GetProfileTimeline("morgan@example.com")!.Changes.Count;
        Assert.True(app.EditPersonArchived("morgan@example.com", true));
        Assert.Single(app.GetHistoricalTeamContexts("morgan@example.com"));
        Assert.Equal(count, app.GetProfileTimeline("morgan@example.com")!.Changes.Count);
    }

    [Fact]
    public void Omission_preserves_archived_status_photo_notes_and_history_and_false_requires_a_complete_valid_reactivation()
    {
        using var app = Open();
        var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
            ".test-workspaces", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(folder);
        try
        {
            var png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY/jP8P8/AAb+Av4jsC+eAAAAAElFTkSuQmCC");
            var photo = Path.Combine(folder, "avery.png");
            File.WriteAllBytes(photo, png);
            Assert.True(app.EditPhoto("avery@example.com", photo), app.Status);
            File.Delete(photo);
            var note = app.CreatePersonNote("avery@example.com", "Retained", "# Individual")!;
            app.CreateTeamNote("morgan@example.com", "Manager", "Old Manager context");
            Assert.True(app.EditPersonArchived("avery@example.com", true));
            var archivedEvidence = Assert.Single(app.GetProfileTimeline("avery@example.com")!.Confirmations, e => e.Field == "archived");
            Apply(app, Batch("""{"email":"alex@example.com","officeCountry":"Canada"}""", 2));
            Apply(app, Batch("""{"email":"avery@example.com","officeState":"Washington"}""", 3));
            Apply(app, Batch("""{"email":"avery@example.com"}""", 4));
            Assert.True(app.EditPersonText("avery@example.com", PersonTextField.OfficeNumber, "0009C"));
            Assert.True(Assert.Single(app.ArchivedPeople).Archived);
            Assert.Equal(archivedEvidence, Assert.Single(app.GetProfileTimeline("avery@example.com")!.Confirmations, e => e.Field == "archived"));
            Assert.Equal(png, app.GetPhoto("avery@example.com")!.Bytes.ToArray());
            Assert.Equal(note, Assert.Single(app.GetPersonNotes("avery@example.com")));
            var capture = Assert.Single(app.GetHistoricalTeamContexts("avery@example.com"));
            Apply(app, Batch("""{"email":"morgan@example.com","archived":true}""", 5));
            var invalid = app.PreviewImport(Batch("""{"email":"avery@example.com","archived":false}""", 6));
            Assert.False(invalid.CanApply);
            Assert.False(app.ApplyImport(invalid.Id));
            Assert.True(app.GetRelationships("avery@example.com")!.Person.Archived);
            Apply(app, Batch("""
                {"email":"avery@example.com","archived":false},
                {"email":"morgan@example.com","archived":false}
                """, 7));
            Assert.Empty(app.ArchivedPeople);
            Assert.Equal(capture.Id, Assert.Single(app.GetHistoricalTeamContexts("avery@example.com")).Id);
            Assert.Equal("Old Manager context", Assert.Single(app.GetInheritedTeamNotes("avery@example.com")).Note.Markdown);
            Assert.Equal("0009C", app.GetRelationships("avery@example.com")!.Person.OfficeNumber);
            Assert.Equal(png, app.GetPhoto("avery@example.com")!.Bytes.ToArray());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("\"archived\":true", "morgan@example.com", true)]
    [InlineData("\"managerEmail\":null", null, false)]
    [InlineData("\"managerEmail\":\"alex@example.com\"", "alex@example.com", false)]
    public void Manager_archival_requires_explicit_report_archival_clear_or_reassignment_without_changing_omitted_people(
        string reportPatch, string? expectedManager, bool expectedArchived)
    {
        using var app = Open();
        app.CreateTeamNote("morgan@example.com", "Manager", "Old Manager context");
        var omitted = app.GetRelationships("casey@example.com")!.Person;
        Apply(app, Batch($$"""
            {"email":"morgan@example.com","archived":true},
            {"email":"avery@example.com",{{reportPatch}}}
            """, 2));
        Assert.True(app.GetRelationships("morgan@example.com")!.Person.Archived);
        Assert.Equal(expectedArchived, app.GetRelationships("avery@example.com")!.Person.Archived);
        Assert.Equal(expectedManager, app.GetRelationships("avery@example.com")!.Person.ManagerEmail);
        Assert.Equal(omitted, app.GetRelationships("casey@example.com")!.Person);
        Assert.Equal(4, app.People.Count);
        Assert.Single(app.GetHistoricalTeamContexts("morgan@example.com"));
        var capture = Assert.Single(app.GetHistoricalTeamContexts("avery@example.com"));
        Assert.Equal("Old Manager context", Assert.Single(capture.TeamNotes).Markdown);
        Assert.Equal(expectedArchived ? "archived" : "managerEmail", Assert.Single(capture.Transitions).Change.Field);
    }

    [Fact]
    public void Root_archival_and_combined_move_archival_capture_once_while_archived_creation_and_reactivation_are_baselines()
    {
        using var app = Open();
        app.CreateTeamNote("morgan@example.com", "Manager", "Old context");
        Apply(app, Batch("""{"email":"avery@example.com","managerEmail":null,"archived":true}""", 2));
        var capture = Assert.Single(app.GetHistoricalTeamContexts("avery@example.com"));
        Assert.Equal(new[] { "managerEmail", "archived" }.Order(),
            capture.Transitions.Select(t => t.Change.Field).Order());
        Assert.Equal("Old context", Assert.Single(capture.TeamNotes).Markdown);
        Apply(app, Batch("""
            {"email":"root@example.com","displayName":"Root","managerEmail":null},
            {"email":"former@example.com","displayName":"Former","managerEmail":null,"archived":true}
            """, 3));
        Assert.Empty(app.GetHistoricalTeamContexts("former@example.com"));
        Assert.True(app.EditPersonArchived("root@example.com", true));
        var root = Assert.Single(app.GetHistoricalTeamContexts("root@example.com"));
        Assert.Empty(root.ReportingChain);
        Assert.Empty(root.TeamNotes);
        Assert.Equal("archived", Assert.Single(root.Transitions).Change.Field);
        Assert.True(app.EditPersonArchived("former@example.com", false));
        Assert.Empty(app.GetHistoricalTeamContexts("former@example.com"));
    }

    [Fact]
    public void Explicit_false_does_not_allow_archived_reporting_cycles_to_enter_the_current_org()
    {
        using var app = Open();
        Apply(app, Batch("""
            {"email":"avery@example.com","archived":true},
            {"email":"morgan@example.com","archived":true,"managerEmail":"avery@example.com"}
            """, 2));
        var before = app.People;
        var preview = app.PreviewImport(Batch("""
            {"email":"avery@example.com","archived":false},
            {"email":"morgan@example.com","archived":false}
            """, 3));
        Assert.False(preview.CanApply);
        Assert.Contains("cycle", string.Join("\n", preview.Errors));
        Assert.Equal(before, app.People);
        Assert.False(app.EditPersonArchived("avery@example.com", false));
        Assert.True(app.EditPersonManager("avery@example.com", null));
        Assert.True(app.EditPersonArchived("avery@example.com", false));
        Assert.True(app.EditPersonArchived("morgan@example.com", false));
        Assert.Equal("avery@example.com", app.GetRelationships("morgan@example.com")!.Person.ManagerEmail);
    }

    [Fact]
    public void Archival_invalidates_a_reviewed_import_and_the_view_model_notifies_the_archived_projection()
    {
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateInMemory());
        Assert.True(app.OpenWorkspace("fictitious-archival-notifications"));
        Apply(app, Batch("""{"email":"avery@example.com","displayName":"Avery","managerEmail":null}""", 1));
        var preview = app.PreviewImport(Batch("""{"email":"avery@example.com","officeCountry":"Canada"}""", 2));
        var notifications = new List<string?>();
        app.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.Contains(nameof(app.ArchivedPeople), notifications);
        Assert.Single(app.ArchivedPeople);
        Assert.Empty(app.ReportingRoots);
        Assert.False(app.ApplyImport(preview.Id));
        Assert.Null(app.GetRelationships("avery@example.com")!.Person.OfficeCountry);
    }

    [Fact]
    public void Archived_people_visibility_starts_collapsed_normalizes_at_zero_and_resets_on_reactivation_and_import()
    {
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateInMemory());
        Assert.True(app.OpenWorkspace("fictitious-archival-visibility"));
        Apply(app, Batch("""
            {"email":"alex@example.com","displayName":"Alex","managerEmail":null},
            {"email":"avery@example.com","displayName":"Avery","managerEmail":"alex@example.com"}
            """, 1));

        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        app.ShowArchivedPeople(true);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.Single(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // Active-person navigation leaves collapsed state unchanged; indirect navigation to an archived person auto-expands.
        Assert.True(app.NavigatePerson("alex@example.com"));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.NavigatePerson("avery@example.com"));
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        // Collapsing and re-navigating to the already-selected archived person auto-expands again.
        app.ShowArchivedPeople(false);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.NavigatePerson("avery@example.com"));
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        // Active-person navigation preserves expanded state as well.
        Assert.True(app.NavigatePerson("alex@example.com"));
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        // Manual reactivation of the last archived person normalizes ArchivedPeopleVisible to false.
        var notifications = new List<string?>();
        app.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
        Assert.True(app.EditPersonArchived("avery@example.com", false));
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.Contains(nameof(app.PeopleNavigation), notifications);

        // Subsequent 0 -> 1 archival stays collapsed.
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // Accepted Import reactivating the last archived person also normalizes to false.
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);
        Apply(app, Batch("""{"email":"avery@example.com","archived":false}""", 2));
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // Subsequent 0 -> 1 archival stays collapsed; search/history navigation still reveals archived person.
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        app.ChangePeopleQuery("avery");
        Assert.True(app.NavigateSearchResult(app.PeopleNavigation.HighlightedResult!));
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.NavigatePerson("alex@example.com"));
        app.ShowArchivedPeople(false);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.NavigateBack());
        Assert.Equal("avery@example.com", app.PeopleNavigation.SelectedEmail);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);
    }

    [Fact]
    public void Archived_people_projection_is_cached_and_search_and_note_notifications_do_not_query_archived_people()
    {
        using var inner = ApplicationWorkflow.CreateInMemory();
        var (proxy, spy) = ArchivedPeopleSpyProxy.Create(inner);
        using var app = new WorkspaceViewModel(proxy);
        Assert.True(app.OpenWorkspace("fictitious-archival-cache"));
        Apply(app, Batch("""
            {"email":"alex@example.com","displayName":"Alex","managerEmail":null},
            {"email":"avery@example.com","displayName":"Avery","managerEmail":"alex@example.com"}
            """, 1));
        Assert.True(app.EditPersonArchived("avery@example.com", true));

        var cached = inner.ArchivedPeople;
        Assert.Same(cached, inner.ArchivedPeople);
        var note = app.CreatePersonNote("alex@example.com", "Check-in", "Initial text")!;
        Assert.Same(cached, inner.ArchivedPeople);
        Assert.True(app.EditPersonNote(note.Id, "Check-in", "Updated text"));
        Assert.Same(cached, inner.ArchivedPeople);

        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        spy.ResetCount();
        var searchRequest = app.BeginPeopleSearch("a");
        Assert.True(app.PublishPeopleSearchResults(searchRequest, inner.SearchPeople("a")));
        app.MoveSearchHighlight(1);
        app.HighlightSearchResult(app.PeopleNavigation.HighlightedResult);
        app.ShowPeopleOverlay(true);
        app.ShowPeopleOverlay(false);
        Assert.True(app.EditPersonNote(note.Id, "Check-in", "Typed while disclosure expanded"));
        spy.RaiseWorkspaceChanged(WorkspaceChangedEventArgs.SynchronizationStatus);
        Assert.Equal(0, spy.ArchivedPeopleReads);

        Assert.True(inner.EditPersonArchived("avery@example.com", false));
        Assert.NotSame(cached, inner.ArchivedPeople);
        Assert.Empty(inner.ArchivedPeople);

        spy.RaiseWorkspaceChanged(WorkspaceChangedEventArgs.Workspace);
        Assert.Equal(1, spy.ArchivedPeopleReads);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
    }

    [Fact]
    public void Concurrent_archival_reset_preserves_navigation_updates_atomically()
    {
        using var inner = ApplicationWorkflow.CreateInMemory();
        var (proxy, spy) = ArchivedPeopleSpyProxy.Create(inner);
        using var app = new WorkspaceViewModel(proxy);
        Assert.True(app.OpenWorkspace("fictitious-archival-concurrent-reset"));
        Apply(app, Batch("""
            {"email":"alex@example.com","displayName":"Alex","managerEmail":null},
            {"email":"morgan@example.com","displayName":"Morgan","managerEmail":"alex@example.com"},
            {"email":"avery@example.com","displayName":"Avery","managerEmail":"alex@example.com"}
            """, 1));
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.True(app.NavigatePerson("alex@example.com"));
        app.ShowArchivedPeople(true);
        Assert.True(app.PeopleNavigation.ArchivedPeopleVisible);

        // Simulate background adoption reactivating the last Archived person, then a concurrent UI navigation
        // updating SelectedEmail and OverlayOpen while archival normalization is in flight.
        Assert.True(inner.EditPersonArchived("avery@example.com", false));
        var interleaved = false;
        spy.OnArchivedPeopleRead = () =>
        {
            if (interleaved) return;
            interleaved = true;
            Assert.True(app.NavigatePerson("morgan@example.com"));
            app.ShowPeopleOverlay(true);
        };

        spy.RaiseWorkspaceChanged(WorkspaceChangedEventArgs.Workspace);
        Assert.True(interleaved);
        Assert.Equal("morgan@example.com", app.PeopleNavigation.SelectedEmail);
        Assert.True(app.PeopleNavigation.OverlayOpen);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
    }

    [Fact]
    public void Concurrent_expansion_and_navigation_recheck_zero_archived_count_after_race()
    {
        using var inner = ApplicationWorkflow.CreateInMemory();
        var (proxy, spy) = ArchivedPeopleSpyProxy.Create(inner);
        using var app = new WorkspaceViewModel(proxy);
        Assert.True(app.OpenWorkspace("fictitious-archival-expansion-race"));
        Apply(app, Batch("""
            {"email":"alex@example.com","displayName":"Alex","managerEmail":null},
            {"email":"avery@example.com","displayName":"Avery","managerEmail":"alex@example.com"}
            """, 1));

        // 1. ShowArchivedPeople(true) reads stale count 1, then background sync reactivates the last
        // archived person and normalizes while ArchivedPeopleVisible is still false.
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        var racedShow = false;
        spy.OnAfterArchivedPeopleRead = () =>
        {
            if (racedShow) return;
            racedShow = true;
            Assert.True(inner.EditPersonArchived("avery@example.com", false));
            spy.RaiseWorkspaceChanged(WorkspaceChangedEventArgs.Workspace);
        };
        app.ShowArchivedPeople(true);
        spy.OnAfterArchivedPeopleRead = null;
        Assert.True(racedShow);
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // 2. NavigatePerson reads Archived == true right before background sync reactivates the last archived person.
        Assert.True(app.NavigatePerson("alex@example.com"));
        var racedNavigate = false;
        spy.ResetCount();
        spy.OnAfterGetRelationships = (email, result) =>
        {
            if (racedNavigate || !email.Equals("avery@example.com", StringComparison.OrdinalIgnoreCase) ||
                result?.Person.Archived != true ||
                !string.Equals(app.PeopleNavigation.SelectedEmail, "avery@example.com", StringComparison.OrdinalIgnoreCase))
                return;
            racedNavigate = true;
            Assert.True(inner.EditPersonArchived("avery@example.com", false));
            spy.RaiseWorkspaceChanged(WorkspaceChangedEventArgs.Workspace);
        };
        Assert.True(app.NavigatePerson("avery@example.com"));
        spy.OnAfterGetRelationships = null;
        Assert.True(racedNavigate);
        Assert.True(spy.ArchivedPeopleReads > 0);
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);

        // 3. NavigateSearchResult (CompletePersonBrowsing) reads Archived == true right before background reactivation.
        Assert.True(app.NavigatePerson("alex@example.com"));
        app.ChangePeopleQuery("avery");
        var searchMatch = app.PeopleNavigation.HighlightedResult!;
        Assert.NotNull(searchMatch);
        Assert.Equal("avery@example.com", searchMatch.Person.Email);
        var selectedGetRelationshipsCalls = 0;
        var racedSearch = false;
        spy.ResetCount();
        spy.OnAfterGetRelationships = (email, result) =>
        {
            if (racedSearch || !email.Equals("avery@example.com", StringComparison.OrdinalIgnoreCase) ||
                result?.Person.Archived != true ||
                !string.Equals(app.PeopleNavigation.SelectedEmail, "avery@example.com", StringComparison.OrdinalIgnoreCase))
                return;
            // First post-selection GetRelationships is ExpandPeoplePath; second is CompletePersonBrowsing's archived check.
            if (++selectedGetRelationshipsCalls < 2) return;
            racedSearch = true;
            Assert.True(inner.EditPersonArchived("avery@example.com", false));
            spy.RaiseWorkspaceChanged(WorkspaceChangedEventArgs.Workspace);
        };
        Assert.True(app.NavigateSearchResult(searchMatch));
        spy.OnAfterGetRelationships = null;
        Assert.True(racedSearch);
        Assert.True(spy.ArchivedPeopleReads > 0);
        Assert.Empty(app.ArchivedPeople);
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
        Assert.True(app.EditPersonArchived("avery@example.com", true));
        Assert.False(app.PeopleNavigation.ArchivedPeopleVisible);
    }

    private class ArchivedPeopleSpyProxy : DispatchProxy
    {
        private IApplicationWorkflow inner = null!;
        private EventHandler? workspaceChanged;
        private int archivedPeopleReads;
        public int ArchivedPeopleReads => Volatile.Read(ref archivedPeopleReads);
        public Action? OnArchivedPeopleRead { get; set; }
        public Action? OnAfterArchivedPeopleRead { get; set; }
        public Action<string, PersonRelationships?>? OnAfterGetRelationships { get; set; }

        public static (IApplicationWorkflow Proxy, ArchivedPeopleSpyProxy Spy) Create(IApplicationWorkflow inner)
        {
            var proxy = DispatchProxy.Create<IApplicationWorkflow, ArchivedPeopleSpyProxy>();
            var spy = (ArchivedPeopleSpyProxy)(object)proxy;
            spy.inner = inner;
            inner.WorkspaceChanged += spy.ForwardInnerWorkspaceChanged;
            return (proxy, spy);
        }

        public void ResetCount() => Interlocked.Exchange(ref archivedPeopleReads, 0);

        public void RaiseWorkspaceChanged(EventArgs args) => workspaceChanged?.Invoke(this, args);

        private void ForwardInnerWorkspaceChanged(object? sender, EventArgs args) => workspaceChanged?.Invoke(sender, args);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == "add_WorkspaceChanged")
            {
                workspaceChanged += (EventHandler)args![0]!;
                return null;
            }
            if (targetMethod.Name == "remove_WorkspaceChanged")
            {
                workspaceChanged -= (EventHandler)args![0]!;
                return null;
            }
            if (targetMethod.Name == $"get_{nameof(IApplicationWorkflow.ArchivedPeople)}")
            {
                Interlocked.Increment(ref archivedPeopleReads);
                OnArchivedPeopleRead?.Invoke();
                var archived = targetMethod.Invoke(inner, args);
                OnAfterArchivedPeopleRead?.Invoke();
                return archived;
            }
            if (targetMethod.Name == nameof(IDisposable.Dispose))
                inner.WorkspaceChanged -= ForwardInnerWorkspaceChanged;
            var result = targetMethod.Invoke(inner, args);
            if (targetMethod.Name == nameof(IApplicationWorkflow.GetRelationships) && args is [string email])
                OnAfterGetRelationships?.Invoke(email, result as PersonRelationships);
            return result;
        }
    }
}
