using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void RunSmokeResponsiveLayout(string executable, string root)
    {
        var workspace = Path.Combine(root, "responsive-workspace");
        var photo = Path.Combine(root, "avery.png");
        CreatePhotoFixture(photo);
        var longProse = "# Orchid\nPrivate Person writing\n\n" + string.Join("\n\n", Enumerable.Range(1, 32).Select(i =>
            $"Private Person writing paragraph {i}. Keep decisions and their context readable while the same Person identity remains anchored."));

        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            const string import = """
                {"schemaVersion":1,"batchId":"13000000-0000-4000-8000-000000000001",
                 "observedAt":"2026-11-06T17:00:00Z","people":[
                 {"email":"avery@example.com","displayName":"Avery Directory","preferredName":"Ave Preferred","alias":"avhandle",
                  "jobTitle":"Scientist","department":"Research","officeBuilding":"Juniper","officeNumber":"007B",
                  "officeState":"Ontario","officeCountry":"Canada","linkedInProfileUrl":"https://www.linkedin.com/in/fictitious-avery",
                  "managerEmail":"morgan@example.com"},
                 {"email":"morgan@example.com","displayName":"Morgan","managerEmail":null},
                 {"email":"alex@example.com","displayName":"Alex","managerEmail":null,"isFavorite":true},
                 {"email":"menu-outside@example.com","displayName":"Outside nested","managerEmail":"alex@example.com"},
                 {"email":"menu-outside-leaf@example.com","displayName":"Outside leaf","managerEmail":"menu-outside@example.com"},
                 {"email":"v-longread@example.com","displayName":"Alexandra Reference with a deliberately long Directory name for accessible Person reading","managerEmail":null}]}
                """;
            if (!seed.OpenWorkspace(workspace) ||
                !seed.ApplyImport(seed.PreviewImport(import).Id) ||
                !seed.EditPhoto("avery@example.com", photo) ||
                seed.CreatePersonNote("avery@example.com", "Individual context", longProse) is null ||
                seed.CreateTeamNote("morgan@example.com", "Morgan context", "# Morgan team\nInherited team guidance") is null ||
                !seed.EditPersonText("morgan@example.com", PersonTextField.JobTitle, "Engineering Director"))
                throw new InvalidOperationException("Failed seeding responsive workspace: " + seed.Status);
        }

        Process? process = null;
        try
        {
            process = Launch(executable);
            var window = Window(process);
            SetSettingsVisible(window, true);
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace, "alex@example.com");
            OpenPerson(window, "morgan@example.com");
            AssertPhotoVisible(window);

            var scale = DpiScale(window);
            var windowPattern = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
            Rect Bounds(string id) => Find(window, id).Current.BoundingRectangle;

            // 1. 700x500 compact breakpoint: overlay + ScreenContrast dimming + dismiss focus + 1 compact context-menu run + collapsed inherited warning + inline form Tab-through
            ResizeWindow(window, 700, 500);
            Await(() => IsVisible(window, "OpenPeople") && !IsVisible(window, "People"));
            var compactToolbar = ControlObservation.Capture(window, "OpenPeople", "PersonBack", "SearchQuery",
                "WorkspaceSaveStatus", "WorkspaceSyncStatus", "OpenSettings");
            if (compactToolbar.Bounds("PersonBack").Left < compactToolbar.Bounds("OpenPeople").Right - scale ||
                compactToolbar.Bounds("WorkspaceSyncStatus").Right > compactToolbar.Bounds("OpenSettings").Left + scale)
                throw new InvalidOperationException("Compact toolbar ordering broke at 700x500.");

            var beforeOverlay = Bounds("ProfileScroll");
            var sample = new Rect(beforeOverlay.Left + beforeOverlay.Width * .6, beforeOverlay.Top + 8 * scale,
                beforeOverlay.Width * .4 - 24 * scale, beforeOverlay.Height - 16 * scale);
            var baselineContrast = ScreenContrast(sample);
            if (baselineContrast < 40)
                throw new InvalidOperationException("Compact viewport lacks readable Person content for ScreenContrast backdrop check.");

            Click(window, "OpenPeople");
            Await(() => IsVisible(window, "People"));
            var overlay = ControlObservation.Capture(window, "ProfileScroll", "PeopleNavigation", "OpenPeople");
            if (overlay.Bounds("ProfileScroll") != beforeOverlay || overlay.Bounds("PeopleNavigation").Width / scale > 361)
                throw new InvalidOperationException("Compact People overlay narrowed or moved the Person workspace.");
            if (sample.Left <= overlay.Bounds("PeopleNavigation").Right ||
                !SetCursorPos((int)(sample.Left + sample.Width / 2), (int)(sample.Top + sample.Height / 2)))
                throw new InvalidOperationException("Could not hover compact overlay backdrop.");
            var hover = Stopwatch.StartNew();
            Await(() =>
            {
                if (hover.ElapsedMilliseconds < 100) return false;
                var dimmed = ScreenContrast(sample);
                return dimmed >= baselineContrast * 0.5 && dimmed <= baselineContrast * 0.92;
            });

            // Click backdrop to dismiss and restore focus to OpenPeople
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
            AwaitCompactPeopleOverlayDismissed(window, requireOpenPeopleFocus: true);

            // Reopen overlay + Escape dismiss focus
            Click(window, "OpenPeople");
            Await(() => IsVisible(window, "People"));
            PressCopyKey(0x1B);
            AwaitCompactPeopleOverlayDismissed(window, requireOpenPeopleFocus: true);

            // ReportingTreeView context-menu run #1 (compact: mouse + Shift+F10 + Apps key)
            AssertReportingTreeMenu(window, "morgan@example.com", "avery@example.com", "compact-700-500");

            // 1 collapsed inherited-warning check at 700x500
            AssertCollapsedTeamWarnings(window, "morgan@example.com", "Morgan context");

            // Inline profile form viewport Tab-through at 700x500
            BeginProfileEditing(window);
            var formScroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
            if (formScroll.Current.HorizontallyScrollable)
                throw new InvalidOperationException("Compact inline profile editing required horizontal page scrolling.");
            if (formScroll.Current.VerticallyScrollable) formScroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
            var formHeader = ControlObservation.Capture(window, "Email", "SaveProfile", "CancelProfile", "ChoosePhoto", "ClearPhoto", "ProfileScroll");
            var identityBounds = formHeader.Bounds("Email");
            var saveBounds = formHeader.Bounds("SaveProfile");
            if (Math.Max(saveBounds.Bottom, formHeader.Bounds("CancelProfile").Bottom) > formHeader.Bounds("ProfileScroll").Top + scale)
                throw new InvalidOperationException("Compact profile Save/Cancel actions did not stay above ProfileScroll.");
            Find(window, "DirectoryNameEditor").SetFocus();
            Await(() => Find(window, "DirectoryNameEditor").Current.HasKeyboardFocus);
            foreach (var id in new[] { "DirectoryNameEditor", "Alias", "JobTitle", "Department",
                "OfficeBuilding", "OfficeNumber", "OfficeState", "OfficeCountry", "LinkedInProfileUrl", "ManagerChoice" })
            {
                var editor = Find(window, id);
                Await(() => editor.Current.HasKeyboardFocus && !editor.Current.IsOffscreen);
                var field = ControlObservation.Capture(window, id, "ProfileScroll", "Email", "SaveProfile");
                var bounds = field.Bounds(id);
                var viewport = field.Bounds("ProfileScroll");
                if (bounds.Width / scale < 180 || bounds.Left < viewport.Left - scale || bounds.Right > viewport.Right + scale ||
                    bounds.Top < viewport.Top - scale || bounds.Bottom > viewport.Bottom + scale ||
                    field.Bounds("Email") != identityBounds || field.Bounds("SaveProfile") != saveBounds)
                    throw new InvalidOperationException($"Compact inline profile field {id} clipped or shifted header: {bounds} vs {viewport}.");
                if (id is "LinkedInProfileUrl")
                {
                    PressCopyKey(0x09);
                    if (window.FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.AutomationIdProperty, "OpenLinkedIn")) is { } openLinkedIn &&
                        !openLinkedIn.Current.IsOffscreen && openLinkedIn.Current.IsEnabled)
                    {
                        Await(() => openLinkedIn.Current.HasKeyboardFocus);
                        PressCopyKey(0x09);
                    }
                }
                else if (id is not "ManagerChoice")
                {
                    PressCopyKey(0x09);
                }
            }
            CancelProfileEditing(window);

            // 2. Exact 959 vs 960 compact/wide breakpoint switch
            var chrome = window.Current.BoundingRectangle.Width / scale - Bounds("AdaptiveWorkspace").Width / scale;
            ResizeWindow(window, 959 + chrome, 900);
            Await(() => IsVisible(window, "OpenPeople") && !IsVisible(window, "People"));
            ResizeWindow(window, 960 + chrome, 900);
            Await(() => !IsVisible(window, "OpenPeople") && IsVisible(window, "People") &&
                Bounds("PeopleNavigation").Width / scale >= 239);

            // 3. 1920x1080 maximized: wide context-menu run #2 + 600 DIP prose cap + Segoe UI TextPattern + anchored scroll + PeopleDivider drag/nudge + narrow-pane photo/initials + percentage resize/reopen
            windowPattern.SetWindowVisualState(WindowVisualState.Maximized);
            Await(() => windowPattern.Current.WindowVisualState == WindowVisualState.Maximized);

            // ReportingTreeView context-menu run #2 (wide: mouse + Shift+F10 + Apps key)
            AssertReportingTreeMenu(window, "morgan@example.com", "avery@example.com", "wide-maximized");

            var host = Bounds("AdaptiveWorkspace");
            DragDivider(window, "PeopleDivider", host.Left + 20);
            Await(() => Math.Abs(Bounds("PeopleNavigation").Width / scale - 240) < 2);

            var reading = Find(window, "PersonNoteReading");
            reading.SetFocus();
            Await(() => !reading.Current.IsOffscreen);
            var text = (TextPattern)reading.GetCurrentPattern(TextPattern.Pattern);
            var prose = text.DocumentRange.FindText("Private Person writing", false, false)
                ?? throw new InvalidOperationException("Actual note prose is missing.");
            prose.ScrollIntoView(true);
            var readingWidth = reading.Current.BoundingRectangle.Width / scale;
            if (Bounds("NotesPane").Width / scale <= 650 || readingWidth < 599 || readingWidth > 601 || prose.GetBoundingRectangles().Length == 0)
                throw new InvalidOperationException($"Wide note reading violated 600-DIP prose cap: reading={readingWidth}, notesPane={Bounds("NotesPane").Width / scale}.");
            var font = prose.GetAttributeValue(TextPattern.FontSizeAttribute);
            if (font is not double size || size < 10.5 || !Equals(prose.GetAttributeValue(TextPattern.FontNameAttribute), "Segoe UI"))
                throw new InvalidOperationException("Actual rendered note prose lost readable Segoe UI >= 10.5pt typography.");

            var personScroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
            if (!personScroll.Current.VerticallyScrollable)
                throw new InvalidOperationException("Long note did not make ProfileScroll vertically scrollable.");
            personScroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
            var anchored = ControlObservation.Capture(window, "ProfileHeading", "Email", "ProfileSummary");
            var anchoredPhoto = AssertPhotoCircle(window);
            personScroll.SetScrollPercent(ScrollPattern.NoScroll, 40);
            Await(() => personScroll.Current.VerticalScrollPercent > 39);
            var scrolled = ControlObservation.Capture(window, "ProfileHeading", "Email", "ProfileSummary");
            if (scrolled.Bounds("ProfileHeading") != anchored.Bounds("ProfileHeading") ||
                scrolled.Bounds("Email") != anchored.Bounds("Email") ||
                AssertPhotoCircle(window) != anchoredPhoto ||
                scrolled.Bounds("ProfileSummary").Top >= anchored.Bounds("ProfileSummary").Top - 100 * scale ||
                reading.Current.IsOffscreen)
                throw new InvalidOperationException("Anchored identity/photo moved or long prose did not share ProfileScroll.");
            if (reading.TryGetCurrentPattern(ScrollPattern.Pattern, out var inner) && ((ScrollPattern)inner).Current.VerticallyScrollable)
                throw new InvalidOperationException("Read-mode notes reintroduced an independent vertical scrollbar.");
            personScroll.SetScrollPercent(ScrollPattern.NoScroll, 0);

            // PeopleDivider keyboard nudge (+10 / -10 DIP) & narrow Person pane (408 DIP) photo/initials check
            var divider = Find(window, "PeopleDivider");
            divider.SetFocus();
            Await(() => divider.Current.HasKeyboardFocus);
            var previousPeople = Bounds("PeopleNavigation").Width;
            PressCopyKey(0x27);
            Await(() => Math.Abs(Bounds("PeopleNavigation").Width - previousPeople - 10 * scale) < scale);

            DragDivider(window, "PeopleDivider", Bounds("AdaptiveWorkspace").Right - 20);
            Await(() => Math.Abs(Bounds("ProfileScroll").Width / scale - 408) < 2);
            var narrowPhoto = AssertPhotoCircle(window);
            AssertPhotoVisible(window);
            NavigateToManager(window, "morgan@example.com");
            AssertInitialsCircle(window, "M", narrowPhoto);
            SelectVisibleTreeReport(window, "morgan@example.com", "avery@example.com");
            AssertPhotoVisible(window);

            divider.SetFocus();
            Await(() => divider.Current.HasKeyboardFocus);
            previousPeople = Bounds("PeopleNavigation").Width;
            PressCopyKey(0x25);
            Await(() => Math.Abs(Bounds("PeopleNavigation").Width - previousPeople + 10 * scale) < scale);

            // Percentage resize & reopen persistence
            host = Bounds("AdaptiveWorkspace");
            DragDivider(window, "PeopleDivider", host.Left + (host.Width - 8 * scale) * .27);
            Await(() => Math.Abs(RenderedPeoplePercent(window) - 27) < 1);
            var preferred = RenderedPeoplePercent(window);
            ResizeWindow(window, 1100, 900);
            Await(() => Math.Abs(RenderedPeoplePercent(window) - preferred) <= .5);
            windowPattern.SetWindowVisualState(WindowVisualState.Maximized);
            Await(() => windowPattern.Current.WindowVisualState == WindowVisualState.Maximized &&
                Math.Abs(RenderedPeoplePercent(window) - preferred) <= .5);

            var beforeReopen = WorkspaceFixtures.Bytes(workspace);
            CloseLocalOnlyWorkspace(process);
            process.Dispose();
            process = null;

            var savedPrefs = ReadSmokeWorkspacePreferences().GetPaneProportions(workspace)
                ?? throw new InvalidOperationException("Saved pane proportions missing after close.");
            if (Math.Abs(savedPrefs.PeoplePercent - preferred) >= .5)
                throw new InvalidOperationException($"Persisted PeoplePercent ({savedPrefs.PeoplePercent}) drifted from dragged {preferred}.");

            process = Launch(executable);
            window = Window(process);
            AwaitRestoredWorkspace(window, workspace, "avery@example.com");
            if (ReadSmokeWorkspacePreferences().GetPaneProportions(workspace) != savedPrefs)
                throw new InvalidOperationException("Reopen overwrote persisted People width preference.");
            AssertWorkspaceBytes(workspace, beforeReopen);
            CloseLocalOnlyWorkspace(process);
            Console.WriteLine("PASS: smoke-responsive-layout (700x500 overlay/ScreenContrast/collapsed-warning/inline-Tab, 959 vs 960 switch, 1920x1080 600-DIP/Segoe UI/anchored scroll/PeopleDivider/narrow photo+initials/resize+reopen, 2 context-menu runs).");
        }
        finally { if (process is not null) StopApplication(process); }
    }

    private static AutomationElement? ReportingMenu(AutomationElement window) =>
        AutomationElement.RootElement.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu),
            new PropertyCondition(AutomationElement.ClassNameProperty, "ContextMenu")))
        .Cast<AutomationElement>().FirstOrDefault(menu => !menu.Current.IsOffscreen);

    private static void RightClickReportingRow(AutomationElement window, AutomationElement row, string state,
        AutomationElement? peopleTree = null)
    {
        var bounds = row.Current.BoundingRectangle;
        var viewport = (peopleTree ?? Find(window, "People")).Current.BoundingRectangle;
        var (x, y) = TreeItemRealization.ReportingHeaderPoint(
            (bounds.Left, bounds.Top, bounds.Width, bounds.Height),
            (viewport.Left, viewport.Top, viewport.Width, viewport.Height), DpiScale(window));
        if (!viewport.Contains(new Point(x, y)) || row.Current.IsOffscreen || !SetCursorPos((int)x, (int)y))
            throw new InvalidOperationException($"The reporting row header is not reachable at {state}: {row.Current.AutomationId}, {bounds}, {viewport}.");
        mouse_event(8, 0, 0, 0, 0);
        mouse_event(16, 0, 0, 0, 0);
    }

    private static void AssertReportingTreeMenu(AutomationElement window, string managerEmail, string reportEmail, string state)
    {
        HarnessRuntime.Run("native-reporting-tree-menu-" + state, () =>
        {
            var initial = ControlObservation.Capture(window, "Email", "PeopleNavigation", "OpenPeople");
            var panelWasOpen = initial.IsVisible("PeopleNavigation");
            var compact = initial.IsVisible("OpenPeople");
            var owner = initial["Email"].Cached.Name;
            EnsurePeopleBrowsing(window);

            var peopleTree = Find(window, "People");
            var treeScroll = (ScrollPattern)peopleTree.GetCurrentPattern(ScrollPattern.Pattern);
            ControlReadiness.ScrollToTopIfScrollable(() => treeScroll.Current.VerticallyScrollable,
                () => treeScroll.SetScrollPercent(ScrollPattern.NoScroll, 0));

            AutomationElement Row(string email) => Find(peopleTree, email, ControlType.TreeItem);
            ExpandCollapsePattern Expansion(string email) => (ExpandCollapsePattern)Row(email).GetCurrentPattern(ExpandCollapsePattern.Pattern);
            void ToggleDisclosure(string email)
            {
                var arrow = Row(email).FindFirst(TreeScope.Children, new AndCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "Expander"),
                    new PropertyCondition(AutomationElement.NameProperty, "Expand or collapse reporting subtree")))
                    ?? throw new InvalidOperationException($"Missing Expander toggle for {email} at {state}.");
                ((TogglePattern)arrow.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            }
            void ActFromMenu(string action, bool keyboard, string[] expected)
            {
                AutomationElement? menu = null;
                Await(() => (menu = ReportingMenu(window)) is not null);
                var items = menu!.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
                    .Cast<AutomationElement>().Where(item => !item.Current.IsOffscreen).ToArray();
                if (!items.Select(item => item.Current.Name).SequenceEqual(expected) || items.Any(item => !item.Current.IsEnabled))
                    throw new InvalidOperationException($"Tree menu actions mismatch at {state}: expected [{string.Join(", ", expected)}], actual [{string.Join(", ", items.Select(i => i.Current.Name))}].");
                var index = Array.FindIndex(items, item => item.Current.Name == action);
                if (keyboard)
                {
                    for (var i = 0; i <= index; i++) PressCopyKey(0x28);
                    PressCopyKey(0x0D);
                }
                else PrimaryClick(() => items[index]);
                var expectedState = action == "Expand subtree" ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
                Await(() => ReportingMenu(window) is null &&
                    (action == "Collapse other branches" || Expansion(managerEmail).Current.ExpandCollapseState == expectedState));
                if (CurrentPersonEmail(window) != owner)
                    throw new InvalidOperationException($"Tree context menu action '{action}' changed open Person at {state}.");
            }

            // Prepare manager + outside branches expanded
            TreeItemRealization.PrepareMenuBranches([managerEmail, "alex@example.com", "menu-outside@example.com"],
                email => Expansion(email).Current.ExpandCollapseState == ExpandCollapseState.Expanded,
                (email, _) => ToggleDisclosure(email), Await);

            void ScrollRowVisible(string email)
            {
                var row = Row(email);
                if (row.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var itemScroll))
                    ((ScrollItemPattern)itemScroll).ScrollIntoView();
                Await(() => !Row(email).Current.IsOffscreen);
            }

            // Mouse: Collapse other branches on leaf -> focus selected leaf so Collapse subtree moves focus to manager -> Expand subtree
            ScrollRowVisible(reportEmail);
            RightClickReportingRow(window, Row(reportEmail), state, peopleTree);
            ActFromMenu("Collapse other branches", keyboard: false, ["Collapse other branches"]);
            if (Expansion("alex@example.com").Current.ExpandCollapseState != ExpandCollapseState.Collapsed)
                throw new InvalidOperationException($"Collapse other branches did not collapse outside branch at {state}.");
            ScrollRowVisible(reportEmail);
            Row(reportEmail).SetFocus();
            Await(() => Row(reportEmail).Current.HasKeyboardFocus);
            ScrollRowVisible(managerEmail);
            RightClickReportingRow(window, Row(managerEmail), state, peopleTree);
            ActFromMenu("Collapse subtree", keyboard: false, ["Collapse subtree"]);
            Await(() => Row(managerEmail).Current.HasKeyboardFocus);
            ScrollRowVisible(managerEmail);
            RightClickReportingRow(window, Row(managerEmail), state, peopleTree);
            ActFromMenu("Expand subtree", keyboard: false, ["Expand subtree"]);
            Await(() => Row(managerEmail).Current.HasKeyboardFocus);

            // Keyboard: Shift+F10 and Apps key on focused manager row
            foreach (var appsKey in new[] { true, false })
            {
                Await(() => Row(managerEmail).Current.HasKeyboardFocus);
                void OpenMenu()
                {
                    if (appsKey) PressCopyKey(0x5D);
                    else
                    {
                        keybd_event(0x10, 0, 0, 0);
                        try { PressCopyKey(0x79); }
                        finally { keybd_event(0x10, 0, 2, 0); }
                    }
                }
                OpenMenu();
                ActFromMenu("Collapse subtree", keyboard: true, ["Collapse subtree"]);
                Await(() => Row(managerEmail).Current.HasKeyboardFocus);
                OpenMenu();
                ActFromMenu("Expand subtree", keyboard: true, ["Expand subtree"]);
                Await(() => Row(managerEmail).Current.HasKeyboardFocus);
            }

            if (compact && !panelWasOpen)
                DismissCompactPeopleOverlay(window);
        });
    }
}
