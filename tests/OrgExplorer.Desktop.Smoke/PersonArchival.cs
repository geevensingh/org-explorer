using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using OrgExplorer.TestFixtures;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void RunPersonArchivalFlow(string executable, string root)
    {
        Process? process = null;
        var workspace = Path.Combine(root, "archival-workspace");
        Directory.CreateDirectory(workspace);
        var producer = Path.Combine(root, "archival-producer");
        Directory.CreateDirectory(producer);
        CreatePhotoFixture(Path.Combine(producer, "avery.png"));
        var import = Path.Combine(producer, "archival.json");
        File.WriteAllText(import, """
            {"schemaVersion":1,"batchId":"12000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery","preferredName":"Ave","alias":"avery",
              "officeNumber":"007B","managerEmail":"morgan@example.com","photoPath":"avery.png"},
             {"email":"morgan@example.com","displayName":"Morgan","managerEmail":"casey@example.com"},
             {"email":"casey@example.com","displayName":"Casey","managerEmail":null},
             {"email":"alex@example.com","displayName":"Alex","managerEmail":null}]}
            """);
        try
        {
            process = Launch(executable);
            var window = Window(process);
            SetSettingsVisible(window, true);
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace);
            OpenImportView(window);
            Set(window, "ImportPath", import);
            ApplyReviewedHistoryImport(window);
            OpenPerson(window, "casey@example.com", "morgan@example.com");
            Click(window, "NewPersonNote");
            Set(window, "PersonNoteTitle", "Retained individual");
            Set(window, "PersonNoteMarkdown", "# Retained individual writing");
            AwaitLocalWorkIdle(window);
            Click(window, "NewTeamNote");
            Set(window, "TeamNoteTitle", "Retained owned Team note");
            Set(window, "TeamNoteMarkdown", "Owned Team writing");
            NavigateToManager(window, "morgan@example.com");
            AssertReportingStructure(window, "1 employee");
            Click(window, "NewTeamNote");
            Set(window, "TeamNoteTitle", "Manager context");
            Set(window, "TeamNoteMarkdown", "# Frozen Manager\nOriginal Manager writing");
            AwaitLocalWorkIdle(window);
            BeginProfileEditing(window);
            Set(window, "TeamNameEditor", "Platform");
            SaveProfileEditing(window);
            NavigateToManager(window, "casey@example.com");
            Click(window, "NewTeamNote");
            Set(window, "TeamNoteTitle", "Ancestor context");
            Set(window, "TeamNoteMarkdown", "# Frozen ancestor\nOriginal ancestor writing");
            OpenPerson(window, "casey@example.com", "morgan@example.com");
            NavigateToManager(window, "morgan@example.com");
            BeginProfileEditing(window);
            Set(window, "OfficeNumber", "0011");
            RequestPersonArchival(window, archived: true, confirmed: false);
            Await(() => Status(window).Contains("canceled"));
            AssertValue(window, "OfficeNumber", "0011");
            AssertArchivalOwner(window, "morgan@example.com", archived: false);
            RequestPersonArchival(window, archived: true);
            Click(ProfileLeaveWindow(window), "StayOnProfile");
            Await(() => Status(window).StartsWith("Navigation blocked:"));
            AssertValue(window, "OfficeNumber", "0011");
            AssertArchivalOwner(window, "morgan@example.com", archived: false);
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                RequestPersonArchival(window, archived: true);
                Click(ProfileLeaveWindow(window), "SaveProfileBeforeLeaving");
                Await(() => IsSmokeRejectedSave(Status(window), Find(window, "OperationalNotice").Current.ItemStatus) &&
                    Activity(window).Contains("browsing remains available", StringComparison.Ordinal) &&
                    window.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "ProfileLeaveDecision")) is null);
                AssertValue(window, "OfficeNumber", "0011");
                AssertArchivalOwner(window, "morgan@example.com", archived: false);
            }
            ReconcileSmokeLocalSaves(window);
            RequestPersonArchival(window, archived: true);
            Click(ProfileLeaveWindow(window), "SaveProfileBeforeLeaving");
            Await(() => Status(window).Contains("avery@example.com.managerEmail"));
            AssertProfileValue(window, "OfficeNumber", "0011");
            if (HasArchivedIdentity(window) ||
                !Status(window).Contains("No cascade"))
                throw new InvalidOperationException("In-app Manager archival did not visibly reject inconsistent active reports.");

            OpenPerson(window, "casey@example.com", "morgan@example.com");
            SelectNote(window, "Retained individual");
            SelectTab(window, "PersonNoteEditTab");
            Set(window, "PersonNoteTitle", "");
            Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
            BeginProfileEditing(window);
            Set(window, "OfficeCountry", "Discard this profile only");
            RequestPersonArchival(window, archived: true);
            Click(ProfileLeaveWindow(window), "DiscardProfileBeforeLeaving");
            Await(() => Status(window).StartsWith("Navigation blocked:") &&
                Status(window).Contains("Person note"));
            AssertValue(window, "PersonNoteTitle", "");
            AssertArchivalOwner(window, "avery@example.com", archived: false);
            Click(window, "DiscardPersonNoteDraft");
            AwaitLocalWorkIdle(window);
            BeginProfileEditing(window);
            Set(window, "OfficeCountry", "Discard before archival");
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                RequestPersonArchival(window, archived: true);
                Click(ProfileLeaveWindow(window), "DiscardProfileBeforeLeaving");
                Await(() => Status(window).Contains("NOT saved"));
                AssertProfileValue(window, "OfficeCountry", "");
                if (HasArchivedIdentity(window))
                    throw new InvalidOperationException("Failed archival falsely published an Archived profile.");
                AssertPhotoVisible(window);
                Click(window, "NavigateManager");
                Await(() => Find(window, "Email").Current.Name == "morgan@example.com");
                SelectTreePerson(window, "avery@example.com", PersonSelection.Mode.Recovery);
                if (HasArchivedIdentity(window))
                    throw new InvalidOperationException("Browsing changed a failed archival into a committed profile.");
                process.CloseMainWindow();
                Await(() => ExitDecisionVisible(window) && Find(window, "ExitRisk").Current.Name.Contains("may be lost"));
                if (process.HasExited) throw new InvalidOperationException("Failed archival allowed unsafe closing.");
                Click(window, "CancelExit");
                Await(() => !ExitDecisionVisible(window));
            }
            ReconcileSmokeLocalSaves(window);
            Click(window, "RetryProfileSave");
            Await(() => Find(window, "PersonArchivalStatus").Current.Name.StartsWith("Archived"));
            AssertPersonCategory(window, null);
            AssertProfileHeadingTabOrder(window, expectCategoryBadge: false);
            AssertTeamNameReading(window, null);
            AssertReportingStructure(window, null);
            AssertPhotoVisible(window);
            AssertPreferredNameReading(window, "Ave (Avery)", "Edit");
            AssertProfileValue(window, "OfficeNumber", "007B");
            AssertNoteView(window, "Person", editing: false);
            if (!ReadingText(window).Contains("Retained individual writing"))
                throw new InvalidOperationException("Archival lost retained Person-note reading.");
            SelectTeamNote(window, "Retained owned Team note");
            AssertNoteView(window, "Team", editing: false);
            if (!TeamReadingText(window).Contains("Owned Team writing"))
                throw new InvalidOperationException("Archival lost owned Team-note reading.");
            ExpandHistory(window);
            if (!Find(window, "TeamNoteReview").Current.Name.Contains("Needs review") ||
                !HistoricalReadingText(window).Contains("Archival closure") ||
                !HistoricalEvidenceText(window).Contains("Archival closure") ||
                CurrentReadingText(window).Contains("Original Manager writing"))
                throw new InvalidOperationException("Archival did not close current context and retain owned/frozen writing.");
            AssertAbsentFromCurrentTree(window, "avery@example.com");
            var frozen = HistoricalReadingText(window);
            if (!frozen.Contains("Original Manager writing") || !frozen.Contains("Original ancestor writing"))
                throw new InvalidOperationException("Archival did not freeze every ancestor's known writing.");
            ClosePublishedWorkspace(process, workspace);
            Directory.Delete(producer, true);

            process = Launch(executable);
            window = Window(process);
            AwaitUnavailableView(window, workspace, "alex@example.com");
            EnsurePeopleBrowsing(window);
            ((TogglePattern)Find(window, "ShowArchivedPeople").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            SelectArchivedPerson(window, "avery@example.com");
            AssertPersonCategory(window, null);
            AssertProfileHeadingTabOrder(window, expectCategoryBadge: false);
            AssertTeamNameReading(window, null);
            AssertPhotoVisible(window);
            AssertProfileValue(window, "Alias", "avery");
            AssertProfileValue(window, "OfficeNumber", "007B");
            SelectNote(window, "Retained individual");
            SelectTab(window, "PersonNoteEditTab");
            AssertValue(window, "PersonNoteMarkdown", "# Retained individual writing");
            SelectTeamNote(window, "Retained owned Team note");
            SelectTab(window, "TeamNoteEditTab");
            AssertValue(window, "TeamNoteMarkdown", "Owned Team writing");
            if (HistoricalReadingText(window) != frozen)
                throw new InvalidOperationException("Archived-profile reopening lost frozen context.");
            Set(window, "PersonNoteTitle", "");
            Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
            SelectTreePerson(window, "casey@example.com", PersonSelection.Mode.Recovery);
            SelectArchivedPerson(window, "avery@example.com", allowPendingLocalWork: true);
            SelectTab(window, "PersonNoteEditTab");
            if (Value(window, "PersonNoteTitle") != "")
                throw new InvalidOperationException("Archived-profile browsing discarded an unsaved retained-note draft.");
            AssertSelectionMatchesProfile(window);
            AssertPersonCategory(window, null);
            Click(window, "DiscardPersonNoteDraft");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Retained individual");
            SelectTab(window, "PersonNoteReadTab");
            AssertNoteView(window, "Person", editing: false);
            NavigateToManager(window, "morgan@example.com");
            AssertTeamNameReading(window, null);
            AssertReportingStructure(window, null);
            BeginProfileEditing(window);
            if (IsVisible(window, "TeamNameEditor"))
                throw new InvalidOperationException("A manager with only archived reports can edit a dormant Team name.");
            CancelProfileEditing(window);
            SelectTeamNote(window, "Manager context");
            SelectTab(window, "TeamNoteEditTab");
            Set(window, "TeamNoteMarkdown", "# Later Manager\nLater Manager writing");
            SelectArchivedPerson(window, "avery@example.com");
            AssertSelectionMatchesProfile(window);
            if (HistoricalReadingText(window) != frozen)
                throw new InvalidOperationException("Later edits rewrote archived history.");
            RequestPersonArchival(window, archived: false, confirmed: false);
            Await(() => Status(window).Contains("canceled"));
            AssertArchivalOwner(window, "avery@example.com", archived: true);
            if (HistoricalReadingText(window) != frozen)
                throw new InvalidOperationException("Canceled reactivation changed retained history.");
            BeginProfileEditing(window);
            if (IsVisible(window, "TeamNameEditor"))
                throw new InvalidOperationException("An Archived person has a Team-name editing action.");
            Set(window, "OfficeCountry", "France");
            RequestPersonArchival(window, archived: false);
            Click(ProfileLeaveWindow(window), "SaveProfileBeforeLeaving");
            Await(() => !HasArchivedIdentity(window));
            AssertPersonCategory(window, null);
            AssertProfileValue(window, "OfficeCountry", "France");
            OpenPerson(window, "casey@example.com", "morgan@example.com");
            AssertPhotoVisible(window);
            if (!CurrentReadingText(window).Contains("Later Manager writing") ||
                HistoricalReadingText(window) != frozen)
                throw new InvalidOperationException("Reactivation mixed frozen writing into current context.");
            NavigateToManager(window, "morgan@example.com");
            AssertTeamNameReading(window, "Platform");
            AssertReportingStructure(window, "1 employee");
            OpenPerson(window, "casey@example.com", "morgan@example.com");

            BeginProfileEditing(window);
            SelectManagerChoice(window, "(explicit no-Manager — clear relationship)");
            Click(window, "ApplyManagerChange");
            SaveProfileEditing(window);
            if (Find(window, "NavigateManager").Current.Name != "—" || Find(window, "NavigateManager").Current.IsEnabled)
                throw new InvalidOperationException("Explicit in-app Manager clear was not applied.");
            if (CurrentReadingText(window).Contains("Later Manager writing"))
                throw new InvalidOperationException("Cleared Manager relationship retained current inheritance.");
            AssertPhotoVisible(window);
            ClosePublishedWorkspace(process, workspace);
            Console.WriteLine("PASS: actual WPF Person More/confirmation, draft decisions, archive/filter/reopen/reactivate, retained context, Manager clear, failed-save retry and safe close.");
        }
        finally
        {
            if (process is not null) StopApplication(process);
        }
    }

    private static void RequestPersonArchival(AutomationElement window, bool archived, bool confirmed = true)
    {
        if (Find(window, "ProfileScroll").TryGetCurrentPattern(ScrollPattern.Pattern, out var scrolling))
            ((ScrollPattern)scrolling).SetScrollPercent(ScrollPattern.NoScroll, 0);
        var more = Find(window, "PersonMore", ControlType.MenuItem);
        ControlReadiness.AwaitPattern(() => more, control => control.Current.IsEnabled && !control.Current.IsOffscreen,
            control => (ExpandCollapsePattern)control.GetCurrentPattern(ExpandCollapsePattern.Pattern), Await).Expand();
        AutomationElement? action = null;
        var id = archived ? "ArchivePerson" : "ReactivatePerson";
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, id),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem));
        Await(() => (action = more.FindFirst(TreeScope.Descendants, condition) ??
            AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(condition,
                new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId)))) is not null &&
            !action.Current.IsOffscreen && action.Current.IsEnabled);
        var opposite = more.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, archived ? "ReactivatePerson" : "ArchivePerson"));
        if (opposite is not null && !opposite.Current.IsOffscreen)
            throw new InvalidOperationException("Person More exposed the opposite archival action.");
        ((InvokePattern)action!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        AutomationElement? dialog = null;
        Await(() => (dialog = window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "PersonArchivalConfirmation")))) is not null);
        if (!dialog!.Current.Name.Contains(archived ? "Archive" : "Reactivate"))
            throw new InvalidOperationException("Person archival confirmation did not identify the action.");
        Click(dialog, confirmed ? "ConfirmPersonArchival" : "CancelPersonArchival");
    }

    private static void AssertArchivalOwner(AutomationElement window, string email, bool archived)
    {
        if (Find(window, "Email").Current.Name != email ||
            HasArchivedIdentity(window) != archived)
            throw new InvalidOperationException("The archival action changed the retained owner or durable state unexpectedly.");
        AssertSelectionMatchesProfile(window);
    }

    private static bool HasArchivedIdentity(AutomationElement window) =>
        window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "PersonArchivalStatus")) is { } status &&
        status.Current.Name.StartsWith("Archived", StringComparison.Ordinal);

    private static void SelectArchivedPerson(AutomationElement window, string email, bool allowPendingLocalWork = false)
    {
        if (!allowPendingLocalWork) AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        AutomationElement? person = null;
        Await(() => (person = Find(window, "ArchivedPeople").FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, email))) is not null);
        ((SelectionItemPattern)person!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Await(() => Find(window, "Email").Current.Name == email);
    }

    private static void AssertAbsentFromCurrentTree(AutomationElement window, string email)
    {
        if (Find(window, "People").FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, email)) is not null)
            throw new InvalidOperationException("Archived Person remained in the ordinary current tree.");
    }

    private static void SelectManagerChoice(AutomationElement window, string label)
    {
        var combo = Find(window, "ManagerChoice");
        if (Find(window, "ProfileScroll").TryGetCurrentPattern(ScrollPattern.Pattern, out var scrolling))
            ((ScrollPattern)scrolling).SetScrollPercent(ScrollPattern.NoScroll, 0);
        combo.SetFocus();
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement? choice = null;
        var condition = new AndCondition(new PropertyCondition(AutomationElement.NameProperty, label),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
        Await(() => (choice = combo.FindFirst(TreeScope.Descendants, condition) ??
            AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(condition,
                new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId)))) is not null);
        ((SelectionItemPattern)choice!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    private static void AssertSelectionMatchesProfile(AutomationElement window)
    {
        var overlayClosed = IsVisible(window, "OpenPeople") && !IsVisible(window, "PeopleNavigation");
        if (overlayClosed) Click(window, "OpenPeople");
        var email = Find(window, "Email").Current.Name;
        var query = Value(window, "SearchQuery");
        try
        {
            var searching = IsVisible(window, "SearchResults");
            var heading = Find(window, "ProfileHeading").Current.Name;
            AssertOrdinaryNavigationSelection(email, searching,
                () => ((TogglePattern)Find(window, "ShowArchivedPeople")
                    .GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On,
                list => Find(window, list).FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                    .Where(element => element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selected) &&
                        ((SelectionItemPattern)selected).Current.IsSelected)
                    .Select(element => list == "SearchResults"
                        ? OrdinarySearchSelectionIdentity(element.Current.Name, heading, email) : element.Current.AutomationId));
            if (Find(window, "Email").Current.Name != email || Value(window, "SearchQuery") != query)
                throw new InvalidOperationException("Selection observation changed the displayed Person or exact search query.");
        }
        finally
        {
            if (overlayClosed)
            {
                Click(window, "OpenPeople");
                Await(() => !IsVisible(window, "PeopleNavigation"));
            }
        }
    }
}
