using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void RunSmokeNotesSearchAndRefresh(string executable, string root)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var markdown = "# Private context\nMeeting with **Avery**.\nR&amp;D &#169; &#x1F680; &lt;script&gt;\n\n"
            + $"![Remote portrait](http://127.0.0.1:{port}/portrait.png)\n\n"
            + $"<img src=\"http://127.0.0.1:{port}/html.png\">\n\n"
            + $"[External reference](http://127.0.0.1:{port}/reference)";

        var workspace = Path.Combine(root, "notes-search-workspace");
        var photo = Path.Combine(root, "avery.png");
        CreatePhotoFixture(photo);
        var seedImport = $$"""
            {"schemaVersion":1,"batchId":"20000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":"casey@example.com"},
             {"email":"avery@example.com","displayName":"Avery Directory","preferredName":"Ave Preferred","alias":"avhandle",
              "officeNumber":"007B","jobTitle":"Scientist","managerEmail":"morgan@example.com"},
             {"email":"alex@example.com","displayName":"Alex Example","managerEmail":null,"isFavorite":true},
             {{string.Join(",", Enumerable.Range(1, 14).Select(i =>
                 $$"""{"email":"roster{{i:00}}@example.com","displayName":"M Roster {{i:00}}","managerEmail":null}"""))}}
             ,{{string.Join(",", Enumerable.Range(1, 6).Select(i =>
                 $$"""{"email":"browse{{i:00}}@example.com","displayName":"Z Browse {{i:00}}","managerEmail":null}"""))}}
             ,{{string.Join(",", Enumerable.Range(1, 14).Select(i =>
                 $$"""{"email":"tail{{i:00}}@example.com","displayName":"Z Tail {{i:00}}","managerEmail":null}"""))}}
             ,{"email":"tail02-rep01@example.com","displayName":"Z Tail 02 Report 01","managerEmail":"tail02@example.com"}
             ,{{string.Join(",", Enumerable.Range(1, 10).Select(i =>
                 $$"""{"email":"arch{{i:00}}@example.com","displayName":"A Arch {{i:00}}","managerEmail":null,"archived":true}"""))}}
             ,{{string.Join(",", Enumerable.Range(11, 10).Select(i =>
                 $$"""{"email":"arch{{i:00}}@example.com","displayName":"Z Arch {{i:00}}","managerEmail":null,"archived":true}"""))}}]}
            """;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) ||
                !seed.ApplyImport(seed.PreviewImport(seedImport).Id) ||
                !seed.EditPhoto("avery@example.com", photo))
                throw new InvalidOperationException("Failed seeding notes-search workspace: " + seed.Status);
        }
        using var peer = new SmokeSnapshotPeer(workspace);

        Process? process = null;
        try
        {
            process = Launch(executable);
            var window = Window(process);
            SetSettingsVisible(window, true);
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace, "alex@example.com");

            // 1. Person note & owned/inherited Team note Read/Edit + live FlowDocument loopback no-fetch
            OpenPerson(window, "casey@example.com", "morgan@example.com");
            AssertPhotoVisible(window);
            Click(window, "NewPersonNote");
            Await(() => Find(window, "PersonNoteTitle").Current.IsEnabled);
            AssertNoteView(window, "Person", editing: true);
            Set(window, "PersonNoteTitle", "Private meeting");
            Set(window, "PersonNoteMarkdown", markdown);
            Await(() => NoteFeedback(window, "Person").Contains("saved locally"));
            var personNoteId = SmokeNoteId(workspace, "avery@example.com", "Private meeting");
            SelectTab(window, "PersonNoteReadTab");
            AssertNoteView(window, "Person", editing: false);
            Await(() =>
            {
                var text = ReadingText(window);
                return text.Contains("Private context") && text.Contains("Meeting with Avery.") &&
                    text.Contains("R&D \u00a9 \U0001F680 <script>") && text.Contains("Image not loaded");
            });

            NavigateToManager(window, "morgan@example.com");
            Click(window, "NewTeamNote");
            Await(() => Find(window, "TeamNoteTitle").Current.IsEnabled);
            Set(window, "TeamNoteTitle", "Morgan context");
            Set(window, "TeamNoteMarkdown", $"# Cedar\nOwned Team writing\n![remote](http://127.0.0.1:{port}/team.png)");
            Await(() => NoteFeedback(window, "Team").Contains("saved locally"));
            SelectTab(window, "TeamNoteReadTab");
            AssertNoteView(window, "Team", editing: false);
            Await(() => TeamReadingText(window).Contains("Owned Team writing") && TeamReadingText(window).Contains("Image not loaded"));

            SelectTreePerson(window, "avery@example.com");
            ExpandCurrentTeamContext(window);
            Await(() => CurrentReadingText(window).Contains("Owned Team writing"));

            // 2. Locked-SQLite autosave rejection + retained writing across tree browse + Retry/Discard
            SelectTab(window, "PersonNoteEditTab");
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Set(window, "PersonNoteMarkdown", markdown + "\nRecovered draft.");
                Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
                Click(window, "NavigateManager");
                Await(() => CurrentPersonEmail(window) == "morgan@example.com");
                SelectTreePerson(window, "avery@example.com", recovery: true);
                SelectTab(window, "PersonNoteEditTab");
                AssertValue(window, "PersonNoteMarkdown", markdown + "\nRecovered draft.");
            }
            ReconcileSmokeLocalSaves(window);
            Click(window, "RetryPersonNoteSave");
            Await(() => NoteFeedback(window, "Person").Contains("saved locally"));
            Set(window, "PersonNoteTitle", "");
            Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
            Click(window, "DiscardPersonNoteDraft");
            Await(() => Find(window, "PersonNoteHeading").Current.Name == "Private meeting");
            SelectTab(window, "PersonNoteReadTab");
            AssertNoteView(window, "Person", editing: false);

            // 3. Grouped Search keyboard (4-step arrow check) + mouse activation
            TypeSearchQuery(window, "browse");
            Await(() => Find(window, "SearchCount").Current.Name == "People found: 6 — local profiles and notes");
            AssertQueryHighlight(window, "browse01@example.com");
            PressCopyKey(0x26);
            AssertQueryHighlight(window, "browse01@example.com");
            PressCopyKey(0x28);
            AssertQueryHighlight(window, "browse02@example.com");
            PressCopyKey(0x28);
            AssertQueryHighlight(window, "browse03@example.com");
            PressCopyKey(0x26);
            AssertQueryHighlight(window, "browse02@example.com");
            PressCopyKey(0x0D);
            AssertAcceptedSearchBrowsing(window, "browse02@example.com");
            AssertComfortableTreeReveal(window, "browse02@example.com", requireFocus: true);

            TypeSearchQuery(window, "avery");
            Await(() => Find(window, "SearchCount").Current.Name == "People found: 1 — local profiles and notes");
            var averyRow = SearchRows(window).Single();
            if (averyRow.Current.AutomationId != "avery@example.com" ||
                !averyRow.Current.HelpText.Contains("Profile: email") ||
                !averyRow.Current.HelpText.Contains("Directory name"))
                throw new InvalidOperationException("Grouped search must collapse multi-field matches to one Person row.");
            ClickSearchPerson(window, "avery@example.com");
            AssertAcceptedSearchBrowsing(window, "avery@example.com");

            // 4. Physical Ctrl+F/Ctrl+K + XBUTTON1/2 + Alt+Left/Right Person navigation history (with focus preservation & upper-third reveal)
            AssertPersonHistoryChrome(window);
            AssertSearchShortcut(window, () => Find(window, "ProfileHeading"), 0x46, "avery");
            AssertSearchShortcut(window, () => Find(window, "ProfileHeading"), 0x4B, "morgan");
            NavigateToManager(window, "morgan@example.com");
            MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "avery@example.com");
            MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "morgan@example.com");
            KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "avery@example.com");
            KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "morgan@example.com");
            KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: false, "avery@example.com");
            FocusControl(() => Find(window, "PersonBack"));
            Click(window, "PersonBack");
            Await(() => CurrentPersonEmail(window) == "browse02@example.com");
            AssertComfortableTreeReveal(window, "browse02@example.com", requireFocus: false);
            if (!Find(window, "PersonBack").Current.HasKeyboardFocus)
                throw new InvalidOperationException("Back navigation stole keyboard focus from PersonBack while still enabled.");
            KeyboardPersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "avery@example.com");
            Await(() =>
            {
                try
                {
                    var row = Find(window, "People").FindFirst(TreeScope.Descendants, new AndCondition(
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "avery@example.com"),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));
                    return row is not null && !row.Current.IsOffscreen;
                }
                catch (ElementNotAvailableException) { return false; }
            });
            if (!Find(window, "ProfileHeading").Current.HasKeyboardFocus)
                throw new InvalidOperationException("Forward navigation stole keyboard focus from ProfileHeading.");

            // 5. Favorites mouse handle drag-and-drop (cancel + reorder) + offscreen Favorite comfortable reveal & re-selection
            Click(window, "ToggleFavorite");
            Await(() => Find(window, "ToggleFavorite").Current.Name == "Unmark favorite");
            AssertFavoriteOrder(window, "alex@example.com", "avery@example.com");
            DragFavoriteHandle(window, "avery@example.com", "alex@example.com", cancel: true);
            AssertFavoriteOrder(window, "alex@example.com", "avery@example.com");
            if (CurrentPersonEmail(window) != "avery@example.com")
                throw new InvalidOperationException("Cancelled Favorite drag navigated away.");
            DragFavoriteHandle(window, "avery@example.com", "alex@example.com");
            AssertFavoriteOrder(window, "avery@example.com", "alex@example.com");
            if (CurrentPersonEmail(window) != "avery@example.com")
                throw new InvalidOperationException("Favorite handle drag navigated away.");

            Click(window, "PersonBack");
            Await(() => CurrentPersonEmail(window) == "browse02@example.com");
            Click(window, "ToggleFavorite");
            Await(() => Find(window, "ToggleFavorite").Current.Name == "Unmark favorite");
            AssertFavoriteOrder(window, "avery@example.com", "alex@example.com", "browse02@example.com");
            ClickFavoritePerson(window, "alex@example.com");
            Await(() => CurrentPersonEmail(window) == "alex@example.com");
            AwaitTreeRowOffscreen(window, "browse02@example.com");
            ClickFavoritePerson(window, "browse02@example.com");
            Await(() => CurrentPersonEmail(window) == "browse02@example.com");
            AssertComfortableTreeReveal(window, "browse02@example.com", requireFocus: false);
            Await(() => FavoriteRowElement(window, "browse02@example.com").Current.HasKeyboardFocus);
            var peopleScroll = (ScrollPattern)Find(window, "People").GetCurrentPattern(ScrollPattern.Pattern);
            if (peopleScroll.Current.VerticallyScrollable) peopleScroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
            AwaitTreeRowOffscreen(window, "browse02@example.com");
            ClickFavoritePerson(window, "browse02@example.com");
            AssertComfortableTreeReveal(window, "browse02@example.com", requireFocus: false);
            Await(() => FavoriteRowElement(window, "browse02@example.com").Current.HasKeyboardFocus);
            Click(window, "ToggleFavorite");
            Await(() => Find(window, "ToggleFavorite").Current.Name == "Mark favorite");
            AssertFavoriteOrder(window, "avery@example.com", "alex@example.com");
            AssertStationaryDirectTreeLeftClick(window, "roster02@example.com", "tail02@example.com");
            ClickFavoritePerson(window, "avery@example.com");
            Await(() => CurrentPersonEmail(window) == "avery@example.com");

            // 6. Live peer snapshot refresh + same-path green photo cache-busting + invalid snapshot warning/recovery
            PublishSmokeWorkspace(window, workspace, peer.Transport);
            if (!peer.Workflow.SyncNow())
                throw new InvalidOperationException("Peer failed to adopt latest snapshot: " + peer.Workflow.Synchronization.Summary);
            var sameTimestamp = File.GetLastWriteTimeUtc(photo);
            byte[] greenPixels = [0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255];
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, greenPixels, 8)));
            using (var file = File.Create(photo)) encoder.Save(file);
            File.SetLastWriteTimeUtc(photo, sameTimestamp);
            peer.Publish(source =>
                source.EditPreferredName("avery@example.com", "External Avery") &&
                source.EditPersonNote(personNoteId, "Private meeting", "# External context") &&
                source.EditPhoto("avery@example.com", photo));
            PublishSmokeWorkspace(window, workspace, peer.Transport);
            Await(() => Find(window, "ProfileHeading").Current.Name == "External Avery (Avery Directory)" &&
                ReadingText(window).Contains("External context"));
            var scroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
            if (scroll.Current.VerticallyScrollable) scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
            var windowBounds = window.Current.BoundingRectangle;
            if (!windowBounds.IsEmpty && windowBounds.Width >= 160 && windowBounds.Height >= 24)
            {
                // Move pointer off Favorites/photo so no retained hover tooltip obscures pixel probes.
                MoveAbsolutePointer(new Point(
                    Math.Clamp(windowBounds.Left + windowBounds.Width / 2, 4, GetSystemMetrics(0) - 5),
                    Math.Clamp(windowBounds.Top + 12, 4, GetSystemMetrics(1) - 5)));
            }
            Await(() =>
            {
                var bounds = Find(window, "PersonPhoto").Current.BoundingRectangle;
                if (bounds.IsEmpty || Find(window, "PersonPhoto").Current.IsOffscreen) return false;
                var dc = GetDC(IntPtr.Zero);
                try
                {
                    var color = GetPixel(dc, (int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
                    if (color == uint.MaxValue)
                        throw new InvalidOperationException("Interactive desktop is unavailable; GetPixel returned CLR_INVALID.");
                    return (color & 0xff) < 20 && ((color >> 8) & 0xff) > 240 && ((color >> 16) & 0xff) < 20;
                }
                finally { ReleaseDC(IntPtr.Zero, dc); }
            });

            var invalidSnapshot = Path.Combine(peer.Transport, "invalid.oesnapshot");
            File.WriteAllText(invalidSnapshot, "{invalid");
            SetSettingsVisible(window, true);
            Click(window, "SyncNow");
            Await(() => Find(window, "SyncNow").Current.IsEnabled &&
                Find(window, "SynchronizationStatus").Current.Name.Contains("failed", StringComparison.OrdinalIgnoreCase));
            SetSettingsVisible(window, false);
            Await(() =>
            {
                var state = ControlObservation.Capture(window, "OperationalNotice", "DismissNotice", "WorkspaceSaveStatus", "WorkspaceSyncStatus");
                return state.IsVisible("OperationalNotice") && state.IsVisible("DismissNotice") &&
                    state["WorkspaceSaveStatus"].Cached.ItemStatus == "Saved" &&
                    state["WorkspaceSyncStatus"].Cached.ItemStatus == "Warning";
            });
            Click(window, "DismissNotice");
            Await(() => !IsVisible(window, "OperationalNotice"));
            File.Delete(invalidSnapshot);
            SetSettingsVisible(window, true);
            Click(window, "SyncNow");
            Await(() => Find(window, "SynchronizationStatus").Current.Name.Contains("Locally saved and published."));
            SetSettingsVisible(window, false);
            Await(() => !IsVisible(window, "OperationalNotice") &&
                Find(window, "WorkspaceSyncStatus").Current.ItemStatus == "Published");

            // 7. PersonMore archival confirmation + ArchivedPeopleDisclosure + reopen
            RequestPersonArchival(window, archived: true, confirmed: true);
            Await(() => HasArchivedIdentity(window));
            AssertAbsentFromCurrentTree(window, "avery@example.com");
            ClosePublishedWorkspace(process, workspace);
            process.Dispose();
            process = null;

            process = Launch(executable);
            window = Window(process);
            Await(() => WorkspacePath(window) == Path.GetFullPath(workspace) && Activity(window) == "Ready");
            EnsurePeopleBrowsing(window);
            AssertFavoriteOrder(window, "avery@example.com", "alex@example.com");
            if (((ExpandCollapsePattern)Find(window, "ArchivedPeopleDisclosure").GetCurrentPattern(ExpandCollapsePattern.Pattern))
                .Current.ExpandCollapseState != ExpandCollapseState.Collapsed)
                throw new InvalidOperationException("ArchivedPeopleDisclosure should start collapsed on relaunch before Archived Favorite reveal.");
            ClickFavoritePerson(window, "avery@example.com");
            Await(() => CurrentPersonEmail(window) == "avery@example.com");
            AssertComfortableArchivedReveal(window, "avery@example.com", requireFocus: false);
            Await(() => FavoriteRowElement(window, "avery@example.com").Current.HasKeyboardFocus);
            AssertAbsentFromCurrentTree(window, "avery@example.com");
            if (!HasArchivedIdentity(window) || !ReadingText(window).Contains("External context"))
                throw new InvalidOperationException("Reopened archived Person lost archived status or synced note.");
            ClickFavoritePerson(window, "alex@example.com");
            Await(() => CurrentPersonEmail(window) == "alex@example.com");
            if (((ExpandCollapsePattern)Find(window, "ArchivedPeopleDisclosure").GetCurrentPattern(ExpandCollapsePattern.Pattern))
                .Current.ExpandCollapseState != ExpandCollapseState.Expanded)
                throw new InvalidOperationException("ArchivedPeopleDisclosure did not remain expanded after Archived Favorite reveal.");
            SelectArchivedPerson(window, "avery@example.com");
            if (!HasArchivedIdentity(window) || !ReadingText(window).Contains("External context"))
                throw new InvalidOperationException("Reopened archived Person lost archived status or synced note.");
            if (listener.Pending()) throw new InvalidOperationException("Markdown reading fetched remote content.");
            ClosePublishedWorkspace(process, workspace);
            Console.WriteLine("PASS: smoke-notes-search-and-refresh (notes Read/Edit + no-fetch, locked autosave + Retry/Discard, grouped Search 4-step, physical shortcuts/XBUTTON/Alt+Arrows, Favorites drag, live peer refresh + green photo cache-bust, archival + reopen).");
        }
        finally { if (process is not null) StopApplication(process); }
    }

    private static void SelectNote(AutomationElement window, string title, bool allowPendingLocalWork = false)
    {
        if (!allowPendingLocalWork) AwaitLocalWorkIdle(window);
        ExpandSection(window, "OtherPersonNotes");
        AutomationElement? item = null;
        Await(() => (item = Find(window, "PersonNotes").FindFirst(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, title)))) is not null);
        ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Await(() => Find(window, "PersonNoteHeading").Current.Name == title);
    }

    private static string ReadingText(AutomationElement window) =>
        ((TextPattern)Find(window, "PersonNoteReading").GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1);

    private static string TeamReadingText(AutomationElement window) =>
        ((TextPattern)Find(window, "TeamNoteReading").GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1);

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

    private static void ExpandSection(AutomationElement window, string id)
    {
        ControlReadiness.AwaitSectionExpansion(
            () => (ExpandCollapsePattern)Find(window, id).GetCurrentPattern(ExpandCollapsePattern.Pattern),
            expansion => expansion.Current.ExpandCollapseState == ExpandCollapseState.Expanded,
            expansion =>
            {
                try { expansion.Expand(); }
                catch (ElementNotAvailableException error)
                { throw new InvalidOperationException($"Actual UI section refused expansion: {id}", error); }
            }, Await);
    }

    private static void ExpandHistory(AutomationElement window) => ExpandSection(window, "HistoryAccess");
    private static void ExpandCurrentTeamContext(AutomationElement window) => ExpandSection(window, "CurrentTeamContext");

    private static string HistoricalReadingText(AutomationElement window)
    {
        ExpandHistory(window);
        return ((TextPattern)Find(window, "HistoricalTeamReading").GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1);
    }

    private static string CurrentReadingText(AutomationElement window)
    {
        ExpandCurrentTeamContext(window);
        return ((TextPattern)Find(window, "InheritedTeamReading").GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1);
    }

    private static void AssertCollapsedTeamWarnings(AutomationElement window, string email, string title)
    {
        ControlReadiness.AssertCollapsed(["CurrentTeamContext", "HistoryAccess"],
            section => ((ExpandCollapsePattern)Find(window, section).GetCurrentPattern(ExpandCollapsePattern.Pattern))
                .Current.ExpandCollapseState == ExpandCollapseState.Collapsed, Await);
        var scroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
        if (scroll.Current.VerticallyScrollable) scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
        Await(() => !Find(window, "InheritedTeamReviewWarnings").Current.IsOffscreen);
        var state = ControlObservation.Capture(window, "InheritedTeamReviewWarnings", "CurrentTeamAttribution", "InheritedTeamReading");
        var warning = state["InheritedTeamReviewWarnings"].Cached.Name;
        if (!warning.Contains(email) || !warning.Contains(title) || !warning.Contains("Needs review"))
            throw new InvalidOperationException("Collapsed inherited context concealed attributed review needs.");
        if (!state["CurrentTeamAttribution"].Cached.Name.Contains(email))
            throw new InvalidOperationException("Collapsed current context lost the ancestor's readable attribution.");
        if (state.IsVisible("InheritedTeamReading"))
            throw new InvalidOperationException("Collapsed inherited details still occupy the primary reading path.");
    }

    private static void EnsurePeopleBrowsing(AutomationElement window) =>
        ControlReadiness.PreparePeopleBrowsing(
            () => Value(window, "SearchQuery"), () => Set(window, "SearchQuery", ""),
            () => IsVisible(window, "OpenPeople") && !IsVisible(window, "PeopleNavigation"),
            () => Click(window, "OpenPeople"), () => IsVisible(window, "People"), Await);

    private static void SelectTreePerson(AutomationElement window, string email, bool recovery = false)
    {
        if (!recovery) AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        AutomationElement? item = null;
        Await(() => (item = Find(window, "People").FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, email))) is not null);
        ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Await(() => Find(window, "Email").Current.Name == email);
    }

    private static void SelectVisibleTreeReport(AutomationElement window, string managerEmail, string reportEmail)
    {
        AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        var tree = Find(window, "People");
        var scroll = (ScrollPattern)tree.GetCurrentPattern(ScrollPattern.Pattern);
        AutomationElement? FindRow(string email) => tree.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, email),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));
        bool HeaderVisible(AutomationElement row)
        {
            try
            {
                var header = row.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                if (header is null || header.Current.IsOffscreen || !row.Current.IsEnabled) return false;
                var bounds = header.Current.BoundingRectangle;
                var viewport = tree.Current.BoundingRectangle;
                return !bounds.IsEmpty && bounds.Left >= viewport.Left && bounds.Left < viewport.Right &&
                    bounds.Top >= viewport.Top && bounds.Bottom <= viewport.Bottom &&
                    header.TryGetClickablePoint(out var point) && viewport.Contains(point);
            }
            catch (ElementNotAvailableException) { return false; }
        }
        AutomationElement? manager = null;
        var report = TreeItemRealization.PrepareVisibleReport(
            exposeManager: () =>
            {
                if (scroll.Current.VerticallyScrollable) scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
                Await(() => (manager = FindRow(managerEmail)) is not null && HeaderVisible(manager));
            },
            expandManager: () =>
            {
                var expansion = (ExpandCollapsePattern)manager!.GetCurrentPattern(ExpandCollapsePattern.Pattern);
                TreeItemRealization.AwaitExpanded(true, () => expansion.Current.ExpandCollapseState == ExpandCollapseState.Expanded,
                    expansion.Expand, Await);
            },
            exposeReport: () =>
            {
                AutomationElement? candidate = null;
                Await(() => (candidate = FindRow(reportEmail)) is not null);
                ((ScrollItemPattern)candidate!.GetCurrentPattern(ScrollItemPattern.Pattern)).ScrollIntoView();
            },
            findCurrentVisibleReport: () => FindRow(reportEmail) is { } current && HeaderVisible(current) ? current : null,
            awaitState: Await);
        ((SelectionItemPattern)report.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Await(() => Find(window, "Email").Current.Name == reportEmail);
    }

    private static void SelectArchivedPerson(AutomationElement window, string email)
    {
        AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        AutomationElement? person = null;
        Await(() => (person = Find(window, "ArchivedPeople").FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, email))) is not null);
        ((SelectionItemPattern)person!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Await(() => Find(window, "Email").Current.Name == email);
    }

    private static bool HasArchivedIdentity(AutomationElement window) =>
        window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "PersonArchivalStatus")) is { } status &&
        !status.Current.IsOffscreen && status.Current.Name.StartsWith("Archived", StringComparison.Ordinal);

    private static void AssertAbsentFromCurrentTree(AutomationElement window, string email)
    {
        if (Find(window, "People").FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, email)) is not null)
            throw new InvalidOperationException("Archived Person remained in the ordinary current tree.");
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
        ((InvokePattern)action!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        AutomationElement? dialog = null;
        Await(() => (dialog = window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "PersonArchivalConfirmation")))) is not null);
        Click(dialog!, confirmed ? "ConfirmPersonArchival" : "CancelPersonArchival");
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
            throw new InvalidOperationException($"Person history arrows must remain labelled and beside search: back={back}, forward={forward}, query={query}.");
    }

    private static void MousePersonHistory(AutomationElement window, Func<AutomationElement> target,
        bool forward, string email)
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
        ControlReadiness.AwaitMousePersonHistory(true, email, () => ObservePersonIdentity(window),
            () => Value(window, "SearchQuery"), () => !target().Current.IsOffscreen, Await);
    }

    private static void KeyboardPersonHistory(AutomationElement window, Func<AutomationElement> focusTarget,
        bool forward, string email)
    {
        FocusControl(focusTarget);
        PressKeyChord(0x12, forward ? (byte)0x27 : (byte)0x25);
        ControlReadiness.AwaitMousePersonHistory(true, email, () => ObservePersonIdentity(window),
            () => Value(window, "SearchQuery"), () => !focusTarget().Current.IsOffscreen, Await);
    }

    private static void AssertSearchShortcut(AutomationElement window, Func<AutomationElement> focusTarget,
        byte key, string expectedQuery)
    {
        Set(window, "SearchQuery", expectedQuery);
        Await(() => Value(window, "SearchQuery") == expectedQuery);
        FocusControl(focusTarget);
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
        PressKeyChord(0x11, 0x41);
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

    private static void ClickSearchPerson(AutomationElement window, string email)
    {
        var result = SearchRows(window).Single(row => row.Current.AutomationId == email);
        var point = result.GetClickablePoint();
        if (!SetCursorPos((int)point.X, (int)point.Y))
            throw new InvalidOperationException("The hosted desktop could not position the search-result pointer.");
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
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

    private static bool OrdinarySearchProfileReady(ControlObservation controls, string email, NoteScope? retainedScope = null) =>
        controls.Contains("Email") && controls["Email"].Cached.Name == email && controls.IsVisible("ProfileHeading") &&
        !controls.IsVisible("SaveProfile") &&
        (!controls.IsVisible("PersonNoteEditTab") ||
            ((SelectionItemPattern)controls[retainedScope == NoteScope.Person ? "PersonNoteEditTab" : "PersonNoteReadTab"]
                .GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected) &&
        (!controls.IsVisible("TeamNoteEditTab") ||
            ((SelectionItemPattern)controls[retainedScope == NoteScope.Team ? "TeamNoteEditTab" : "TeamNoteReadTab"]
                .GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected);

    private static void AssertComfortableTreeReveal(AutomationElement window, string email, bool requireFocus)
    {
        Await(() =>
        {
            try
            {
                var tree = Find(window, "People");
                var viewport = tree.Current.BoundingRectangle;
                if (viewport.IsEmpty || viewport.Height <= 0) return false;
                var treeScroll = (ScrollPattern)tree.GetCurrentPattern(ScrollPattern.Pattern);
                if (treeScroll.Current.HorizontallyScrollable) return false;
                var row = tree.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, email),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));
                if (row is null || row.Current.IsOffscreen) return false;
                if (!((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected)
                    return false;
                if (requireFocus && !row.Current.HasKeyboardFocus) return false;
                var header = row.FindFirst(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                if (header is null || header.Current.IsOffscreen) return false;
                var bounds = header.Current.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Top < viewport.Top || bounds.Bottom > viewport.Bottom) return false;
                var relativeTop = (bounds.Top - viewport.Top) / viewport.Height;
                return relativeTop >= 0.20 && relativeTop <= 0.48;
            }
            catch (ElementNotAvailableException) { return false; }
        });
    }

    private static void AssertComfortableArchivedReveal(AutomationElement window, string email, bool requireFocus)
    {
        Await(() =>
        {
            try
            {
                var disclosure = (ExpandCollapsePattern)Find(window, "ArchivedPeopleDisclosure")
                    .GetCurrentPattern(ExpandCollapsePattern.Pattern);
                if (disclosure.Current.ExpandCollapseState != ExpandCollapseState.Expanded) return false;
                var list = Find(window, "ArchivedPeople");
                if (list.Current.IsOffscreen) return false;
                var viewport = list.Current.BoundingRectangle;
                if (viewport.IsEmpty || viewport.Height <= 0) return false;
                var row = list.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, email),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)));
                if (row is null || row.Current.IsOffscreen) return false;
                if (!((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected)
                    return false;
                if (requireFocus && !row.Current.HasKeyboardFocus) return false;
                var bounds = row.Current.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Top < viewport.Top || bounds.Bottom > viewport.Bottom) return false;
                var relativeTop = (bounds.Top - viewport.Top) / viewport.Height;
                return relativeTop >= 0.15 && relativeTop <= 0.55;
            }
            catch (ElementNotAvailableException) { return false; }
        });
    }

    private static void AwaitTreeRowOffscreen(AutomationElement window, string email)
    {
        Await(() =>
        {
            try
            {
                var row = Find(window, "People").FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, email),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));
                return row is null || row.Current.IsOffscreen;
            }
            catch (ElementNotAvailableException) { return true; }
        });
    }

    private static void ClickFavoritePerson(AutomationElement window, string email)
    {
        AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        Point target = default;
        Await(() =>
        {
            try
            {
                var row = FavoriteRowElement(window, email);
                if (row.Current.IsOffscreen) return false;
                var rowBounds = row.Current.BoundingRectangle;
                if (rowBounds.IsEmpty || rowBounds.Width < 40 || rowBounds.Height < 10) return false;
                var handle = row.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "FavoriteDragHandle"));
                var leftEdge = handle is not null && !handle.Current.BoundingRectangle.IsEmpty
                    ? Math.Max(rowBounds.Left, handle.Current.BoundingRectangle.Right + 6)
                    : rowBounds.Left + rowBounds.Width * 0.4;
                if (leftEdge >= rowBounds.Right - 4) return false;
                target = new Point((leftEdge + rowBounds.Right) / 2, rowBounds.Top + rowBounds.Height / 2);
                return true;
            }
            catch (ElementNotAvailableException) { return false; }
        });
        MoveAbsolutePointer(target);
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
    }

    private static void AssertStationaryDirectTreeLeftClick(AutomationElement window, string leafEmail, string collapsedManagerEmail)
    {
        AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        var tree = Find(window, "People");
        var treeScroll = (ScrollPattern)tree.GetCurrentPattern(ScrollPattern.Pattern);
        if (!treeScroll.Current.VerticallyScrollable)
            throw new InvalidOperationException("Expected People tree to be vertically scrollable before native left-click check.");

        AutomationElement? FindRow(string email) => tree.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, email),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));

        bool TryVisibleHeader(string email, out AutomationElement row, out Rect headerBounds, out Rect viewport)
        {
            row = null!;
            headerBounds = Rect.Empty;
            viewport = tree.Current.BoundingRectangle;
            try
            {
                if (viewport.IsEmpty || viewport.Height <= 0) return false;
                var candidate = FindRow(email);
                if (candidate is null || candidate.Current.IsOffscreen) return false;
                var header = candidate.FindFirst(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                if (header is null || header.Current.IsOffscreen) return false;
                var bounds = header.Current.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Height <= 0 || bounds.Width <= 4) return false;
                if (bounds.Top < viewport.Top || bounds.Bottom > viewport.Bottom) return false;
                row = candidate;
                headerBounds = bounds;
                return true;
            }
            catch (ElementNotAvailableException) { return false; }
        }

        // 1. Native physical left-click on a fully visible non-Manager row keeps its header stationary.
        treeScroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
        Rect leafBefore = Rect.Empty;
        Await(() => TryVisibleHeader(leafEmail, out _, out leafBefore, out _));
        MoveAbsolutePointer(new Point(leafBefore.Left + Math.Min(24, leafBefore.Width / 2), leafBefore.Top + leafBefore.Height / 2));
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        Await(() =>
        {
            try
            {
                return CurrentPersonEmail(window) == leafEmail &&
                    FindRow(leafEmail) is { } selected &&
                    ((SelectionItemPattern)selected.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected &&
                    selected.Current.HasKeyboardFocus;
            }
            catch (ElementNotAvailableException) { return false; }
        });
        Thread.Sleep(150);
        if (!TryVisibleHeader(leafEmail, out _, out var leafAfter, out _) ||
            Math.Abs(leafAfter.Top - leafBefore.Top) > 2.0 ||
            treeScroll.Current.HorizontallyScrollable)
            throw new InvalidOperationException(
                $"Direct native left-click on visible row {leafEmail} moved its header (before Top={leafBefore.Top:F1}, after Top={leafAfter.Top:F1}).");

        // 2. Position a collapsed Manager at the bottom edge of the tree viewport and physically left-click its header:
        //    its Direct report expands below the bottom edge while the clicked Manager header stays stationary.
        var positioned = false;
        Rect managerBefore = Rect.Empty;
        AutomationElement? managerRow = null;
        for (double percent = 0; percent <= 100 && !positioned; percent += 2)
        {
            treeScroll.SetScrollPercent(ScrollPattern.NoScroll, percent);
            Thread.Sleep(30);
            if (TryVisibleHeader(collapsedManagerEmail, out var candidate, out var bounds, out var viewport) &&
                bounds.Bottom <= viewport.Bottom - 2 &&
                viewport.Bottom - bounds.Bottom <= Math.Max(bounds.Height * 2.0, 64))
            {
                managerRow = candidate;
                managerBefore = bounds;
                positioned = true;
            }
        }
        if (!positioned || managerRow is null)
            throw new InvalidOperationException($"Could not position collapsed Manager {collapsedManagerEmail} near the bottom edge of People.");

        var expandPattern = (ExpandCollapsePattern)managerRow.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        if (expandPattern.Current.ExpandCollapseState != ExpandCollapseState.Collapsed)
            throw new InvalidOperationException($"Expected {collapsedManagerEmail} to be collapsed before native left-click.");

        MoveAbsolutePointer(new Point(managerBefore.Left + Math.Min(24, managerBefore.Width / 2), managerBefore.Top + managerBefore.Height / 2));
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        Await(() =>
        {
            try
            {
                return CurrentPersonEmail(window) == collapsedManagerEmail &&
                    FindRow(collapsedManagerEmail) is { } expanded &&
                    ((SelectionItemPattern)expanded.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected &&
                    expanded.Current.HasKeyboardFocus &&
                    ((ExpandCollapsePattern)expanded.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState == ExpandCollapseState.Expanded;
            }
            catch (ElementNotAvailableException) { return false; }
        });
        Thread.Sleep(150);
        if (!TryVisibleHeader(collapsedManagerEmail, out _, out var managerAfter, out _) ||
            Math.Abs(managerAfter.Top - managerBefore.Top) > 2.0 ||
            treeScroll.Current.HorizontallyScrollable)
            throw new InvalidOperationException(
                $"Direct native left-click on bottom-edge collapsed Manager {collapsedManagerEmail} moved its header after expansion (before Top={managerBefore.Top:F1}, after Top={managerAfter.Top:F1}).");
    }

    private static void AssertAcceptedSearchBrowsing(AutomationElement window, string email)
    {
        ControlReadiness.AwaitSearchBrowsing(() => IsVisible(window, "OpenPeople"),
            isCompact =>
            {
                var controls = ControlObservation.Capture(window,
                    [.. OrdinaryProfileControls, "SearchQuery", "PeopleNavigation", "OpenPeople", "People", "Favorites"]);
                return ((ValuePattern)controls["SearchQuery"].GetCurrentPattern(ValuePattern.Pattern)).Current.Value == "" &&
                    OrdinarySearchProfileReady(controls, email) &&
                    (isCompact ? !controls.IsVisible("PeopleNavigation") && controls["OpenPeople"].Cached.HasKeyboardFocus
                        : controls.IsVisible("People") && controls.IsVisible("Favorites"));
            }, Await);
    }

    private static void AssertSearchReading(AutomationElement window, string expected, string readingId = "PersonNoteReading") =>
        ControlReadiness.AwaitReading(
            () => ((TextPattern)Find(window, readingId).GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1),
            expected, Await);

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
        Rect destination = default;
        Await(() =>
        {
            var row = FavoriteRowElement(window, before);
            destination = row.Current.BoundingRectangle;
            return !row.Current.IsOffscreen && destination.Width > 30 && destination.Height > 6;
        });
        var end = new Point(destination.Left + destination.Width / 2, destination.Top + 2);
        MoveAbsolutePointer(start);
        mouse_event(2, 0, 0, 0, 0);
        try
        {
            Thread.Sleep(100);
            for (var step = 1; step <= 4; step++)
            {
                MoveAbsolutePointer(new(start.X + (end.X - start.X) * step / 4,
                    start.Y + (end.Y - start.Y) * step / 4));
                Thread.Sleep(75);
            }
            if (cancel) PressCopyKey(0x1B);
        }
        finally { mouse_event(4, 0, 0, 0, 0); }
    }
}
