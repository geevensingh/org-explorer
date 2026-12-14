using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Automation;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void AssertPersonHistoryChrome(AutomationElement window)
    {
        var controls = ControlReadiness.AwaitControl(
            () => ControlObservation.Capture(window, "PersonBack", "PersonForward", "SearchQuery"),
            current => current.Contains("PersonBack") && current.Contains("PersonForward") && current.Contains("SearchQuery"), Await);
        var back = controls.Bounds("PersonBack");
        var forward = controls.Bounds("PersonForward");
        var query = controls.Bounds("SearchQuery");
        if (back.Width <= 0 || forward.Width <= 0 || back.Right > forward.Left ||
            forward.Right > query.Left || query.Left - forward.Right > 16 ||
            Math.Abs(back.Top - query.Top) > 2 || Math.Abs(forward.Top - query.Top) > 2 ||
            controls["PersonBack"].Cached.Name != "Back" || controls["PersonForward"].Cached.Name != "Forward")
            throw new InvalidOperationException($"Person history arrows must remain labelled, visible and immediately beside search: back={back}, forward={forward}, query={query}.");
    }

    private static void ClickPersonHistory(AutomationElement window, bool forward, string email)
    {
        var id = forward ? "PersonForward" : "PersonBack";
        PrimaryClick(() =>
        {
            var arrow = Find(window, id);
            if (!arrow.Current.IsKeyboardFocusable)
                throw new InvalidOperationException($"{id} is not a keyboard-accessible history command.");
            return arrow;
        });
        Await(() => CurrentPersonEmail(window) == email && Value(window, "SearchQuery") == "");
        AssertSelectionMatchesProfile(window);
    }

    private static void MousePersonHistory(AutomationElement window, Func<AutomationElement> target,
        bool forward, string email, bool browsing = true)
    {
        var point = AwaitClickablePoint(target);
        using (HarnessRuntime.Measure(HarnessRuntime.Work.NativeInvoke))
        {
            if (!SetCursorPos((int)point.X, (int)point.Y))
                throw new InvalidOperationException("The hosted desktop could not position the Person history pointer.");
            var button = forward ? 2u : 1u;
            mouse_event(0x80, 0, 0, button, 0);
            mouse_event(0x100, 0, 0, button, 0);
        }
        ControlReadiness.AwaitMousePersonHistory(browsing, email, () => ObservePersonIdentity(window),
            () => Value(window, "SearchQuery"), () => !target().Current.IsOffscreen, Await);
        if (browsing) AssertSelectionMatchesProfile(window);
    }

    private static void FocusControl(Func<AutomationElement> target)
    {
        var control = target();
        control.SetFocus();
        Await(() =>
        {
            var current = target();
            return current.Current.HasKeyboardFocus ||
                current.FindFirst(TreeScope.Subtree,
                    new PropertyCondition(AutomationElement.HasKeyboardFocusProperty, true)) is not null;
        });
    }

    private static void PressKeyChord(byte modifier, byte key, bool repeat = false)
    {
        const uint extended = 0x0001;
        const uint keyUp = 0x0002;
        var flags = key is 0x25 or 0x27 ? extended : 0u;
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NativeInvoke);
        keybd_event(modifier, 0, 0, 0);
        try
        {
            keybd_event(key, 0, flags, 0);
            if (repeat) keybd_event(key, 0, flags, 0);
            keybd_event(key, 0, flags | keyUp, 0);
        }
        finally
        {
            keybd_event(modifier, 0, keyUp, 0);
        }
    }

    private static void KeyboardPersonHistory(AutomationElement window, Func<AutomationElement> focusTarget,
        bool forward, string email, bool browsing = true, bool repeat = false)
    {
        FocusControl(focusTarget);
        PressKeyChord(0x12, forward ? (byte)0x27 : (byte)0x25, repeat);
        ControlReadiness.AwaitMousePersonHistory(browsing, email, () => ObservePersonIdentity(window),
            () => Value(window, "SearchQuery"), () => !focusTarget().Current.IsOffscreen, Await);
        if (browsing) AssertSelectionMatchesProfile(window);
    }

    private static void AssertSearchShortcut(AutomationElement window, Func<AutomationElement> focusTarget,
        byte key, string expectedQuery)
    {
        Set(window, "SearchQuery", expectedQuery);
        Await(() => Value(window, "SearchQuery") == expectedQuery);
        FocusControl(focusTarget);
        if (Find(window, "SearchQuery").Current.HasKeyboardFocus)
            throw new InvalidOperationException("Expected keyboard focus to leave SearchQuery before invoking the search shortcut.");
        PressKeyChord(0x11, key);
        Await(() =>
        {
            var field = Find(window, "SearchQuery");
            if (!field.Current.HasKeyboardFocus || Value(window, "SearchQuery") != expectedQuery) return false;
            var selection = ((TextPattern)field.GetCurrentPattern(TextPattern.Pattern)).GetSelection();
            return selection.Length == 1 && selection[0].GetText(-1) == expectedQuery;
        });
        PressCopyKey(0x1B);
        Await(() => Value(window, "SearchQuery") == "" && Find(window, "SearchQuery").Current.HasKeyboardFocus);
    }

    private static void AssertRetainedPersonHistory(AutomationElement window, string email)
    {
        Await(() =>
        {
            var controls = ControlObservation.Capture(window, "Email", "PersonBack", "PersonForward");
            return controls.Contains("Email") && controls.Contains("PersonBack") && controls.Contains("PersonForward") &&
                controls["Email"].Cached.Name == email &&
                controls["PersonBack"].Cached.IsEnabled && !controls["PersonForward"].Cached.IsEnabled &&
                Value(window, "SearchQuery") == "";
        });
        AssertSelectionMatchesProfile(window);
    }

    private static void AssertPersonHistoryArrows(AutomationElement window)
    {
        AssertPersonHistoryChrome(window);
        AssertPersonHistoryState(window, back: false, forward: false);
        QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:");
        NavigateToManager(window, "morgan@example.com");
        ClickPersonHistory(window, forward: false, "avery@example.com");
        ClickPersonHistory(window, forward: false, "alex@example.com");
        AssertPersonHistoryState(window, back: false, forward: true);
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "alex@example.com");
        ClickPersonHistory(window, forward: true, "avery@example.com");
        ClickPersonHistory(window, forward: true, "morgan@example.com");
        AssertPersonHistoryState(window, back: true, forward: false);
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "morgan@example.com");
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "avery@example.com");
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "alex@example.com");
        AssertPersonHistoryState(window, back: false, forward: true);
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "avery@example.com");
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "morgan@example.com");
        KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "avery@example.com", repeat: true);
        AssertPersonHistoryState(window, back: true, forward: true);
        KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "alex@example.com");
        AssertPersonHistoryState(window, back: false, forward: true);
        KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "alex@example.com");
        AssertPersonHistoryState(window, back: false, forward: true);
        KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "avery@example.com", repeat: true);
        AssertPersonHistoryState(window, back: true, forward: true);
        KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "morgan@example.com");
        AssertPersonHistoryState(window, back: true, forward: false);
        KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "morgan@example.com");
        AssertPersonHistoryState(window, back: true, forward: false);
        ClickPersonHistory(window, forward: false, "avery@example.com");
        SelectTreePerson(window, "alex@example.com");
        AssertPersonHistoryState(window, back: true, forward: false);
        ControlReadiness.AssertExcludedMousePersonHistory(
            forward =>
            {
                SetSettingsVisible(window, true);
                AssertPersonHistoryState(window, back: false, forward: false);
                MousePersonHistory(window, () => Find(window, "WorkspacePath"), forward, "alex@example.com", browsing: false);
                KeyboardPersonHistory(window, () => Find(window, "WorkspacePath"), forward, "alex@example.com", browsing: false);
            },
            () => SetSettingsVisible(window, false),
            () => AssertRetainedPersonHistory(window, "alex@example.com"));
        ControlReadiness.AssertExcludedMousePersonHistory(
            forward =>
            {
                OpenImportView(window);
                MousePersonHistory(window, () => Find(window, "ImportPath"), forward, "alex@example.com", browsing: false);
                KeyboardPersonHistory(window, () => Find(window, "ImportPath"), forward, "alex@example.com", browsing: false);
            },
            () => ReturnToPeople(window),
            () => AssertRetainedPersonHistory(window, "alex@example.com"));
        BeginProfileEditing(window);
        Set(window, "OfficeNumber", "Mouse-retained profile writing");
        Find(window, "OfficeNumber").SetFocus();
        MousePersonHistory(window, () => Find(window, "OfficeNumber"), forward: false, "avery@example.com");
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "alex@example.com");
        AssertValue(window, "OfficeNumber", "Mouse-retained profile writing");
        ControlReadiness.AssertExcludedMousePersonHistory(
            forward =>
            {
                SetSettingsVisible(window, true);
                Click(window, "OpenImport");
                var dialog = ProfileLeaveWindow(window);
                MousePersonHistory(window, () => Find(dialog, "StayOnProfile"), forward, "alex@example.com", browsing: false);
                KeyboardPersonHistory(window, () => Find(dialog, "StayOnProfile"), forward, "alex@example.com", browsing: false);
                if (!forward)
                {
                    FocusControl(() => Find(dialog, "StayOnProfile"));
                    PressKeyChord(0x11, 0x46);
                    Await(() => !Find(dialog, "StayOnProfile").Current.IsOffscreen &&
                        Find(dialog, "StayOnProfile").Current.HasKeyboardFocus);
                }
            },
            () => Click(ProfileLeaveWindow(window), "StayOnProfile"),
            () =>
            {
                Await(() => Status(window).StartsWith("Navigation blocked:"));
                AssertImportHidden(window);
                AssertRetainedPersonHistory(window, "alex@example.com");
                AssertValue(window, "OfficeNumber", "Mouse-retained profile writing");
            });
        Find(window, "OfficeNumber").SetFocus();
        MousePersonHistory(window, () => Find(window, "OfficeNumber"), forward: false, "avery@example.com");
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "alex@example.com");
        AssertValue(window, "OfficeNumber", "Mouse-retained profile writing");
        KeyboardPersonHistory(window, () => Find(window, "OfficeNumber"), forward: false, "avery@example.com");
        KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "alex@example.com");
        AssertValue(window, "OfficeNumber", "Mouse-retained profile writing");
        CancelProfileEditing(window);
        CaptureVisualEvidence(window, "search-person-history-arrows");
    }

    private static void AssertPersonHistoryState(AutomationElement window, bool back, bool forward) =>
        ControlReadiness.AssertPersonHistoryState(() =>
        {
            var controls = ControlObservation.Capture(window, "PersonBack", "PersonForward");
            return (controls.Contains("PersonBack") ? controls["PersonBack"].Cached.IsEnabled : null,
                controls.Contains("PersonForward") ? controls["PersonForward"].Cached.IsEnabled : null);
        }, back, forward, Await);

    private static void RunSearchFavoriteFlow(string executable, string root, bool responsive = false)
    {
        Process? process = null;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var remote = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/never-load";
        var workspace = Path.Combine(root, "search-workspace");
        Directory.CreateDirectory(workspace);
        var import = Path.Combine(root, "search-import.json");
        if (responsive) CreatePhotoFixture(Path.Combine(root, "avery.png"));
        File.WriteAllText(import, SearchImport(SearchBrowsingPeople(responsive, photo: responsive), 1));
        try
        {
            process = Launch(executable);
            var window = Window(process);
            AssertAutomaticRefreshSearch(window, root, responsive);
            SetSettingsVisible(window, true);
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace);
            if (responsive) ResizeWindow(window, 700, 500);
            Set(window, "SearchQuery", "browse");
            OpenImportView(window);
            Set(window, "ImportPath", import);
            Click(window, "PreviewImport");
            Await(() => Find(window, "ApplyImport").Current.IsEnabled);
            Click(window, "ApplyImport");
            Await(() => Status(window).Contains("applied"));
            AssertAutomaticImportContext(window, Path.Combine(root, "app-settings", "workspace-settings.json"));
            ReturnToPeople(window);
            if (responsive) Click(window, "OpenPeople");
            Find(window, "SearchQuery").SetFocus();
            Await(() => CurrentPersonEmail(window) == "alex@example.com" && Value(window, "SearchQuery") == "browse" &&
                Find(window, "SearchCount").Current.Name == "People found: 40 — local profiles and notes");
            AssertQueryHighlight(window, "browse01@example.com");
            if (CurrentPersonEmail(window) != "alex@example.com")
                throw new InvalidOperationException("Automatic selection activated a search highlight.");
            Set(window, "SearchQuery", "");
            AssertSelectedPeopleRow(window, "alex@example.com");
            AssertPersonHistoryArrows(window);
            if (responsive)
            {
                ResizeWindow(window, 1100, 900);
                AssertSelectedPeopleRow(window, "alex@example.com");
                AssertPersonHistoryChrome(window);
            }
            BeginProfileEditing(window);
            Set(window, "OfficeNumber", "Shortcut-retained profile writing");
            AssertSearchShortcut(window, () => Find(window, "OfficeNumber"), 0x46, "avery");
            AssertSearchShortcut(window, () => Find(window, "OfficeNumber"), 0x4B, "morgan");
            AssertValue(window, "OfficeNumber", "Shortcut-retained profile writing");
            CancelProfileEditing(window);

            QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:");
            Await(() => Find(window, "ProfileHeading").Current.Name == "Ave Preferred (Avery Directory)");
            AssertGroupedSearchResults(window);
            Await(() => Find(window, "OfficeNumberValue").Current.Name == "007B");
            if (window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "SearchContext")) is not null)
                throw new InvalidOperationException("Person search retained a duplicate generic inspector.");
            CaptureVisualEvidence(window, "search-grouped-person-profile");
            AssertMouseSearchActivation(window);
            if (responsive)
            {
                AssertLongAndMissingFacts(window, workspace);
                AssertResponsiveOwnedTeamName(window, import);
            }
            Click(window, "NewPersonNote");
            Set(window, "PersonNoteTitle", "Individual context");
            Set(window, "PersonNoteMarkdown", $"# Orchid\nPrivate Person writing\n![remote]({remote}/image.png)\n<script>fetch('{remote}')</script>" +
                (responsive ? "\n\n" + SearchBrowsingParagraphs() : ""));
            AwaitLocalWorkIdle(window);
            AssertSearchShortcut(window, () => Find(window, "PersonNoteMarkdown"), 0x4B, "orchid");
            Find(window, "PersonNoteMarkdown").SetFocus();
            MousePersonHistory(window, () => Find(window, "PersonNoteMarkdown"), forward: false,
                responsive ? "alex@example.com" : "morgan@example.com");
            MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "avery@example.com");
            AssertNoteView(window, "Person", editing: false);
            QueryAndSelect(window, "orchid", "avery@example.com", "Current", "Person note");
            AssertSearchReading(window, "Private Person writing");
            AssertSearchReading(window, "Image not loaded");
            AssertNoteView(window, "Person", editing: false);
            CaptureVisualEvidence(window, "search-ordinary-person-note-read");
            AssertSearchShortcut(window, () => Find(window, "PersonNoteReading"), 0x46, "orchid");
            SelectTab(window, "PersonNoteEditTab");
            KeyboardPersonHistory(window, () => Find(window, "PersonNoteMarkdown"), forward: false,
                responsive ? "alex@example.com" : "morgan@example.com");
            KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "avery@example.com");
            AssertNoteView(window, "Person", editing: false);
            AssertSearchReading(window, "Private Person writing");
            AssertQueryKeyboardNavigation(window, responsive);
            double? peopleBalance = null;
            if (responsive)
            {
                peopleBalance = AssertAdaptiveWorkspace(window);
                CapturePeopleWidthBoundary(window, workspace, peopleBalance.Value, "people-width-original-preference");
                AssertSearchBrowsingRestoration(window, workspace);
            }
            if (Find(window, "PersonNoteHeading").Current.Name != "Individual context")
                throw new InvalidOperationException("Search did not open the saved Person note for reading.");
            Click(window, "ArchivePersonNote");
            QueryAndSelect(window, "Individual context", "avery@example.com", "Archived note — not current writing", "Person note");
            ExpandOtherPersonNotes(window);
            var archivedNotes = (TogglePattern)Find(window, "ShowArchivedPersonNotes").GetCurrentPattern(TogglePattern.Pattern);
            if (archivedNotes.Current.ToggleState != ToggleState.On) archivedNotes.Toggle();
            SelectNote(window, "Individual context");
            AssertSearchReading(window, "Private Person writing");
            if (((TogglePattern)Find(window, "ShowArchivedPersonNotes").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState != ToggleState.On)
                throw new InvalidOperationException("Ordinary Other notes access did not open the retained note.");
            Click(window, "ArchivePersonNote");
            NavigateToManager(window, "morgan@example.com");
            Click(window, "NewTeamNote");
            Set(window, "TeamNoteTitle", "Former team");
            Set(window, "TeamNoteMarkdown", $"# Cedar\nFormer Team writing\n![remote]({remote}/team.png)");
            AwaitLocalWorkIdle(window);
            Find(window, "TeamNoteMarkdown").SetFocus();
            MousePersonHistory(window, () => Find(window, "TeamNoteMarkdown"), forward: false, "avery@example.com");
            MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "morgan@example.com");
            AssertNoteView(window, "Team", editing: false);
            AssertSearchReading(window, "Former Team writing", readingId: "TeamNoteReading");
            QueryAndSelect(window, "cedar", "avery@example.com", "Current", "Inherited Team note", "morgan@example.com");
            ExpandCurrentTeamContext(window);
            AssertSearchReading(window, "Former Team writing", readingId: "InheritedTeamReading");
            CaptureVisualEvidence(window, "search-current-inherited-note");
            SelectTreePerson(window, "alex@example.com");
            Click(window, "NewTeamNote");
            Set(window, "TeamNoteTitle", "Current team");
            Set(window, "TeamNoteMarkdown", "# Pine\nNew current Team writing");

            QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:");
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Click(window, "ToggleFavorite");
                Await(() => Status(window).Contains("NOT saved"));
                if (Find(window, "FavoriteStatus").Current.Name.StartsWith("Marked"))
                    throw new InvalidOperationException("Failed favorite save falsely showed a saved star.");
                QueryAndSelect(window, "alex@example", "alex@example.com", "Current", "Profile:", allowPendingLocalWork: true);
                QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:", allowPendingLocalWork: true);
                if (Find(window, "FavoriteStatus").Current.Name.StartsWith("Marked"))
                    throw new InvalidOperationException("Browsing fabricated a committed favorite action.");
                CaptureVisualEvidence(window, "search-rejected-favorite-writing-retained");
                ControlReadiness.AssertExcludedMousePersonHistory(
                    forward =>
                    {
                        process.CloseMainWindow();
                        Await(() => ExitDecisionVisible(window) && Find(window, "ExitRisk").Current.Name.Contains("may be lost"));
                        MousePersonHistory(window, () => Find(window, "CancelExit"), forward, "avery@example.com", browsing: false);
                        KeyboardPersonHistory(window, () => Find(window, "CancelExit"), forward, "avery@example.com", browsing: false);
                        if (!forward)
                        {
                            FocusControl(() => Find(window, "CancelExit"));
                            PressKeyChord(0x11, 0x46);
                            PressCopyKey(0x1B);
                            Await(() => ExitDecisionVisible(window) && !Find(window, "SearchQuery").Current.HasKeyboardFocus);
                        }
                        if (!ExitDecisionVisible(window) || Find(window, "FavoriteStatus").Current.Name.StartsWith("Marked"))
                            throw new InvalidOperationException("History or keyboard shortcuts bypassed the exit decision or submitted failed Favorite writing.");
                    },
                    () => Click(window, "CancelExit"),
                    () =>
                    {
                        Await(() => !ExitDecisionVisible(window));
                        AssertRetainedPersonHistory(window, "avery@example.com");
                        if (Find(window, "FavoriteStatus").Current.Name.StartsWith("Marked"))
                            throw new InvalidOperationException("Excluded mouse history submitted failed Favorite writing.");
                    });
            }
            ReconcileSmokeLocalSaves(window);
            Click(window, "RetryProfileSave");
            Await(() => Find(window, "ToggleFavorite").Current.Name == "Unmark favorite");
            AssertPreferredNameReading(window, "Ave Preferred (Avery Directory)", "Edit");
            SelectFavorite(window, "alex@example.com");
            SelectFavorite(window, "avery@example.com");
            AssertPreferredNameReading(window, "Ave Preferred (Avery Directory)", "Edit");
            Await(() => Find(window, "Email").Current.Name == "avery@example.com");
            AssertFavoriteOrder(window, "alex@example.com", "avery@example.com");
            DragFavoriteHandle(window, "avery@example.com", "alex@example.com", cancel: true);
            AssertFavoriteOrder(window, "alex@example.com", "avery@example.com");
            if (CurrentPersonEmail(window) != "avery@example.com")
                throw new InvalidOperationException("Cancelled Favorite dragging navigated to another Person.");
            DragFavoriteHandle(window, "avery@example.com", "alex@example.com");
            AssertFavoriteOrder(window, "avery@example.com", "alex@example.com");
            if (CurrentPersonEmail(window) != "avery@example.com")
                throw new InvalidOperationException("Favorite handle dragging navigated to another Person.");
            PrimaryClick(() => FavoriteRowElement(window, "alex@example.com"));
            Await(() => CurrentPersonEmail(window) == "alex@example.com");
            PrimaryClick(() => FavoriteRowElement(window, "avery@example.com"));
            Await(() => CurrentPersonEmail(window) == "avery@example.com");
            CaptureVisualEvidence(window, "search-manually-ordered-favorites");
            File.WriteAllText(import, SearchImport("""{"email":"avery@example.com","managerEmail":"alex@example.com"}""", 3));
            ApplyReviewedHistoryImport(window);
            QueryAndSelect(window, "cedar", "avery@example.com", "Historical", "Frozen Team note");
            AssertOrdinarySearchProfile(window, "avery@example.com");
            ExpandHistory(window);
            AssertSearchReading(window, "Former Team writing", readingId: "HistoricalTeamReading");
            AssertSearchReading(window, "Image not loaded", readingId: "HistoricalTeamReading");
            if (!HistoricalReadingText(window).Contains("Exact effective date unknown") ||
                !HistoricalEvidenceText(window).Contains("effective date unknown") ||
                !HistoricalReadingText(window).Contains("morgan@example.com"))
                throw new InvalidOperationException("Historical search omitted frozen ownership/provenance.");
            CaptureVisualEvidence(window, "search-person-ordinary-frozen-history-access");
            QueryAndSelect(window, "pine", "avery@example.com", "Current", "Inherited Team note");
            ExpandCurrentTeamContext(window);
            AssertSearchReading(window, "New current Team writing", readingId: "InheritedTeamReading");
            RequestPersonArchival(window, archived: true);
            QueryAndSelect(window, "007b", "avery@example.com", "Archived person", "Profile:");
            if (!Find(window, "PersonArchivalStatus").Current.Name.StartsWith("Archived"))
                throw new InvalidOperationException("Archived match opened a current profile.");
            if (responsive)
            {
                ResizeWindow(window, 700, 900);
                QueryAndSelect(window, "007b", "avery@example.com", "Archived person", "Profile:");
                TypeSearchQuery(window, "007b");
                AssertQueryHighlight(window, "avery@example.com");
                ClickSearchPerson(window, "avery@example.com");
                AssertAcceptedSearchBrowsing(window, "avery@example.com", archived: true);
                CaptureVisualEvidence(window, "search-mouse-archived-compact");
                ResizeWindow(window, 1100, 900);
            }
            QueryAndSelect(window, "cedar", "avery@example.com", "Historical / Archived person", "Frozen Team note");
            ExpandHistory(window);
            AssertSearchReading(window, "Former Team writing", readingId: "HistoricalTeamReading");
            CaptureVisualEvidence(window, "search-archived-person-frozen-note");
            if (listener.Pending()) throw new InvalidOperationException("Search or selected current/frozen Markdown fetched remote content.");
            PaneProportions? savedBeforeReopen = null;
            if (responsive)
            {
                savedBeforeReopen = ReadPeopleWidthPreference(workspace);
                if (Math.Abs(savedBeforeReopen.PeoplePercent - peopleBalance!.Value) >= .5)
                    throw new InvalidOperationException("Manual restoration did not retain the original People preference.");
                CapturePeopleWidthBoundary(window, workspace, peopleBalance!.Value, "people-width-before-publication");
            }
            PublishSmokeWorkspace(window, workspace);
            var beforeReopen = WorkspaceFixtures.Bytes(workspace);
            if (responsive)
                CapturePeopleWidthBoundary(window, workspace, peopleBalance!.Value, "people-width-before-close");
            Close(process);
            if (responsive)
                CapturePeopleWidthBoundary(null, workspace, peopleBalance!.Value, "people-width-after-close");

            process = Launch(executable);
            window = Window(process);
            AwaitUnavailableView(window, workspace, "alex@example.com");
            AssertWorkspaceBytes(workspace, beforeReopen);
            if (responsive)
                CapturePeopleWidthBoundary(window, workspace, peopleBalance!.Value, "people-width-unavailable-view");
            EnsurePeopleBrowsing(window);
            AssertFavoriteOrder(window, "avery@example.com", "alex@example.com");
            SelectFavorite(window, "avery@example.com");
            if (responsive)
            {
                CapturePeopleWidthBoundary(window, workspace, peopleBalance!.Value, "people-width-before-reopen-observation");
                try
                {
                    var saved = savedBeforeReopen!;
                    if (ReadPeopleWidthPreference(workspace) != saved)
                        throw new InvalidOperationException("Reopening persisted an automatic allocation over the saved manual percentages.");
                    var longRoot = Find(Find(window, "People"), "v-longread@example.com");
                    var expectedName = ReopenedRootAccessibleName(ReopenLongRootHeading);
                    var deepState = ((ExpandCollapsePattern)Find(Find(window, "People"), "depth00@example.com")
                        .GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState;
                    if (longRoot.Current.Name != expectedName || deepState != ExpandCollapseState.Collapsed)
                        throw new InvalidOperationException($"Reopen allocation requires the original exposed long root and collapsed deep branch: " +
                            $"expectedName={expectedName}; actualName={longRoot.Current.Name}; deepState={deepState}.");
                    Await(() =>
                    {
                        var scale = DpiScale(window);
                        var usable = Find(window, "AdaptiveWorkspace").Current.BoundingRectangle.Width / scale - 8;
                        var people = Find(window, "PeopleNavigation").Current.BoundingRectangle.Width / scale;
                        return ReopenedPeopleAllocationFits(people, usable, saved.PeoplePercent,
                            ReopenedRootRequiredWidth(ReopenLongRootHeading, scale));
                    });
                    if (ReadPeopleWidthPreference(workspace) != saved ||
                        ((ScrollPattern)Find(window, "People").GetCurrentPattern(ScrollPattern.Pattern))
                            .Current.HorizontallyScrollable)
                        throw new InvalidOperationException("Fresh reopen accommodation changed durable proportions or introduced horizontal scrolling.");
                    AssertWorkspaceBytes(workspace, beforeReopen);
                }
                catch (Exception failure) when (failure is TimeoutException or InvalidOperationException)
                {
                    CaptureFailureEvidence(window, "people-width-reopen-failed");
                    try
                    {
                        CapturePeopleWidthBoundary(window, workspace, peopleBalance!.Value, "people-width-reopen-failed-state");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                        ElementNotAvailableException or InvalidOperationException or COMException)
                    {
                        Console.Error.WriteLine($"Reopen width failure diagnostics could not be captured: {error}");
                    }
                    throw;
                }
                CapturePeopleWidthBoundary(window, workspace, peopleBalance!.Value, "people-width-reopen-passed");
            }
            if (!Find(window, "PersonArchivalStatus").Current.Name.StartsWith("Archived"))
                throw new InvalidOperationException("Persisted favorite did not reopen the Archived profile.");
            // A current-Person visit designates a new startup target, so exercise history after archived-startup recovery.
            QueryAndSelect(window, "alex@example", "alex@example.com", "Current", "Profile:");
            ClickPersonHistory(window, forward: false, "avery@example.com");
            if (!Find(window, "PersonArchivalStatus").Current.Name.StartsWith("Archived"))
                throw new InvalidOperationException("Person history did not reopen the Archived profile.");
            MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "alex@example.com");
            MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "avery@example.com");
            AssertAcceptedSearchBrowsing(window, "avery@example.com", archived: true);
            QueryAndSelect(window, "cedar", "avery@example.com", "Historical", "Frozen Team note");
            ExpandHistory(window);
            AssertSearchReading(window, "Former Team writing", readingId: "HistoricalTeamReading");
            Click(window, "ToggleFavorite");
            Await(() => Find(window, "ToggleFavorite").Current.Name == "Mark favorite");
            ClosePublishedWorkspace(process, workspace);
            Console.WriteLine("PASS: actual WPF grouped Person search, ordinary profile/note/history access, retained writing, archived access, manual-only reopen preferences and fresh bounded growth.");
        }
        finally
        {
            if (process is not null) StopApplication(process);
        }
    }

    private const string ReopenLongRootHeading =
        "Alexandra Reference with a deliberately long Directory name for accessible Person reading";

    private static string ReopenedRootAccessibleName(string heading) =>
        $"{heading} (v-longread@example.com); Directory name: {heading}";

    private static PaneProportions ReadPeopleWidthPreference(string workspace)
    {
        var directory = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")
            ?? throw new InvalidOperationException("Reopen acceptance requires isolated workspace settings.");
        var settings = new WorkspaceSettings(Path.Combine(directory, "workspace-settings.json"));
        return settings.PreferenceError is null && settings.GetPaneProportions(workspace) is { } saved
            ? saved : throw new InvalidOperationException("Missing or unreadable manual width preference: " + settings.PreferenceError);
    }

    private static double ReopenedRootRequiredWidth(string heading, double pixelsPerDip)
    {
        var text = new System.Windows.Media.FormattedText(heading, System.Globalization.CultureInfo.CurrentCulture,
            System.Windows.FlowDirection.LeftToRight, new System.Windows.Media.Typeface("Segoe UI"), 14,
            System.Windows.Media.Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace;
        // Independent root-only budget: row border/disclosure margins (32), pane gutter (8),
        // tree padding (2) and the native vertical scrollbar. No sizing code or observed allocation.
        return text + 32 + 8 + 2 + System.Windows.SystemParameters.VerticalScrollBarWidth;
    }

    private static bool ReopenedPeopleAllocationFits(double actual, double usable, double savedPercent, double required)
    {
        var preferred = Math.Clamp(usable * savedPercent / 100, 240, Math.Max(240, usable - 420));
        var ceiling = Math.Min(usable / 2, usable - 420);
        var expected = Math.Max(preferred, Math.Min(required, ceiling));
        return double.IsFinite(actual) && usable >= 952 && actual >= 240 && usable - actual >= 420 &&
            Math.Abs(actual - expected) < 1;
    }

    private static void CapturePeopleWidthBoundary(AutomationElement? window, string workspace,
        double expectedPeoplePercent, string state)
    {
        ValidateVisualEvidenceState(state);
        var settingsDirectory = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")
            ?? throw new InvalidOperationException("Width diagnostics require the scenario's isolated settings directory.");
        var settingsPath = Path.Combine(settingsDirectory, "workspace-settings.json");
        var settingsBytes = File.ReadAllBytes(settingsPath);
        var settings = new WorkspaceSettings(settingsPath);
        var files = WorkspaceFixtures.Bytes(workspace);
        var controlRequest = new CacheRequest { TreeScope = TreeScope.Element };
        controlRequest.Add(TogglePattern.ToggleStateProperty);
        var controls = window is null ? null : ControlObservation.Capture(window, controlRequest,
            "AdaptiveWorkspace", "PeopleNavigation", "People", "PeopleDivider", "ProfileScroll",
            "Email", "ProfileHeading", "WorkspaceSaveStatus", "WorkspaceSyncStatus", "ShowArchivedPeople");
        var tree = controls is not null && controls.Contains("People") ? controls["People"] : null;
        var request = new CacheRequest { TreeScope = TreeScope.Element };
        foreach (var property in new[] { AutomationElement.AutomationIdProperty, AutomationElement.NameProperty,
            AutomationElement.IsOffscreenProperty, AutomationElement.BoundingRectangleProperty,
            ExpandCollapsePattern.ExpandCollapseStateProperty, SelectionItemPattern.IsSelectedProperty })
            request.Add(property);
        var rows = new List<object>();
        if (tree is not null)
        {
            using (request.Activate())
            {
                foreach (AutomationElement row in tree.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)))
                {
                    var bounds = row.Cached.BoundingRectangle;
                    rows.Add(new
                    {
                        email = row.Cached.AutomationId,
                        name = row.Cached.Name,
                        offscreen = row.Cached.IsOffscreen,
                        bounds = bounds.IsEmpty ? null : new { bounds.X, bounds.Y, bounds.Width, bounds.Height },
                        expansion = row.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true)
                            is ExpandCollapseState expansion ? expansion.ToString() : null,
                        selected = row.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true)
                            is bool selected ? selected : (bool?)null
                    });
                }
            }
        }
        var geometry = new List<object>();
        foreach (var id in new[] { "AdaptiveWorkspace", "PeopleNavigation", "People", "PeopleDivider", "ProfileScroll",
            "Email", "ProfileHeading", "WorkspaceSaveStatus", "WorkspaceSyncStatus", "ShowArchivedPeople" })
        {
            if (controls is null || !controls.Contains(id)) continue;
            var bounds = controls.Bounds(id);
            geometry.Add(new
            {
                id,
                name = controls[id].Cached.Name,
                offscreen = controls[id].Cached.IsOffscreen,
                bounds = bounds.IsEmpty ? null : new { bounds.X, bounds.Y, bounds.Width, bounds.Height },
                toggle = controls[id].GetCachedPropertyValue(TogglePattern.ToggleStateProperty, true)
                    is ToggleState toggle ? toggle.ToString() : null
            });
        }
        var scale = window is null ? 1 : DpiScale(window);
        double? actualPeoplePercent = controls is not null &&
            controls.Contains("PeopleNavigation") && controls.Contains("AdaptiveWorkspace") &&
            controls.Bounds("AdaptiveWorkspace").Width > 8 * scale
                ? 100 * controls.Bounds("PeopleNavigation").Width /
                    (controls.Bounds("AdaptiveWorkspace").Width - 8 * scale)
                : null;
        var json = JsonSerializer.Serialize(new
        {
            state,
            capturedAt = DateTimeOffset.UtcNow,
            monotonicTimestamp = Stopwatch.GetTimestamp(),
            monotonicFrequency = Stopwatch.Frequency,
            revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            workspace,
            expectedPeoplePercent,
            actualPeoplePercent,
            savedProportions = settings.GetPaneProportions(workspace),
            settingsError = settings.PreferenceError,
            settingsPath,
            settingsBytes = Convert.ToBase64String(settingsBytes),
            settingsSha256 = Convert.ToHexString(SHA256.HashData(settingsBytes)),
            workspaceFiles = files.OrderBy(file => file.Key, StringComparer.Ordinal).Select(file => new
            {
                path = file.Key,
                length = file.Value.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(file.Value))
            }),
            nativeGeometry = window is null ? null : NativeResizeBounds((IntPtr)window.Current.NativeWindowHandle),
            geometry,
            providerRows = rows,
            evidenceLimit = "Read-only, non-atomic native/provider and file observations from the fictitious scenario. " +
                "Provider rows do not establish complete virtualized-row realization or private timer state. No corrective input was sent."
        }, new JsonSerializerOptions { WriteIndented = true });
        var path = Path.Combine(Path.GetDirectoryName(diagnostics)!,
            Path.GetFileNameWithoutExtension(diagnostics) + "-" + state + ".json");
        using (var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)))
            output.Write(json);
        Console.WriteLine("PEOPLE-WIDTH-BOUNDARY " + JsonSerializer.Serialize(new
        {
            state, expectedPeoplePercent, actualPeoplePercent,
            savedProportions = settings.GetPaneProportions(workspace), path
        }));
    }

    private static void AssertAutomaticRefreshSearch(AutomationElement window, string root, bool responsive)
    {
        var workspace = Path.Combine(root, "refresh-search-workspace");
        var import = Path.Combine(root, "refresh-search-import.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport(SearchImport("""
                {"email":"former@example.com","displayName":"Needle","managerEmail":null,"archived":true}
                """, 907)).Id) || seed.CreatePersonNote("former@example.com", "Retained writing", "Exact private writing") is null)
                throw new InvalidOperationException(seed.Status);
        }
        using var peer = new SmokeSnapshotPeer(workspace);
        File.WriteAllText(import, SearchImport("""{"email":"former@example.com","jobTitle":"Unaccepted review"}""", 908));
        SetSettingsVisible(window, true);
        PickWorkspaceFolder(window, workspace);
        AwaitRestoredWorkspace(window, workspace);
        if (responsive) ResizeWindow(window, 700, 500);
        TypeSearchQuery(window, "Needle");
        AssertQueryHighlight(window, "former@example.com");
        OpenImportView(window);
        Set(window, "ImportPath", import);
        // An unapplied Preview is protected writing and legitimately defers snapshot adoption.
        var preferences = Path.Combine(root, "app-settings", "workspace-settings.json");
        var saved = File.ReadAllBytes(preferences);
        peer.Publish(source => source.ApplyImport(source.PreviewImport(SearchImport(AutomaticRefreshSearchPeople(), 909)).Id));
        PublishSmokeWorkspace(window, workspace);
        Await(() => IsVisible(window, "ImportPath") && Value(window, "ImportPath") == import &&
            IsVisible(window, "BackToPeople") && !IsVisible(window, "People") &&
            !Find(window, "ApplyImport").Current.IsEnabled);
        if (!saved.SequenceEqual(File.ReadAllBytes(preferences)))
            throw new InvalidOperationException("Automatic refresh changed saved Person/note or pane preferences.");
        using (var accepted = OpenSmokeWorkspace(workspace))
        {
            if (accepted.Synchronization.LocalRevision != peer.Workflow.Synchronization.LocalRevision)
                throw new InvalidOperationException("Automatic refresh did not adopt the expected incoming revision: " +
                    $"expected={peer.Workflow.Synchronization.LocalRevision}; observed={accepted.Synchronization.LocalRevision}. " +
                    accepted.Synchronization.Error);
            if (accepted.GetRelationships("former@example.com")!.Person.JobTitle is not null ||
                accepted.GetPersonNotes("former@example.com", true).Single().Markdown != "Exact private writing")
                throw new InvalidOperationException("Refresh applied the Import input or changed private writing.");
        }
        ReturnToPeople(window);
        if (responsive && !IsVisible(window, "PeopleNavigation")) Click(window, "OpenPeople");
        Find(window, "SearchQuery").SetFocus();
        Await(() => CurrentPersonEmail(window) == "shallow@example.com" && Value(window, "SearchQuery") == "Needle");
        AssertQueryHighlight(window, "former@example.com");
        if (CurrentPersonEmail(window) != "shallow@example.com")
            throw new InvalidOperationException("Refresh activated the retained search highlight.");
        Set(window, "SearchQuery", "");
        AssertSelectedPeopleRow(window, "shallow@example.com", "z-root@example.com");
        if (responsive)
        {
            ResizeWindow(window, 1100, 900);
            AssertSelectedPeopleRow(window, "shallow@example.com", "z-root@example.com");
        }
        if (!saved.SequenceEqual(File.ReadAllBytes(preferences)))
            throw new InvalidOperationException("Deferred refresh reveal published automatic browsing as a remembered destination.");
    }

    private static string AutomaticRefreshSearchPeople() => """
            {"email":"a-root@example.com","displayName":"A root","managerEmail":null},
            {"email":"a-chain@example.com","displayName":"A chain","managerEmail":"a-root@example.com"},
            {"email":"deep@example.com","displayName":"A deep Manager","managerEmail":"a-chain@example.com"},
            {"email":"deep-one@example.com","displayName":"Deep one","managerEmail":"deep@example.com"},
            {"email":"deep-two@example.com","displayName":"Deep two","managerEmail":"deep@example.com"},
            {"email":"z-root@example.com","displayName":"Z root","managerEmail":null},
            {"email":"shallow@example.com","displayName":"Z shallow Manager","managerEmail":"z-root@example.com"},
            {"email":"shallow-one@example.com","displayName":"Shallow one","managerEmail":"shallow@example.com"},
            {"email":"shallow-two@example.com","displayName":"Shallow two","managerEmail":"shallow@example.com"}
            """ + "," + string.Join(",", Enumerable.Range(1, 40).Select(index => $$"""
                {"email":"refresh{{index:00}}@example.com","displayName":"B offscreen context {{index:00}}","managerEmail":null}
                """));

    private static string SearchBrowsingPeople(bool responsive, bool photo = false) => $$"""
            {"email":"avery@example.com","displayName":"Avery Directory","preferredName":"Ave Preferred","alias":"avhandle",
             "jobTitle":"Scientist","department":"Research","officeBuilding":"Juniper","officeNumber":"007B",
             "officeState":"Ontario","officeCountry":"Canada","linkedInProfileUrl":"https://www.linkedin.com/in/fictitious-avery",
             "managerEmail":"morgan@example.com"{{(photo ? ",\"photoPath\":\"avery.png\"" : "")}}},
            {"email":"morgan@example.com","displayName":"Morgan","managerEmail":null},
            {"email":"alex@example.com","displayName":"Alex","managerEmail":null,"isFavorite":true}
            """ + (responsive ? """
            ,{"email":"v-longread@example.com","displayName":"Alexandra Reference with a deliberately long Directory name for accessible Person reading",
              "alias":"longreading","officeBuilding":"South campus research and collaboration building with a deliberately long descriptive location",
              "officeState":"A long state or province description that must wrap without shrinking the ordinary reading type",
              "managerEmail":null}
            ,{"email":"menu-outside@example.com","displayName":"Outside nested","managerEmail":"alex@example.com"}
            ,{"email":"menu-outside-leaf@example.com","displayName":"Outside leaf","managerEmail":"menu-outside@example.com"}
            """ + "," + string.Join(",", Enumerable.Range(0, 24).Select(depth => JsonSerializer.Serialize(new
            {
                email = $"depth{depth:00}@example.com",
                displayName = $"ZZZ Nested Directory {depth:00}",
                preferredName = depth >= 22
                    ? "ZZZ Nested Preferred with a deliberately long complete name that must remain discoverable at every reporting depth"
                    : $"ZZZ Nested Person {depth:00}",
                managerEmail = depth == 0 ? null : $"depth{depth - 1:00}@example.com"
            }))) : "") + "," + string.Join(",", Enumerable.Range(1, 40).Select(i => $$"""
                {"email":"browse{{i:00}}@example.com","displayName":"Z Browse {{i:00}}","managerEmail":null}
                """));

    private static string SearchBrowsingParagraphs() => string.Join("\n\n", Enumerable.Range(1, 32).Select(i =>
        $"Private Person writing paragraph {i}. Keep decisions and their context readable while the same Person identity remains anchored."));

    private static string SearchImport(string records, int id) => $$"""
        {"schemaVersion":1,"batchId":"13000000-0000-4000-8000-{{id:000000000000}}",
         "observedAt":"2026-11-06T17:00:00Z","people":[{{records}}]}
        """;

    private static void QueryAndSelect(AutomationElement window, string query, string email, string context,
        string source, string? owner = null, bool expectNavigation = true, bool allowPendingLocalWork = false,
        NoteScope? retainedScope = null)
    {
        if (expectNavigation && !allowPendingLocalWork) AwaitLocalWorkIdle(window);
        var beforeEmail = CurrentPersonEmail(window);
        string? PersonNoteIdentity() => window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "PersonNoteHeading"))?.Current.HelpText;
        var beforeNote = PersonNoteIdentity();
        TypeSearchQuery(window, query);
        AutomationElement? result = null;
        string[] rowEmails = [];
        var archived = false;
        Await(() =>
        {
            var rows = SearchRows(window);
            result = rows.SingleOrDefault(r => r.Current.AutomationId == email && r.Current.Name.Contains($"({email})") &&
                r.Current.HelpText.Contains(context) && r.Current.HelpText.Contains(source) &&
                (owner is null || r.Current.HelpText.Contains($"({owner})")));
            if (result is null) return false;
            archived = result.Current.HelpText.Contains("Archived person", StringComparison.Ordinal);
            rowEmails = rows.Select(row => row.Current.AutomationId).ToArray();
            return true;
        });
        var index = Array.IndexOf(rowEmails, email);
        if (index < 0) throw new InvalidOperationException("The queried Person disappeared before keyboard navigation.");
        AssertQueryHighlight(window, rowEmails[0]);
        for (var i = 0; i < index; i++)
        {
            PressCopyKey(0x28);
            AssertQueryHighlight(window, rowEmails[i + 1]);
        }
        if (CurrentPersonEmail(window) != beforeEmail || PersonNoteIdentity() != beforeNote)
            throw new InvalidOperationException("Typing or highlighting opened a Person or replaced exact note reading before activation.");
        PressCopyKey(0x0D);
        if (expectNavigation)
        {
            Await(() => OrdinarySearchProfileReady(window, email, retainedScope));
            AssertAcceptedSearchBrowsing(window, email, archived, retainedScope);
        }
        else
            Await(() => Status(window).Contains("Navigation blocked", StringComparison.OrdinalIgnoreCase) ||
                Status(window).Contains("before leaving", StringComparison.OrdinalIgnoreCase));
        if (!expectNavigation && (CurrentPersonEmail(window) != beforeEmail || PersonNoteIdentity() != beforeNote ||
            Value(window, "SearchQuery") != query ||
            !((SelectionItemPattern)result!.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected))
            throw new InvalidOperationException("Rejected search activation changed the owner, exact note, query or highlighted Person.");
    }

    private static void ActivateSearchRow(AutomationElement result, Action<Func<bool>>? awaitReady = null)
    {
        awaitReady ??= Await;
        ((SelectionItemPattern)result.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        result.SetFocus();
        awaitReady(() => result.Current.HasKeyboardFocus);
        PressCopyKey(0x0D);
    }

    private static readonly string[] OrdinaryProfileControls =
        ["Email", "ProfileHeading", "SaveProfile", "PersonNoteEditTab", "PersonNoteReadTab", "TeamNoteEditTab", "TeamNoteReadTab"];

    private static bool OrdinarySearchProfileReady(AutomationElement window, string email, NoteScope? retainedScope = null) =>
        OrdinarySearchProfileReady(ControlObservation.Capture(window, OrdinaryProfileControls), email, retainedScope);

    private static bool OrdinarySearchProfileReady(ControlObservation controls, string email, NoteScope? retainedScope = null)
    {
        return controls["Email"].Cached.Name == email && controls.IsVisible("ProfileHeading") &&
            !controls.IsVisible("SaveProfile") &&
            (!controls.IsVisible("PersonNoteEditTab") ||
                ((SelectionItemPattern)controls[retainedScope == NoteScope.Person ? "PersonNoteEditTab" : "PersonNoteReadTab"]
                    .GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected) &&
            (!controls.IsVisible("TeamNoteEditTab") ||
                ((SelectionItemPattern)controls[retainedScope == NoteScope.Team ? "TeamNoteEditTab" : "TeamNoteReadTab"]
                    .GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected);
    }

    private static void AssertOrdinarySearchProfile(AutomationElement window, string email)
    {
        Await(() => OrdinarySearchProfileReady(window, email));
        if (((ExpandCollapsePattern)Find(window, "HistoryAccess").GetCurrentPattern(ExpandCollapsePattern.Pattern))
            .Current.ExpandCollapseState != ExpandCollapseState.Collapsed)
            throw new InvalidOperationException("A historical-source Person search automatically opened History.");
    }

    private static void AssertGroupedSearchResults(AutomationElement window)
    {
        Set(window, "SearchQuery", "avery");
        Await(() => Find(window, "SearchCount").Current.Name == "People found: 1 — local profiles and notes");
        var rows = Find(window, "SearchResults").FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>().ToArray();
        if (rows.Length != 1 || rows[0].Current.AutomationId != "avery@example.com" ||
            !rows[0].Current.Name.Contains("Ave Preferred (Avery Directory)") ||
            !rows[0].Current.HelpText.Contains("Profile: email") || !rows[0].Current.HelpText.Contains("Directory name") ||
            rows[0].FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, "avery@example.com"))) is not { Current.IsOffscreen: false })
            throw new InvalidOperationException("Multiple matching fields must render one named Person with visible email and retained field attribution.");
        CaptureVisualEvidence(window, "search-one-person-multiple-fields");
    }

    private static void AssertMouseSearchActivation(AutomationElement window)
    {
        EnsurePeopleBrowsing(window);
        SelectTreePerson(window, "morgan@example.com");
        Await(() => Find(window, "Email").Current.Name == "morgan@example.com");
        Set(window, "SearchQuery", "avhandle");
        AutomationElement? result = null;
        Await(() => (result = Find(window, "SearchResults").FindFirst(TreeScope.Children,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))) is not null);
        ClickSearchPerson(window, "avery@example.com");
        Await(() => OrdinarySearchProfileReady(window, "avery@example.com") && Find(window, "AliasValue").Current.Name == "avhandle");
        AssertAcceptedSearchBrowsing(window, "avery@example.com");
        CaptureVisualEvidence(window, "search-mouse-ordinary-profile");
    }

    private static void ClickSearchPerson(AutomationElement window, string email)
    {
        var result = SearchRows(window).Single(row => row.Current.AutomationId == email);
        var point = result.GetClickablePoint();
        if (!SetCursorPos((int)point.X, (int)point.Y))
            throw new InvalidOperationException("The hosted desktop could not position the search-result pointer.");
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
    }

    [DllImport("user32.dll", EntryPoint = "VkKeyScanW", CharSet = CharSet.Unicode)]
    private static extern short SearchCharacterKey(char character);

    private static void TypeSearchText(string text)
    {
        foreach (var character in text)
        {
            var key = SearchCharacterKey(character);
            if (key == -1) throw new InvalidOperationException($"The hosted keyboard cannot type search character {character}.");
            var modifiers = new[] { (Mask: 1, Key: (byte)0x10), (Mask: 2, Key: (byte)0x11), (Mask: 4, Key: (byte)0x12) };
            foreach (var modifier in modifiers)
                if (((key >> 8) & modifier.Mask) != 0) keybd_event(modifier.Key, 0, 0, 0);
            try { PressCopyKey((byte)(key & 0xFF)); }
            finally
            {
                foreach (var modifier in modifiers.Reverse())
                    if (((key >> 8) & modifier.Mask) != 0) keybd_event(modifier.Key, 0, 2, 0);
            }
        }
    }

    private static void TypeSearchQuery(AutomationElement window, string query)
    {
        var field = Find(window, "SearchQuery");
        field.SetFocus();
        Await(() => field.Current.HasKeyboardFocus);
        keybd_event(0x11, 0, 0, 0);
        try { PressCopyKey(0x41); }
        finally { keybd_event(0x11, 0, 2, 0); }
        PressCopyKey(0x08);
        TypeSearchText(query);
        Await(() => Value(window, "SearchQuery") == query);
    }

    private static AutomationElement[] SearchRows(AutomationElement window) =>
        Find(window, "SearchResults").FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>().ToArray();

    private static void AssertQueryHighlight(AutomationElement window, string email)
    {
        Await(() =>
        {
            var row = SearchRows(window).SingleOrDefault(item =>
                ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected);
            return row is not null && row.Current.AutomationId == email && !row.Current.IsOffscreen &&
                Find(window, "SearchResults").Current.BoundingRectangle.Contains(row.Current.BoundingRectangle) &&
                Find(window, "SearchQuery").Current.HasKeyboardFocus;
        });
    }

    private static void AssertAcceptedSearchBrowsing(AutomationElement window, string email, bool archived = false,
        NoteScope? retainedScope = null)
    {
        var compact = false;
        try
        {
            ControlReadiness.AwaitSearchBrowsing(() => compact = IsVisible(window, "OpenPeople"),
                isCompact =>
                {
                    var controls = ControlObservation.Capture(window,
                        [.. OrdinaryProfileControls, "SearchQuery", "PeopleNavigation", "OpenPeople", "People", "Favorites"]);
                    return ((ValuePattern)controls["SearchQuery"].GetCurrentPattern(ValuePattern.Pattern)).Current.Value == "" &&
                        OrdinarySearchProfileReady(controls, email, retainedScope) &&
                        (isCompact ? !controls.IsVisible("PeopleNavigation") && controls["OpenPeople"].Cached.HasKeyboardFocus
                            : controls.IsVisible("People") && controls.IsVisible("Favorites"));
                }, Await);
        }
        catch (TimeoutException error)
        {
            var focused = AutomationElement.FocusedElement?.Current;
            var entry = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "OpenPeople"))?.Current;
            CaptureFailureEvidence(window, "search-accepted-browsing-failure");
            throw new TimeoutException("Accepted search did not clear the query and restore browsing/focus within 20 seconds. " +
                $"compact={compact}; archived={archived}; expectedEmail='{email}'; owner='{Find(window, "Email").Current.Name}'; " +
                $"query='{Value(window, "SearchQuery")}'; ordinaryProfileReady={OrdinarySearchProfileReady(window, email, retainedScope)}; " +
                $"peopleNavigationVisible={IsVisible(window, "PeopleNavigation")}; peopleVisible={IsVisible(window, "People")}; " +
                $"favoritesVisible={IsVisible(window, "Favorites")}; entryVisible={IsVisible(window, "OpenPeople")}; " +
                $"entryEnabled={entry?.IsEnabled}; entryFocused={entry?.HasKeyboardFocus}; " +
                $"focusedId='{focused?.AutomationId}'; focusedName='{focused?.Name}'; focusedProcess={focused?.ProcessId}; " +
                $"applicationProcess={window.Current.ProcessId}. No corrective actions were attempted.", error);
        }
        if (compact)
        {
            Click(window, "OpenPeople");
            Await(() => IsVisible(window, "PeopleNavigation") && IsVisible(window, archived ? "ArchivedPeople" : "People"));
        }
        var list = Find(window, archived ? "ArchivedPeople" : "People");
        Await(() =>
        {
            var row = list.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, email));
            if (row is null || row.Current.IsOffscreen) return false;
            var viewport = list.Current.BoundingRectangle;
            var bounds = row.Current.BoundingRectangle;
            return bounds.Left >= viewport.Left && bounds.Left < viewport.Right &&
                bounds.Top >= viewport.Top && bounds.Bottom <= viewport.Bottom && viewport.Contains(row.GetClickablePoint()) &&
                ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected &&
                (compact || row.Current.HasKeyboardFocus);
        });
        if (archived)
        {
            if (((TogglePattern)Find(window, "ShowArchivedPeople").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState != ToggleState.On ||
                Find(window, "People").FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, email)) is not null ||
                !Find(window, "PersonArchivalStatus").Current.Name.StartsWith("Archived", StringComparison.Ordinal))
                throw new InvalidOperationException("Accepted archived search must reveal the retained list without reactivating or inserting a tree row.");
        }
        else
        {
            var row = list.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, email));
            for (var parent = TreeWalker.ControlViewWalker.GetParent(row);
                parent is not null && parent.Current.AutomationId != "People"; parent = TreeWalker.ControlViewWalker.GetParent(parent))
                if (parent.Current.ControlType == ControlType.TreeItem &&
                    ((ExpandCollapsePattern)parent.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState != ExpandCollapseState.Expanded)
                    throw new InvalidOperationException("Accepted search did not expand the selected Person's reporting path.");
        }
        if (compact)
            DismissCompactPeopleOverlay(window, requireOpenPeopleFocus: true);
    }

    private static void AssertQueryKeyboardNavigation(AutomationElement window, bool responsive)
    {
        foreach (var compact in responsive ? new[] { false, true } : new[] { false })
        {
            if (responsive) ResizeWindow(window, compact ? 700 : 1100, 900);
            var context = ControlReadiness.AwaitControl(
                () => ControlObservation.Capture(window, "Email", "PersonNoteHeading"),
                observed => observed.IsVisible("Email") && observed.IsVisible("PersonNoteHeading") &&
                    observed["Email"].Cached.Name.Length > 0, Await);
            var owner = context["Email"].Cached.Name;
            var note = context["PersonNoteHeading"].Cached.HelpText;
            TypeSearchQuery(window, "browse");
            Await(() => Find(window, "SearchCount").Current.Name == "People found: 40 — local profiles and notes");
            AssertQueryHighlight(window, "browse01@example.com");
            PressCopyKey(0x26);
            AssertQueryHighlight(window, "browse01@example.com");
            PressCopyKey(0x28);
            AssertQueryHighlight(window, "browse02@example.com");
            TypeSearchText("0");
            Await(() => Value(window, "SearchQuery") == "browse0" &&
                Find(window, "SearchCount").Current.Name == "People found: 9 — local profiles and notes");
            AssertQueryHighlight(window, "browse01@example.com");
            TypeSearchQuery(window, "browse");
            Await(() => Find(window, "SearchCount").Current.Name == "People found: 40 — local profiles and notes");
            for (var i = 2; i <= 40; i++)
            {
                PressCopyKey(0x28);
                AssertQueryHighlight(window, $"browse{i:00}@example.com");
            }
            PressCopyKey(0x28);
            AssertQueryHighlight(window, "browse40@example.com");
            PressCopyKey(0x26);
            AssertQueryHighlight(window, "browse39@example.com");
            if (Find(window, "Email").Current.Name != owner || Find(window, "PersonNoteHeading").Current.HelpText != note)
                throw new InvalidOperationException("Typing, waiting and navigating highlights changed ordinary profile/note reading.");
            CaptureVisualEvidence(window, compact ? "search-keyboard-last-compact" : "search-keyboard-last-wide");
            PressCopyKey(0x0D);
            AssertAcceptedSearchBrowsing(window, "browse39@example.com");
            TypeSearchQuery(window, "no-person-matches-this-query");
            Await(() => Find(window, "SearchCount").Current.Name == "People found: 0 — local profiles and notes" &&
                SearchRows(window).Length == 0);
            PressCopyKey(0x0D);
            PressCopyKey(0x28);
            if (Value(window, "SearchQuery") != "no-person-matches-this-query" ||
                Find(window, "Email").Current.Name != "browse39@example.com" || !IsVisible(window, "SearchResults") ||
                !Find(window, "SearchQuery").Current.HasKeyboardFocus)
                throw new InvalidOperationException("Empty-result Enter must retain search, focus and the existing Person.");
            TypeSearchQuery(window, "007b");
            AssertQueryHighlight(window, "avery@example.com");
            PressCopyKey(0x0D);
            AssertAcceptedSearchBrowsing(window, "avery@example.com");
            TypeSearchQuery(window, "avhandle");
            AssertQueryHighlight(window, "avery@example.com");
            ActivateSearchRow(SearchRows(window).Single());
            AssertAcceptedSearchBrowsing(window, "avery@example.com");
        }
        if (responsive) ResizeWindow(window, 1100, 900);
    }

    private static void SelectFavorite(AutomationElement window, string email)
    {
        AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        AutomationElement? result = null;
        Await(() => (result = Find(window, "Favorites").FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, email))) is not null);
        ((SelectionItemPattern)result!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Await(() => Find(window, "Email").Current.Name == email);
    }

    private static AutomationElement FavoriteRowElement(AutomationElement window, string email) =>
        Find(window, "Favorites").FindFirst(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.AutomationIdProperty, email)))
        ?? throw new InvalidOperationException("Favorite row is unavailable: " + email);

    private static void AssertFavoriteOrder(AutomationElement window, params string[] expected)
    {
        Await(() =>
        {
            var rows = Find(window, "Favorites").FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                .Cast<AutomationElement>().ToArray();
            return rows.All(row => !row.Current.IsOffscreen) &&
                rows.Select(row => row.Current.AutomationId).SequenceEqual(expected);
        });
    }

    private static void DragFavoriteHandle(AutomationElement window, string moving, string before, bool cancel = false)
    {
        AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        var start = AwaitClickablePoint(() => FavoriteRowElement(window, moving).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "FavoriteDragHandle"))
            ?? throw new InvalidOperationException("Dedicated Favorite drag handle is unavailable."));
        System.Windows.Rect destination = default;
        Await(() =>
        {
            var row = FavoriteRowElement(window, before);
            destination = row.Current.BoundingRectangle;
            return !row.Current.IsOffscreen && destination.Width > 30 && destination.Height > 6;
        });
        var end = new System.Windows.Point(destination.Left + destination.Width / 2, destination.Top + 2);
        MovePointer(start);
        mouse_event(2, 0, 0, 0, 0);
        try
        {
            Thread.Sleep(100);
            for (var step = 1; step <= 4; step++)
            {
                MovePointer(new(start.X + (end.X - start.X) * step / 4,
                    start.Y + (end.Y - start.Y) * step / 4));
                Thread.Sleep(75);
            }
            if (cancel) PressCopyKey(0x1B);
        }
        finally { mouse_event(4, 0, 0, 0, 0); }

        static void MovePointer(System.Windows.Point point)
        {
            var width = GetSystemMetrics(0);
            var height = GetSystemMetrics(1);
            if (width <= 1 || height <= 1 || point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height)
                throw new InvalidOperationException("Favorite drag point is outside the verified hosted display.");
            mouse_event(0x8001, (uint)Math.Round(point.X * 65535 / (width - 1)),
                (uint)Math.Round(point.Y * 65535 / (height - 1)), 0, 0);
        }
    }

    private static void AssertSearchReading(AutomationElement window, string expected, string? absent = null,
        string readingId = "PersonNoteReading")
    {
        var text = ControlReadiness.AwaitReading(
            () => ((TextPattern)Find(window, readingId).GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1),
            expected, Await);
        if (absent is not null && text.Contains(absent)) throw new InvalidOperationException("Search opened later writing in frozen context.");
    }
}
