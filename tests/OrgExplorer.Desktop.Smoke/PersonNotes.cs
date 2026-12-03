using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows.Automation;
using OrgExplorer.TestFixtures;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void RunPersonNoteFlow(string executable, string root)
    {
        Process? process = null;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var markdown = "# Private context\nMeeting with **Avery**.\nR&amp;D &#169; &#x1F680; &lt;script&gt;\n\n"
            + $"![Remote portrait](http://127.0.0.1:{port}/portrait.png)\n\n"
            + $"<img src=\"http://127.0.0.1:{port}/html.png\">\n\n"
            + $"[External reference](http://127.0.0.1:{port}/reference)";
        try
        {
            var import = Path.Combine(root, "import.json");
            CreatePhotoFixture(Path.Combine(root, "avery.png"));
            const string initialImport = """
                {"schemaVersion":1,"batchId":"20000000-0000-4000-8000-000000000001",
                "observedAt":"2026-11-01T17:00:00Z","people":[
                {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com","photoPath":"avery.png"},
                {"email":"jordan@example.com","displayName":"Jordan Example","managerEmail":"avery@example.com"}]}
                """;
            File.WriteAllText(import, initialImport);
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);
            process = Launch(executable);
            var window = Window(process);
            SetSettingsVisible(window, true);
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace);
            OpenImportView(window);
            Set(window, "ImportPath", import);
            Click(window, "PreviewImport");
            Await(() => Find(window, "ApplyImport").Current.IsEnabled);
            Click(window, "ApplyImport");
            Await(() => Status(window).Contains("Import applied"));
            ReturnToPeople(window);
            OpenPerson(window, "casey@example.com");
            AssertPhotoVisible(window);
            AssertEmptyNotes(window, "Person");
            AssertEmptyNotes(window, "Team");
            CaptureVisualEvidence(window, "notes-true-empty-invitations");
            Click(window, "NewPersonNote");
            Await(() => Find(window, "PersonNoteTitle").Current.IsEnabled);
            AssertNoteView(window, "Person", editing: true);
            if (Find(window, "PersonNoteTitle").Current.Name != "Person note title" ||
                Find(window, "PersonNoteMarkdown").Current.Name != "Person note Markdown")
                throw new InvalidOperationException("Person note title and writing lack distinct accessible names.");
            Set(window, "PersonNoteTitle", "Private meeting");
            AwaitLocalWorkIdle(window);
            NavigateToManager(window, "casey@example.com");
            OpenPerson(window, "casey@example.com");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Private meeting");
            AssertOtherPersonNotesCollapsed(window);
            AssertNoteView(window, "Person", editing: false);
            AssertEmptyDocument(window, "Person");
            CaptureVisualEvidence(window, "person-note-existing-empty-read");
            SelectTab(window, "PersonNoteEditTab");
            AssertNoteView(window, "Person", editing: true);
            AssertValue(window, "PersonNoteMarkdown", "");
            var personScrollBounds = Find(window, "ProfileScroll").Current.BoundingRectangle;
            var personEditor = Find(window, "PersonNoteMarkdown");
            personEditor.SetFocus();
            Await(() => personEditor.Current.HasKeyboardFocus && !personEditor.Current.IsOffscreen &&
                personEditor.Current.BoundingRectangle.Bottom <= personScrollBounds.Bottom + 1);
            var personEditorBefore = personEditor.Current.BoundingRectangle;
            var personToolbarBefore = CaptureToolbarGeometry(window);
            Set(window, "PersonNoteMarkdown", markdown);
            if (IsVisible(window, "OperationalNotice") || IsVisible(window, "PersonNoteStatus") ||
                IsVisible(window, "RetryPersonNoteSave") || IsVisible(window, "DiscardPersonNoteDraft"))
                throw new InvalidOperationException("Healthy Person-note typing flashed OperationalNotice or note recovery controls.");
            var personEditorDuring = Find(window, "PersonNoteMarkdown").Current.BoundingRectangle;
            if (Math.Abs(personEditorDuring.Top - personEditorBefore.Top) > 1)
                throw new InvalidOperationException($"Healthy Person-note typing shifted the editor vertically: {personEditorBefore.Top} -> {personEditorDuring.Top}.");
            Await(() => NoteFeedback(window, "Person").Contains("saved locally"));
            var personEditorAfter = Find(window, "PersonNoteMarkdown").Current.BoundingRectangle;
            if (IsVisible(window, "OperationalNotice") || IsVisible(window, "PersonNoteStatus") ||
                IsVisible(window, "RetryPersonNoteSave") || IsVisible(window, "DiscardPersonNoteDraft") ||
                Math.Abs(personEditorAfter.Top - personEditorBefore.Top) > 1)
                throw new InvalidOperationException($"Healthy Person-note autosave shifted the editor or left visible status/recovery controls: {personEditorBefore.Top} -> {personEditorAfter.Top}.");
            AssertToolbarGeometryUnchanged(window, personToolbarBefore, "person-note-autosave");
            Click(window, "NewPersonNote");
            Set(window, "PersonNoteTitle", "Secondary empty note");
            AwaitLocalWorkIdle(window);
            NavigateToManager(window, "casey@example.com");
            OpenPerson(window, "casey@example.com");
            Await(() => Find(window, "PersonOngoingNoteStatus").Current.Name.Contains("Choose an ongoing note"));
            AssertOtherPersonNotesCollapsed(window);
            AssertNoEmptyInvitation(window, "Person");
            CaptureVisualEvidence(window, "person-note-ambiguous-not-empty");
            SelectNote(window, "Private meeting");
            Click(window, "UseAsOngoingPersonNote");
            AssertOtherPersonNotesCollapsed(window);
            SelectTab(window, "PersonNoteReadTab");
            AssertNoteView(window, "Person", editing: false);
            Await(() => ReadingText(window).Contains("Private context") && ReadingText(window).Contains("Meeting with Avery."));
            if (!ReadingText(window).Contains("R&D \u00a9 \U0001F680 <script>"))
                throw new InvalidOperationException("Markdown entities were lost or interpreted as HTML instead of readable text.");
            if (!Find(window, "PersonNoteOwnership").Current.Name.Contains("avery@example.com"))
                throw new InvalidOperationException("Person-note owner was not explicit.");
            if (!ReadingText(window).Contains("Image not loaded"))
                throw new InvalidOperationException("Image suppression was not visible in the rendered reading view.");
            NavigateMainReadingAndCapture(window, "PersonNoteReading", "Meeting with Avery.", "person-note-populated-ongoing");
            SelectTab(window, "PersonNoteEditTab");
            AssertValue(window, "PersonNoteTitle", "Private meeting");
            AssertValue(window, "PersonNoteMarkdown", markdown);
            var noteId = SmokeNoteId(workspace, "avery@example.com", "Private meeting");
            var savedBeforeFailure = ReadSmokePersonNote(workspace, noteId);
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Set(window, "PersonNoteMarkdown", markdown + "\nRecovered draft.");
                Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
                if (Find(window, "UseAsOngoingPersonNote").Current.IsEnabled)
                    throw new InvalidOperationException("A real local failure did not pause ongoing-note mutation.");
                AssertBlockedNoteNavigation(window, markdown + "\nRecovered draft.");
                AssertNoteView(window, "Person", editing: true, writable: false);
                if (Find(window, "PersonNoteHeading").Current.HelpText != noteId.ToString() ||
                    !Find(window, "PersonNoteKind").Current.Name.Contains("Ongoing Person note") ||
                    ReadSmokePersonNote(workspace, noteId) != savedBeforeFailure)
                    throw new InvalidOperationException("Paused mutation changed the exact saved note, ongoing choice or retained owner.");
                Click(window, "NavigateManager");
                Await(() => Find(window, "Email").Current.Name == "casey@example.com");
                SelectTreePerson(window, "avery@example.com", PersonSelection.Mode.Recovery);
                SelectTab(window, "PersonNoteEditTab");
                AssertValue(window, "PersonNoteMarkdown", markdown + "\nRecovered draft.");
                SelectTreePerson(window, "casey@example.com", PersonSelection.Mode.Recovery);
                SelectTreePerson(window, "avery@example.com", PersonSelection.Mode.Recovery);
                SelectTab(window, "PersonNoteEditTab");
                AssertValue(window, "PersonNoteMarkdown", markdown + "\nRecovered draft.");
                var otherWorkspace = Path.Combine(root, "other-workspace");
                Directory.CreateDirectory(otherWorkspace);
                SetSettingsVisible(window, true);
                var preferencesBeforePicker = File.ReadAllBytes(Path.Combine(root, "app-settings", "workspace-settings.json"));
                var savedNote = ReadSmokePersonNote(workspace, noteId);
                PickWorkspaceFolder(window, null);
                if (!IsVisible(window, "SettingsTitle") ||
                    !File.ReadAllBytes(Path.Combine(root, "app-settings", "workspace-settings.json")).SequenceEqual(preferencesBeforePicker) ||
                    ReadSmokePersonNote(workspace, noteId) != savedNote)
                    throw new InvalidOperationException("Picker cancellation changed failed writing or its successful startup preference.");
                PickWorkspaceFolder(window, otherWorkspace);
                AssertBlockedNoteNavigation(window, markdown + "\nRecovered draft.");
                if (Directory.GetFileSystemEntries(otherWorkspace).Length != 0 ||
                    !File.ReadAllBytes(Path.Combine(root, "app-settings", "workspace-settings.json")).SequenceEqual(preferencesBeforePicker) ||
                    ReadSmokePersonNote(workspace, noteId) != savedNote || IsVisible(window, "SettingsTitle") ||
                    !IsVisible(window, "OperationalNotice"))
                    throw new InvalidOperationException("Unsaved Person note did not reject Workspace opening with unchanged bytes/preference and visible retained writing.");
                CaptureVisualEvidence(window, "settings-open-rejected-retained-note");
                SetSettingsVisible(window, true);
                process.CloseMainWindow();
                Await(() => ExitDecisionVisible(window) &&
                    Find(window, "ExitRisk").Current.Name.Contains("may be lost"));
                Await(() => !IsVisible(window, "SettingsTitle"));
                AssertNoteView(window, "Person", editing: true, writable: false);
                if (process.HasExited) throw new InvalidOperationException("App closed despite an unsaved Person note.");
                CaptureVisualEvidence(window, "person-note-retained-failure-after-rejected-close");
                Click(window, "CancelExit");
                Await(() => !ExitDecisionVisible(window));
            }
            ReconcileSmokeLocalSaves(window);
            Click(window, "RetryPersonNoteSave");
            Await(() => NoteFeedback(window, "Person").Contains("saved locally"));
            markdown += "\nRecovered draft.";
            SelectNote(window, "Secondary empty note");
            var preferences = Path.Combine(root, "app-settings", "workspace-settings.json");
            var previousPreference = File.ReadAllBytes(preferences);
            using (File.Open(preferences, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Click(window, "UseAsOngoingPersonNote");
                Await(() => Find(window, "PersonOngoingNoteStatus").Current.Name.Contains("NOT saved"));
                if (!Find(window, "PersonNoteKind").Current.Name.Contains("Other Person note") ||
                    !File.ReadAllBytes(preferences).SequenceEqual(previousPreference))
                    throw new InvalidOperationException("Failed designation falsely changed the ongoing note.");
                CaptureVisualEvidence(window, "person-note-designation-failure");
            }
            SelectNote(window, "Private meeting");
            Click(window, "UseAsOngoingPersonNote");
            AssertOtherPersonNotesCollapsed(window);
            QueryAndSelect(window, "Secondary empty note", "avery@example.com", "Current", "Person note");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Private meeting");
            AssertOtherPersonNotesCollapsed(window);
            SelectNote(window, "Secondary empty note");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Secondary empty note");
            AssertNoteView(window, "Person", editing: false);
            if (!Find(window, "PersonNoteKind").Current.Name.Contains("Other Person note"))
                throw new InvalidOperationException("Ordinary Other notes access lost the secondary note.");
            AssertEmptyDocument(window, "Person");
            CaptureVisualEvidence(window, "search-person-then-other-person-note");
            Click(window, "OpenOngoingPersonNote");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Private meeting");
            NavigateToManager(window, "casey@example.com");
            if (!Find(window, "PersonNoteOwnership").Current.Name.Contains("casey@example.com"))
                throw new InvalidOperationException("Manager navigation inherited the report's private Person notes.");
            TypeSearchQuery(window, "casey");
            Await(() => !Find(window, "ImportedReports").Current.IsOffscreen);
            var ownerReport = Find(window, "ImportedReports").FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                ?? throw new InvalidOperationException("Manager lost the note owner's imported report.");
            ((SelectionItemPattern)ownerReport.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            Await(() => Find(window, "Email").Current.Name == "avery@example.com");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Private meeting");
            AssertOtherPersonNotesCollapsed(window);
            AssertNoteView(window, "Person", editing: false);
            SelectTab(window, "PersonNoteEditTab");
            AssertValue(window, "PersonNoteMarkdown", markdown);
            SelectNote(window, "Secondary empty note");
            var secondaryId = Find(window, "PersonNoteHeading").Current.HelpText;
            ClosePublishedWorkspace(process, workspace);
            process = Launch(executable);
            window = Window(process);
            AwaitRestoredWorkspace(window, workspace, "avery@example.com");
            AssertRestoredNote(window, "Person", secondaryId, "Secondary empty note");
            Await(() => !Find(window, "PersonNoteHeading").Current.IsOffscreen);
            AssertEmptyDocument(window, "Person");
            CaptureVisualEvidence(window, "person-note-exact-empty-reopened");
            Click(window, "OpenOngoingPersonNote");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Private meeting");
            AssertOtherPersonNotesCollapsed(window);
            AssertNoteView(window, "Person", editing: false);
            Await(() => ReadingText(window).Contains("Meeting with Avery."));
            Click(window, "ArchivePersonNote");
            Await(() => NoteFeedback(window, "Person").Contains("archived locally"));
            Await(() => Find(window, "PersonOngoingNoteStatus").Current.Name.Contains("unavailable or archived"));
            AssertNoEmptyInvitation(window, "Person");
            CaptureVisualEvidence(window, "person-note-unavailable-ongoing-choice");
            ExpandOtherPersonNotes(window);
            ((TogglePattern)Find(window, "ShowArchivedPersonNotes").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            SelectNote(window, "Private meeting");
            AssertNoteView(window, "Person", editing: false);
            var archivedNote = ReadSmokePersonNote(workspace, noteId);
            if (Find(window, "Email").Current.Name != "avery@example.com" ||
                Find(window, "PersonNoteHeading").Current.HelpText != noteId.ToString() ||
                archivedNote.OwnerEmail != "avery@example.com" || archivedNote.Title != "Private meeting" ||
                !archivedNote.Archived || archivedNote.Markdown != markdown)
                throw new InvalidOperationException("Archived Read changed the exact saved Person-note identity, owner or Markdown.");
            Await(() => ReadingText(window).Contains("Private context"));
            if (listener.Pending()) throw new InvalidOperationException("Markdown rendering fetched remote content.");
            ClosePublishedWorkspace(process, workspace);
            var remembered = ReadSmokeWorkspacePreferences().GetLastView(workspace) ??
                throw new InvalidOperationException("The archived exact-note reopen fixture lost its remembered destination.");
            if (remembered.NoteId != noteId || remembered.PersonEmail != "avery@example.com")
                throw new InvalidOperationException("The archived exact-note fixture did not retain the original saved destination.");
            var preferencesPath = Path.Combine(root, "app-settings", "workspace-settings.json");
            var recoveryPreferences = File.ReadAllBytes(preferencesPath);
            var writing = WorkspaceFixtures.Bytes(workspace);
            process = Launch(executable);
            window = Window(process);
            AssertUnavailableRememberedNote(window, workspace, remembered, preferencesPath, recoveryPreferences, writing,
                "casey@example.com");
            CaptureVisualEvidence(window, "person-note-archived-exact-recovery");
            SelectTreePerson(window, "casey@example.com");
            Await(() => !IsVisible(window, "OperationalNotice"));
            ClosePublishedWorkspace(process, workspace);
            Console.WriteLine("PASS: exact secondary Person-note GUID restored in Read mode before deliberate ongoing navigation.");
        }
        finally
        {
            if (process is not null) StopApplication(process);
        }
    }

    private static void SelectNote(AutomationElement window, string title, bool allowPendingLocalWork = false)
    {
        if (!allowPendingLocalWork) AwaitLocalWorkIdle(window);
        ExpandOtherPersonNotes(window);
        AutomationElement? item = null;
        Await(() =>
        {
            item = Find(window, "PersonNotes").FindFirst(TreeScope.Descendants,
                new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, title)));
            return item is not null;
        });
        ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Await(() => Find(window, "PersonNoteHeading").Current.Name == title);
    }

    private static void ExpandOtherPersonNotes(AutomationElement window)
    {
        var expander = (ExpandCollapsePattern)Find(window, "OtherPersonNotes").GetCurrentPattern(ExpandCollapsePattern.Pattern);
        if (expander.Current.ExpandCollapseState != ExpandCollapseState.Expanded) expander.Expand();
    }

    private static void AssertOtherPersonNotesCollapsed(AutomationElement window)
    {
        Await(() => ((ExpandCollapsePattern)Find(window, "OtherPersonNotes").GetCurrentPattern(ExpandCollapsePattern.Pattern))
            .Current.ExpandCollapseState == ExpandCollapseState.Collapsed);
        var list = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "PersonNotes"));
        if (list is not null && !list.Current.IsOffscreen)
            throw new InvalidOperationException("Ordinary Person-note reading still requires a permanent title list.");
    }

    private static void SelectTreePerson(AutomationElement window, string email, bool expectNavigation = true)
        => SelectTreePerson(window, email, expectNavigation ? PersonSelection.Mode.Ordinary : PersonSelection.Mode.ExpectedRejection);

    private static void SelectTreePerson(AutomationElement window, string email, PersonSelection.Mode mode) =>
        PersonSelection.Request(mode, () => AwaitLocalWorkIdle(window), () =>
    {
        EnsurePeopleBrowsing(window);
        AutomationElement? item = null;
        Await(() => (item = Find(window, "People").FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, email))) is not null);
        ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    }, () => Await(() => Find(window, "Email").Current.Name == email));

    private static void AssertBlockedNoteNavigation(AutomationElement window, string draft)
    {
        Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
        Await(() => ((SelectionItemPattern)Find(window, "avery@example.com")
            .GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected);
        if (Find(window, "Email").Current.Name != "avery@example.com" ||
            Value(window, "PersonNoteMarkdown") != draft)
            throw new InvalidOperationException("Navigation changed the owner or discarded an unsaved Person note.");
    }

    private static string Value(AutomationElement window, string id) =>
        ((ValuePattern)Find(window, id).GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
    private static string ReadingText(AutomationElement window) =>
        ((TextPattern)Find(window, "PersonNoteReading").GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1);
    private static void SelectTab(AutomationElement window, string id) =>
        ((SelectionItemPattern)Find(window, id).GetCurrentPattern(SelectionItemPattern.Pattern)).Select();

    private static void AssertNoteView(AutomationElement window, string kind, bool editing, bool writable = true)
    {
        Await(() =>
        {
            var tab = Find(window, $"{kind}Note{(editing ? "Edit" : "Read")}Tab");
            if (!((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected) return false;
            foreach (var suffix in new[] { "Title", "Markdown" })
            {
                var editor = window.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, $"{kind}Note{suffix}"));
                if (editing ? editor is null || editor.Current.IsEnabled != writable :
                    editor is not null && !editor.Current.IsOffscreen)
                    return false;
            }
            return true;
        });
    }

    private static void AssertEmptyNotes(AutomationElement window, string kind)
    {
        if (!Find(window, $"{kind}NotesEmpty").Current.Name.StartsWith("No ", StringComparison.Ordinal) ||
            !Find(window, $"New{kind}Note").Current.IsEnabled)
            throw new InvalidOperationException($"Empty {kind} notes lost their message or New note action.");
        var list = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, $"{kind}Notes"));
        if (list is not null && !list.Current.IsOffscreen)
            throw new InvalidOperationException($"Empty {kind} notes retain a blank permanent picker.");
    }

    private static void AssertNoEmptyInvitation(AutomationElement window, string kind)
    {
        var empty = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, $"{kind}NotesEmpty"));
        if (empty is not null && !empty.Current.IsOffscreen)
            throw new InvalidOperationException($"Unavailable, ambiguous or retained {kind} writing was presented as an empty collection.");
    }

    private static void AssertEmptyDocument(AutomationElement window, string kind)
    {
        AssertNoEmptyInvitation(window, kind);
        if (!Find(window, $"{kind}NoteEmptyBody").Current.Name.Contains("Choose Edit", StringComparison.Ordinal))
            throw new InvalidOperationException($"The exact empty {kind} document lost its purposeful Edit invitation.");
    }

    private static void NavigateMainReadingAndCapture(AutomationElement window, string readingId, string expected, string state)
    {
        var timer = Stopwatch.StartNew();
        void RequireBudget()
        {
            if (timer.Elapsed >= TimeSpan.FromSeconds(20))
                throw new TimeoutException("Main-workspace reading exceeded its original 20-second budget.");
        }
        void Wait(Func<bool> condition) => Await(() =>
        {
            RequireBudget();
            return condition();
        });
        var reading = Find(window, readingId);
        var range = ((TextPattern)reading.GetCurrentPattern(TextPattern.Pattern)).DocumentRange
            .FindText(expected, false, false) ?? throw new InvalidOperationException("Missing actual note prose: " + expected);
        var viewport = Find(window, "ProfileScroll");
        var scrolling = (ScrollPattern)viewport.GetCurrentPattern(ScrollPattern.Pattern);
        var identity = Find(window, "Email").Current;
        var owner = identity.Name;
        var identityBounds = identity.BoundingRectangle;
        bool TargetVisible()
        {
            RequireBudget();
            return !reading.Current.IsOffscreen && range.GetBoundingRectangles().Length > 0;
        }
        MainReadingNavigation.Position Position()
        {
            RequireBudget();
            var current = scrolling.Current;
            return new(current.VerticallyScrollable, current.VerticalScrollPercent, current.VerticalViewSize);
        }
        void Move(double percent)
        {
            var previous = scrolling.Current.VerticalScrollPercent;
            RequireBudget();
            Console.WriteLine($"MAIN-READING {state}: main viewport {previous:F4}% -> {percent:F4}%.");
            scrolling.SetScrollPercent(ScrollPattern.NoScroll, percent);
        }
        string Observe(string label, Func<string> read)
        {
            try { return label + "=" + read(); }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or
                System.Runtime.InteropServices.COMException)
            {
                return label + "=<diagnostic read failed: " + error.Message + ">";
            }
        }
        string Rectangles(System.Windows.Rect[] values) => string.Join(";", values.Select(value =>
            value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        string Metrics(string phase) => $"{phase}: reading={readingId}; target='{expected}'; " +
            Observe("window", () => $"{window.Current.BoundingRectangle}; offscreen={window.Current.IsOffscreen}") + "; " +
            Observe("reading", () => $"{reading.Current.BoundingRectangle}; offscreen={reading.Current.IsOffscreen}; " +
                $"attribution={reading.Current.HelpText}") + "; " +
            Observe("cachedRects", () => Rectangles(range.GetBoundingRectangles())) + "; " +
            Observe("freshRects", () =>
            {
                var fresh = ((TextPattern)reading.GetCurrentPattern(TextPattern.Pattern)).DocumentRange.FindText(expected, false, false);
                return fresh is null ? "<target missing>" : Rectangles(fresh.GetBoundingRectangles());
            }) + "; " +
            Observe("outerScroll", () =>
            {
                var observedViewport = Find(window, "ProfileScroll");
                var scroll = ((ScrollPattern)observedViewport.GetCurrentPattern(ScrollPattern.Pattern)).Current;
                return $"{observedViewport.Current.BoundingRectangle}; offscreen={observedViewport.Current.IsOffscreen}; " +
                    $"vertical={scroll.VerticallyScrollable}/{scroll.VerticalScrollPercent}/{scroll.VerticalViewSize}; " +
                    $"horizontal={scroll.HorizontallyScrollable}/{scroll.HorizontalScrollPercent}/{scroll.HorizontalViewSize}";
            });
        var before = Metrics("before-main-reading");
        try
        {
            MainReadingNavigation.Reveal(TargetVisible, Position, Move, Wait);
            Wait(TargetVisible);
            var target = range.GetBoundingRectangles()[0];
            var bounds = viewport.Current.BoundingRectangle;
            var current = scrolling.Current;
            var delta = target.Top + target.Height / 2 - (bounds.Top + bounds.Height / 2);
            if (current.VerticallyScrollable && Math.Abs(delta) > 1)
            {
                var scrollableHeight = bounds.Height * (100 - current.VerticalViewSize) / current.VerticalViewSize;
                var next = Math.Clamp(current.VerticalScrollPercent + 100 * delta / scrollableHeight, 0, 100);
                var previous = current.VerticalScrollPercent;
                if (Math.Abs(next - previous) > .001)
                {
                    Move(next);
                    Wait(() => next > previous ? scrolling.Current.VerticalScrollPercent > previous
                        : scrolling.Current.VerticalScrollPercent < previous);
                }
            }
            Wait(TargetVisible);
            Console.WriteLine($"READING-OBSERVATION {state}: {before}; {Metrics("after-main-reading")}");
        }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException or
            ElementNotAvailableException or System.Runtime.InteropServices.COMException)
        {
            Console.Error.WriteLine($"READING-OBSERVATION {state}: {before}; {Metrics("failure")}; {error}");
            CaptureFailureEvidence(window, state + "-failure");
            throw;
        }
        if (reading.Current.BoundingRectangle.Width / DpiScale(window) > 601 ||
            reading.TryGetCurrentPattern(ScrollPattern.Pattern, out var inner) && ((ScrollPattern)inner).Current.VerticallyScrollable ||
            scrolling.Current.HorizontallyScrollable)
            throw new InvalidOperationException("Owned/current/frozen prose lost its bounded measure or reintroduced an independent reading scroll.");
        if (Find(window, "Email").Current.Name != owner || Find(window, "Email").Current.BoundingRectangle != identityBounds)
            throw new InvalidOperationException("Main-workspace reading moved the anchored identity or changed the selected Person.");
        CaptureVisualEvidence(window, state);
    }
}
