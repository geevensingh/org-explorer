using Microsoft.Extensions.Time.Testing;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Globalization;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private sealed class CountingFakeTimeProvider : FakeTimeProvider
    {
        public int CreatedTimers { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            CreatedTimers++;
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static void VerifySelectionDrivenTreeGrowth(Type type, string settings, Func<Window, string?> chooseFolder)
    {
        var folder = Path.Combine(settings, "selection-tree-growth");
        var people = new[]
        {
            new { email = "manager00@example.com", displayName = "Manager 00", managerEmail = (string?)null },
            new { email = "manager01@example.com", displayName = "Manager 01", managerEmail = (string?)"manager00@example.com" },
            new { email = "person00@example.com", displayName = "Alexandra Subramanian (PARTNER SERVICES LIMITED)",
                managerEmail = (string?)"manager01@example.com" }
        };
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!seed.OpenWorkspace(folder) || !seed.ApplyImport(seed.PreviewImport(JsonSerializer.Serialize(new
                { schemaVersion = 1, batchId = Guid.NewGuid(), observedAt = "2026-12-12T00:00:00Z", people })).Id))
                throw new InvalidOperationException("Selection-driven tree fixture failed: " + seed.Status);
        var preferences = Path.Combine(settings, "workspace-settings.json");
        if (!new WorkspaceSettings(preferences).SetPaneProportions(folder, new(25, 35)))
            throw new InvalidOperationException("Selection-driven tree preference fixture failed.");
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), chooseFolder, (Action<string>)(_ => { })], null)!;
        try
        {
            ChooseCompiledWorkspace(window, folder);
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility == Visibility.Visible)
                ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var root = (FrameworkElement)window.Content;
            var host = (Grid)window.FindName("ExplorerPanel");
            var tree = (TreeView)window.FindName("PeopleList");
            VisualTreeHelper.SetRootDpi(root, new DpiScale(1.25, 1.25));
            void Layout()
            {
                root.Measure(new Size(1074, 1045));
                root.Arrange(new Rect(0, 0, 1074, 1045));
                root.UpdateLayout();
            }
            Layout();
            var preferred = (host.ActualWidth - 8) * .25;
            var managers = new List<TreeViewItem>();
            ItemsControl parent = tree;
            for (var index = 0; index < 2; index++)
            {
                Layout();
                var row = (TreeViewItem)parent.ItemContainerGenerator.ContainerFromIndex(0);
                managers.Add(row);
                row.ApplyTemplate();
                if (index == 1)
                {
                    row.IsSelected = true;
                    Layout();
                }
                var arrow = (ToggleButton)row.Template.FindName("Expander", row);
                var toggle = (IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(arrow)
                    .GetPattern(PatternInterface.Toggle);
                if (row.IsExpanded) toggle.Toggle();
                toggle.Toggle();
                Layout();
                if (!row.IsExpanded)
                    throw new InvalidOperationException($"Control arrow did not expand manager {index}.");
                parent = row;
            }
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            PumpUntil(() =>
            {
                Layout();
                return host.ColumnDefinitions[0].ActualWidth > preferred + 1 || elapsed.Elapsed >= TimeSpan.FromSeconds(2);
            });
            if (host.ColumnDefinitions[0].ActualWidth <= preferred + 1)
                throw new InvalidOperationException($"Control direct-arrow growth stayed at {host.ColumnDefinitions[0].ActualWidth}; " +
                    $"preferred={preferred}, ceiling={(host.ActualWidth - 8) / 2}, exposed reports={parent.Items.Count}.");
            if (new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent != 25 ||
                window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Tree reproduction must preserve preferences and remain invisible.");
            Console.WriteLine("PASS: default-clock ordinary-name arrow expansion grows beyond 25% without divider movement.");
            var parentManager = managers[0];
            var selectedManager = managers[1];
            foreach (var manualResize in new[] { false, true })
            {
                parentManager.IsSelected = true;
                selectedManager.IsExpanded = false;
                parentManager.IsExpanded = false;
                Layout();
                if (manualResize)
                {
                    var divider = (GridSplitter)window.FindName("PeopleDivider");
                    var delta = preferred - host.ColumnDefinitions[0].ActualWidth;
                    divider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                    divider.RaiseEvent(new DragDeltaEventArgs(delta, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                    Layout();
                    divider.RaiseEvent(new DragCompletedEventArgs(delta, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                }
                elapsed.Restart();
                PumpUntil(() =>
                {
                    Layout();
                    return manualResize
                        ? elapsed.Elapsed >= TimeSpan.FromSeconds(3)
                        : Math.Abs(host.ColumnDefinitions[0].ActualWidth - preferred) <= 1 ||
                          elapsed.Elapsed >= TimeSpan.FromSeconds(6);
                });
                var beforeExpansion = host.ColumnDefinitions[0].ActualWidth;
                var preferenceBeforeExpansion = new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent
                    ?? throw new InvalidOperationException("The fitting preference was not saved.");
                if (Math.Abs(beforeExpansion - preferred) > 1)
                    throw new InvalidOperationException("The collapsed tree did not return to its fitting preference.");
                parentManager.IsExpanded = true;
                Layout();
                // The next Right selects the child manager; opening that Person expands its reporting path.
                selectedManager = (TreeViewItem)parentManager.ItemContainerGenerator.ContainerFromIndex(0);
                selectedManager.IsSelected = true;
                Layout();
                if (!selectedManager.IsExpanded || selectedManager.Items.Count != 1 ||
                    ((TextBlock)window.FindName("ProfileHeading")).Text != "Manager 01")
                    throw new InvalidOperationException("Selection did not expose the selected manager's reporting rows.");
                elapsed.Restart();
                PumpUntil(() =>
                {
                    Layout();
                    return host.ColumnDefinitions[0].ActualWidth > beforeExpansion + 1 ||
                        elapsed.Elapsed >= TimeSpan.FromSeconds(5);
                });
                if (host.ColumnDefinitions[0].ActualWidth <= beforeExpansion + 1)
                    throw new InvalidOperationException($"Selection-driven reporting expansion stayed at {beforeExpansion}; " +
                        $"manualResize={manualResize}, more than two quiet seconds, one long report exposed.");
                if (new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent != preferenceBeforeExpansion)
                    throw new InvalidOperationException("Selection-driven growth changed the manual preference.");
                Console.WriteLine($"PASS: selection-driven reporting expansion grows after quiet fit; manualResize={manualResize}.");
            }
            // Accepting the already-selected Manager from search after collapsing its reports must also trigger growth.
            selectedManager.IsExpanded = false;
            Layout();
            elapsed.Restart();
            PumpUntil(() =>
            {
                Layout();
                return Math.Abs(host.ColumnDefinitions[0].ActualWidth - preferred) <= 1 ||
                    elapsed.Elapsed >= TimeSpan.FromSeconds(6);
            });
            var beforeSearchAcceptance = host.ColumnDefinitions[0].ActualWidth;
            var preferenceBeforeSearch = new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent
                ?? throw new InvalidOperationException("The fitting preference was not saved before search acceptance.");
            if (Math.Abs(beforeSearchAcceptance - preferred) > 1)
                throw new InvalidOperationException("The collapsed manager did not return to its fitting preference before search.");
            var query = (TextBox)window.FindName("SearchQuery");
            var results = (ListBox)window.FindName("SearchResults");
            query.Text = "Manager 01";
            PumpUntil(() => results.SelectedItem is PersonSearchResult { Person.Email: "manager01@example.com" });
            query.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            PumpUntil(() =>
            {
                Layout();
                return query.Text == "";
            });
            selectedManager = (TreeViewItem)parentManager.ItemContainerGenerator.ContainerFromIndex(0);
            if (!selectedManager.IsExpanded || selectedManager.Items.Count != 1 ||
                ((TextBlock)window.FindName("ProfileHeading")).Text != "Manager 01")
                throw new InvalidOperationException("Accepting the current Manager from search did not expose its reporting row.");
            elapsed.Restart();
            PumpUntil(() =>
            {
                Layout();
                return host.ColumnDefinitions[0].ActualWidth > beforeSearchAcceptance + 1 ||
                    elapsed.Elapsed >= TimeSpan.FromSeconds(5);
            });
            if (host.ColumnDefinitions[0].ActualWidth <= beforeSearchAcceptance + 1)
                throw new InvalidOperationException($"Same-Manager search acceptance stayed at {beforeSearchAcceptance}; " +
                    "one long report is exposed.");
            if (new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent != preferenceBeforeSearch)
                throw new InvalidOperationException("Same-Manager search acceptance changed the manual preference.");
            Console.WriteLine("PASS: accepting the current Manager from search grows after collapsing its reports.");
        }
        finally { ClosePublishedCompiledWindow(window); }
    }

    private static void VerifyBrowsingManagerAfterConstrainedRows(Type type, string settings, Func<Window, string?> chooseFolder)
    {
        var folder = Path.Combine(settings, "browsing-manager-after-constrained-rows");
        var import = Path.Combine(folder, "photo-browsing.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(folder))
                throw new InvalidOperationException("Hosted browsing replay workspace failed: " + seed.Status);
            CreatePhotoFixture(Path.Combine(folder, "avery.png"));
            File.WriteAllText(import,
                """{"schemaVersion":1,"batchId":"22300000-0000-4000-8000-000000000002","observedAt":"2026-12-05T00:00:00Z","people":[""" +
                SearchBrowsingPeople(responsive: true, photo: true) + "]}");
        }
        if (!new WorkspaceSettings(Path.Combine(settings, "workspace-settings.json")).SetPaneProportions(folder, new(27, 35)))
            throw new InvalidOperationException("Hosted browsing replay preference fixture failed.");
        var clock = new FakeTimeProvider();
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), chooseFolder, (Action<string>)(_ => { }),
                TimeProvider.System, TimeProvider.System, TimeProvider.System, clock], null)!;
        try
        {
            ChooseCompiledWorkspace(window, folder);
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility == Visibility.Visible)
                ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var root = (FrameworkElement)window.Content;
            var tree = (TreeView)window.FindName("PeopleList");
            var host = (Grid)window.FindName("ExplorerPanel");
            var divider = (GridSplitter)window.FindName("PeopleDivider");
            var model = (WorkspaceViewModel)tree.DataContext;
            void Settle(double width = 1920, double height = 1040)
            {
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
                var done = false;
                window.Dispatcher.BeginInvoke(() => done = true, DispatcherPriority.ApplicationIdle);
                PumpUntil(() => done);
                root.UpdateLayout();
            }
            void DragPercent(double percent)
            {
                var delta = (host.ActualWidth - 8) * percent / 100 - host.ColumnDefinitions[0].ActualWidth;
                divider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                divider.RaiseEvent(new DragDeltaEventArgs(delta, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                Settle();
                divider.RaiseEvent(new DragCompletedEventArgs(delta, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Settle();
            }
            Settle();
            var query = (TextBox)window.FindName("SearchQuery");
            void Invoke(Button button) => ((IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(button)
                .GetPattern(PatternInterface.Invoke)).Invoke();
            query.Text = "browse";
            Invoke((Button)window.FindName("OpenSettingsButton"));
            PumpUntil(() => ((FrameworkElement)window.FindName("SettingsPanel")).Visibility == Visibility.Visible);
            Invoke((Button)window.FindName("OpenImportButton"));
            PumpUntil(() => ((FrameworkElement)window.FindName("ImportPanel")).Visibility == Visibility.Visible);
            ((TextBox)window.FindName("ImportPath")).Text = import;
            Invoke((Button)window.FindName("PreviewButton"));
            PumpUntil(() => ((Button)window.FindName("ApplyButton")).IsEnabled);
            Invoke((Button)window.FindName("ApplyButton"));
            PumpUntil(() => model.Status.Contains("applied") && !((Button)window.FindName("ApplyButton")).IsEnabled);
            var backToPeople = LogicalDescendants((DependencyObject)window.FindName("ImportPanel")).OfType<Button>()
                .Single(button => System.Windows.Automation.AutomationProperties.GetAutomationId(button) == "BackToPeople");
            Invoke(backToPeople);
            Settle();
            if (((TextBlock)window.FindName("Email")).Text != "alex@example.com")
                throw new InvalidOperationException("Rearranged responsive roots must preserve the automatic Alex destination.");
            var manager = tree.Items.Cast<ReportingNode>().Single(node => node.Person.Email == "morgan@example.com");
            void Press(UIElement target, Key key) => target.RaiseEvent(new KeyEventArgs(
                Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            var initialResults = (ListBox)window.FindName("SearchResults");
            PumpUntil(() => initialResults.Items.Count == 40 && query.Text == "browse");
            if (((TextBlock)window.FindName("Email")).Text != "alex@example.com")
                throw new InvalidOperationException("Unaccepted browse highlights changed the seeded Person.");
            ((Button)window.FindName("ClearSearchButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            var historyReads = 0;
            (bool? Back, bool? Forward) History()
            {
                var backPeer = UIElementAutomationPeer.CreatePeerForElement((Button)window.FindName("PersonBackButton"));
                var forwardPeer = UIElementAutomationPeer.CreatePeerForElement((Button)window.FindName("PersonForwardButton"));
                if (backPeer.GetAutomationId() != "PersonBack" || forwardPeer.GetAutomationId() != "PersonForward")
                    throw new InvalidOperationException("The real compiled history controls lost their public identities.");
                return (backPeer.IsEnabled(), forwardPeer.IsEnabled());
            }
            ControlReadiness.AssertPersonHistoryState(() => ++historyReads == 1
                ? (History().Back, null) : History(), false, false, PumpUntil);
            if (historyReads < 2 || query.Text != "" || ((TextBlock)window.FindName("Email")).Text != "alex@example.com")
                throw new InvalidOperationException("Initial search-clear history discovery changed the actual seeded owner/query.");
            query.Text = "007b";
            PumpUntil(() => initialResults.SelectedItem is PersonSearchResult { Person.Email: "avery@example.com" });
            Press(query, Key.Enter);
            PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == "avery@example.com" && query.Text == "");
            Invoke((Button)window.FindName("Manager"));
            PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == "morgan@example.com");
            void HistoryVisit(bool forward, string email)
            {
                Invoke((Button)window.FindName(forward ? "PersonForwardButton" : "PersonBackButton"));
                PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == email && query.Text == "");
                Settle();
            }
            HistoryVisit(false, "avery@example.com");
            HistoryVisit(false, "alex@example.com");
            ControlReadiness.AssertPersonHistoryState(History, false, true, PumpUntil);
            HistoryVisit(true, "avery@example.com");
            HistoryVisit(true, "morgan@example.com");
            ControlReadiness.AssertPersonHistoryState(History, true, false, PumpUntil);
            HistoryVisit(false, "avery@example.com");
            var alex = tree.Items.Cast<ReportingNode>().Single(node => node.Person.Email == "alex@example.com");
            var alexRow = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(alex);
            ((ISelectionItemProvider)UIElementAutomationPeer.CreatePeerForElement(alexRow)
                .GetPattern(PatternInterface.SelectionItem)).Select();
            PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == "alex@example.com");
            Settle();
            ControlReadiness.AssertPersonHistoryState(History, true, false, PumpUntil);
            if (model.CreatePersonNote("avery@example.com", "Individual context",
                "# Orchid\nPrivate Person writing\n\n" + SearchBrowsingParagraphs()) is null)
                throw new InvalidOperationException("Hosted browsing replay note failed: " + model.Status);
            Console.WriteLine("PASS: actual compiled workspace/Import Preview/Apply/Back to People, 40 unaccepted browse highlights, Clear, accepted query, Manager, Back/Forward endpoints and tree branching preserve exact identity/history through missing-then-present external discovery.");
            var photoManager = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(manager);
            ((IExpandCollapseProvider)UIElementAutomationPeer.CreatePeerForElement(photoManager)
                .GetPattern(PatternInterface.ExpandCollapse)).Collapse();
            Settle();
            if (photoManager.IsExpanded || ((TextBlock)window.FindName("Email")).Text != "alex@example.com")
                throw new InvalidOperationException("Deliberate cold photo-fixture collapse changed the current Person or retained expansion.");
            void VerifyMenuContext(Size size)
            {
                void Layout() => Settle(size.Width, size.Height);
                var panel = (GroupBox)window.FindName("PeoplePanel");
                ((ScrollViewer)window.FindName("PersonScroll")).ScrollToTop();
                if (panel.Visibility != Visibility.Visible)
                {
                    ((Button)window.FindName("OpenPeopleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Layout();
                    FocusManager.SetFocusedElement(window, tree);
                    Press(tree, Key.Escape);
                    Layout();
                    if (panel.Visibility == Visibility.Visible)
                        throw new InvalidOperationException("The complete menu replay must close compact People through Escape.");
                }
                foreach (var destination in new[] { ("longreading", "v-longread@example.com"), ("007b", "avery@example.com") })
                {
                    query.Text = destination.Item1;
                    var results = (ListBox)window.FindName("SearchResults");
                    PumpUntil(() => results.SelectedItem is PersonSearchResult result && result.Person.Email == destination.Item2);
                    FocusManager.SetFocusedElement(window, query);
                    Press(query, Key.Enter);
                    PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == destination.Item2 && query.Text == "");
                    Layout();
                }
                var notes = (FrameworkElement)window.FindName("PersonNotes");
                (string, Guid?, string, string) Reading()
                {
                    var document = ((FlowDocumentScrollViewer)notes.FindName("Reading")).Document;
                    return (((TextBlock)window.FindName("Email")).Text, model.PersonNotesView.SelectedNote?.Id,
                        ((TextBlock)notes.FindName("NoteHeading")).Text,
                        new System.Windows.Documents.TextRange(document.ContentStart, document.ContentEnd).Text);
                }
                var retained = Reading();
                if (retained.Item1 != "avery@example.com" || retained.Item3 != "Individual context" ||
                    !retained.Item4.Contains("Private Person writing paragraph 32."))
                    throw new InvalidOperationException("The complete menu replay must retain Avery's exact long reading.");
                var wasOpen = panel.Visibility == Visibility.Visible;
                if (!wasOpen)
                    ((Button)window.FindName("OpenPeopleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var previousHeight = tree.MaxHeight;
                tree.MaxHeight = 184;
                try
                {
                    Layout();
                    var scroll = VisualDescendants(tree).OfType<ScrollViewer>().First();
                    ControlReadiness.ScrollToTopIfScrollable(() => scroll.ScrollableHeight > 0, scroll.ScrollToTop);
                    Layout();
                    TreeViewItem? CurrentRow(string email) => VisualDescendants(tree).OfType<TreeViewItem>()
                        .SingleOrDefault(row => row.DataContext is ReportingNode node && node.Person.Email == email);
                    TreeViewItem Row(string email) => CurrentRow(email) ??
                        throw new InvalidOperationException("The complete menu fixture has no current row: " + email);
                    bool Visible(string email)
                    {
                        if (CurrentRow(email) is not { } row) return false;
                        var viewport = (FrameworkElement)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
                        var header = (FrameworkElement)row.Template.FindName("PART_Header", row);
                        var bounds = header.TransformToAncestor(viewport).TransformBounds(new Rect(header.RenderSize));
                        return panel.Visibility == Visibility.Visible && header.RenderSize.Height >= 20 &&
                            bounds.Top >= 0 && bounds.Top + 20 <= viewport.ActualHeight;
                    }
                    void AssertRetained(string target = "morgan@example.com") =>
                        TreeItemRealization.AssertMenuRetention(TreeItemRealization.MenuRetentionBoundary.Command,
                            Reading, reading =>
                            {
                                if (reading != retained || panel.Visibility != Visibility.Visible)
                                    throw new InvalidOperationException("A menu action changed exact profile/note reading or closed People at " + size);
                            }, _ =>
                            {
                                foreach (var email in new[] { "morgan@example.com", target }.Distinct())
                                    if (!Visible(email))
                                        throw new InvalidOperationException($"Tree collapse lost its target row at {size}: {email}.");
                            });
                    void Toggle(string email)
                    {
                        if (!Visible(email))
                            throw new InvalidOperationException("The menu disclosure target is outside its prepared viewport: " + email);
                        var arrow = (ToggleButton)Row(email).Template.FindName("Expander", Row(email));
                        ((IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(arrow)
                            .GetPattern(PatternInterface.Toggle)).Toggle();
                        Layout();
                    }
                    void ExpandManager()
                    {
                        TreeItemRealization.PrepareMenuBranch(
                            () => model.PeopleNavigation.ExpandedPeople.Contains("morgan@example.com"),
                            _ => Toggle("morgan@example.com"), PumpUntil);
                        Layout();
                    }
                    ExpandManager();
                    AssertRetained();
                    TreeItemRealization.PrepareMenuBranches(["alex@example.com", "menu-outside@example.com"],
                        email => model.PeopleNavigation.ExpandedPeople.Contains(email), (email, _) => Toggle(email), PumpUntil);
                    TreeItemRealization.AwaitVisible(() => Row("avery@example.com"), row =>
                    {
                        if (Visible("morgan@example.com") && Visible("avery@example.com")) return;
                        row.BringIntoView();
                        Layout();
                    }, _ => Visible("morgan@example.com") && Visible("avery@example.com"), PumpUntil);
                    AssertRetained("avery@example.com");
                    void Act(string email, string action)
                    {
                        var row = Row(email);
                        if (!Visible(email))
                            throw new InvalidOperationException("The menu input target was not prepared: " + email);
                        var rightClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                            { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent };
                        row.RaiseEvent(rightClick);
                        if (!rightClick.Handled || Reading() != retained)
                            throw new InvalidOperationException("Right-button preparation navigated away from retained reading.");
                        var menu = row.ContextMenu;
                        menu.PlacementTarget = row;
                        var item = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, action));
                        System.Windows.Data.BindingOperations.GetBindingExpression(item, MenuItem.CommandParameterProperty)?.UpdateTarget();
                        System.Windows.Data.BindingOperations.GetBindingExpression(item, MenuItem.CommandTargetProperty)?.UpdateTarget();
                        if (item.Command is not RoutedCommand command || item.CommandTarget != row ||
                            !Equals(item.CommandParameter, email) || !command.CanExecute(item.CommandParameter, row))
                            throw new InvalidOperationException("The actual menu binding lost its identity-bound action: " + action);
                        command.Execute(item.CommandParameter, row);
                        PumpUntil(() => model.PeopleTreeExpansion is not { IsRunning: true });
                        Layout();
                        AssertRetained(email);
                    }
                    Act("avery@example.com", "Collapse other branches");
                    if (model.PeopleNavigation.ExpandedPeople.Contains("alex@example.com") ||
                        !model.PeopleNavigation.ExpandedPeople.Contains("morgan@example.com") ||
                        model.GetPeopleTreeActions("avery@example.com").Count != 0)
                        throw new InvalidOperationException("Leaf outside collapse lost its protected ancestor or left a no-op menu.");
                    Act("morgan@example.com", "Collapse subtree");
                    Act("morgan@example.com", "Expand subtree");
                    FocusManager.SetFocusedElement(window, Row("avery@example.com"));
                    Act("alex@example.com", "Collapse other branches");
                    if (model.PeopleNavigation.ExpandedPeople.Contains("morgan@example.com") ||
                        model.PeopleNavigation.ExpandedPeople.Contains("alex@example.com"))
                        throw new InvalidOperationException("Outside-target collapse did not reset the focused report's branch.");
                    ExpandManager();
                    AssertRetained("alex@example.com");
                    for (var pass = 0; pass < 2; pass++)
                    {
                        if (pass == 0)
                        {
                            Toggle("alex@example.com");
                            Act("morgan@example.com", "Collapse other branches");
                        }
                        Act("morgan@example.com", "Collapse subtree");
                        Act("morgan@example.com", "Expand subtree");
                    }
                    Act("morgan@example.com", "Collapse subtree");
                    query.Text = "tree action unmatched query";
                    ((Button)window.FindName("ClearSearchButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Layout();
                    if (model.PeopleNavigation.ExpandedPeople.Contains("morgan@example.com"))
                        throw new InvalidOperationException("Search-clear resurrected reset expansion.");
                    AssertRetained();
                    Toggle("alex@example.com");
                    AssertRetained("alex@example.com");
                    if (model.PeopleNavigation.ExpandedPeople.Contains("menu-outside@example.com"))
                        throw new InvalidOperationException("Outside reopening resurrected its reset nested branch.");
                    Toggle("alex@example.com");
                    ExpandManager();
                    if (!wasOpen)
                        ((Button)window.FindName("OpenPeopleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                finally { tree.MaxHeight = previousHeight; Layout(); }
            }
            var photoSelections = 0;
            var photoExpansions = 0;
            var managerExposures = 0;
            var reportExposures = 0;
            void SelectPhotoThroughTree(Size size)
            {
                if (((GroupBox)window.FindName("PeoplePanel")).Visibility != Visibility.Visible)
                    ((Button)window.FindName("OpenPeopleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(size.Width, size.Height);
                var retainedExpansion = model.PeopleNavigation.ExpandedPeople.ToArray();
                var photoScroll = VisualDescendants(tree).OfType<ScrollViewer>().First();
                TreeViewItem? CurrentManager() => tree.ItemContainerGenerator.ContainerFromItem(manager) as TreeViewItem;
                TreeViewItem? CurrentReport() => CurrentManager()?.ItemContainerGenerator.ContainerFromItem(
                    manager.Reports.Single(node => node.Person.Email == "avery@example.com")) as TreeViewItem;
                bool HeaderVisible(TreeViewItem row)
                {
                    var header = (FrameworkElement)row.Template.FindName("PART_Header", row);
                    var viewport = (FrameworkElement)photoScroll.Template.FindName("PART_ScrollContentPresenter", photoScroll);
                    return header.RenderSize.Width > 0 && header.RenderSize.Height > 0 &&
                        new Rect(viewport.RenderSize).Contains(
                            header.TransformToAncestor(viewport).TransformBounds(new Rect(header.RenderSize)));
                }
                var reportRow = TreeItemRealization.PrepareVisibleReport(
                    exposeManager: () =>
                    {
                        managerExposures++;
                        photoScroll.ScrollToTop();
                        Settle(size.Width, size.Height);
                        PumpUntil(() => CurrentManager() is { } row && HeaderVisible(row));
                    },
                    expandManager: () => TreeItemRealization.AwaitExpanded(true,
                        () => CurrentManager()!.IsExpanded, () =>
                        {
                            photoExpansions++;
                            ((IExpandCollapseProvider)UIElementAutomationPeer.CreatePeerForElement(CurrentManager()!)
                                .GetPattern(PatternInterface.ExpandCollapse)).Expand();
                            Settle(size.Width, size.Height);
                        }, PumpUntil),
                    exposeReport: () =>
                    {
                        reportExposures++;
                        PumpUntil(() => CurrentReport() is not null);
                        CurrentReport()!.BringIntoView();
                        Settle(size.Width, size.Height);
                    },
                    findCurrentVisibleReport: () => CurrentReport() is { } row && HeaderVisible(row) ? row : null,
                    awaitState: PumpUntil);
                photoSelections++;
                ((ISelectionItemProvider)UIElementAutomationPeer.CreatePeerForElement(reportRow)
                    .GetPattern(PatternInterface.SelectionItem)).Select();
                try { PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == "avery@example.com"); }
                catch (TimeoutException error)
                {
                    throw new TimeoutException("The actual photo tree selection did not reach Avery within 20 seconds: " +
                        $"size={size}; owner={((TextBlock)window.FindName("Email")).Text}; " +
                        $"selected={model.PeopleNavigation.SelectedEmail}; " +
                        $"realized={VisualDescendants(tree).OfType<TreeViewItem>().Any(item => item.DataContext is ReportingNode { Person.Email: "avery@example.com" })}; " +
                        $"expanded={string.Join(",", model.PeopleNavigation.ExpandedPeople)}; status={model.Status}", error);
                }
                Settle(size.Width, size.Height);
                if (query.Text != "" || retainedExpansion.Any(email => !model.PeopleNavigation.ExpandedPeople.Contains(email)) ||
                    !model.PeopleNavigation.ExpandedPeople.Contains("morgan@example.com"))
                    throw new InvalidOperationException("Photo tree preparation changed search or lost retained expansion.");
            }
            SelectPhotoThroughTree(new Size(1920, 1040));
            query.Text = "orchid";
            PumpUntil(() => ((ListBox)window.FindName("SearchResults")).SelectedItem is
                PersonSearchResult { Person.Email: "avery@example.com" });
            Press(query, Key.Enter);
            PumpUntil(() => model.PersonNotesView.SelectedNote?.Title == "Individual context" && query.Text == "");
            var importedPhoto = (FrameworkElement)window.FindName("Photo");
            var importedImage = (Image)importedPhoto.FindName("PhotoImage");
            if (importedImage.Visibility != Visibility.Visible || importedImage.Source is null)
                throw new InvalidOperationException("The captured photo replay must begin with Avery's real imported image.");
            foreach (var size in new[] { new Size(700, 500), new Size(1100, 900), new Size(959, 900),
                new Size(960, 900), new Size(961, 900), new Size(1920, 1040) })
            {
                Settle(size.Width, size.Height);
                ((Button)window.FindName("Manager")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == "morgan@example.com");
                Settle(size.Width, size.Height);
                var initials = (TextBlock)importedPhoto.FindName("Placeholder");
                if (initials.Text != "M" || initials.Visibility != Visibility.Visible ||
                    importedImage.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("The photo navigation replay lost Morgan's actual initials at " + size);
                var pointerMoves = 0;
                var photoBounds = importedPhoto.TransformToAncestor(root).TransformBounds(new Rect(importedPhoto.RenderSize));
                PreparePhotoPixelObservation(new Rect(root.RenderSize), point =>
                {
                    pointerMoves++;
                    if (!new Rect(root.RenderSize).Contains(point) || point.Y >= photoBounds.Top ||
                        photoBounds.Contains(point))
                        throw new InvalidOperationException("Photo observation did not park above the actual anchored photo.");
                });
                if (pointerMoves != 1 || importedPhoto.ToolTip as string != "No local photo" ||
                    initials.ToolTip as string != "No local photo for Morgan" ||
                    ((TextBlock)window.FindName("Email")).Text != "morgan@example.com" ||
                    query.Text != "")
                    throw new InvalidOperationException("Photo observation must move away once before pixels, without removing the real tooltip or changing identity/query.");
                SelectPhotoThroughTree(size);
                var photo = (FrameworkElement)window.FindName("Photo");
                var image = (Image)photo.FindName("PhotoImage");
                if (image.Visibility != Visibility.Visible || image.Source is null ||
                    Math.Abs(image.ActualWidth - 144) > 1 || Math.Abs(image.ActualHeight - 144) > 1)
                    throw new InvalidOperationException("The photo selection replay lost Avery's actual imported image at " + size);
                VerifyMenuContext(size);
            }
            if (photoSelections != 7 || managerExposures != 7 || reportExposures != 7 || photoExpansions != 1)
                throw new InvalidOperationException($"Photo tree preparation must expand its initially collapsed Manager once, then expose and select once per destination: selections={photoSelections}; managerExposures={managerExposures}; reportExposures={reportExposures}; expansions={photoExpansions}.");
            Console.WriteLine("PASS: current visible tree-report selection after one-time scroll/conditional expansion returns Morgan initials to Avery's real photo at six sizes without search, selection retries or lost expansion.");
            var rejectedPointerMoves = 0;
            try
            {
                PreparePhotoPixelObservation(Rect.Empty, _ => rejectedPointerMoves++);
                throw new InvalidOperationException("Missing actual window bounds were accepted for photo observation.");
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Actual window geometry is unavailable")) { }
            if (rejectedPointerMoves != 0)
                throw new InvalidOperationException("Unavailable photo preparation geometry sent pointer input.");
            var pointerFailure = new InvalidOperationException("Controlled external pointer refusal.");
            try
            {
                PreparePhotoPixelObservation(new Rect(root.RenderSize), _ => { rejectedPointerMoves++; throw pointerFailure; });
                throw new InvalidOperationException("External pointer refusal was accepted.");
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, pointerFailure)) { }
            if (rejectedPointerMoves != 1)
                throw new InvalidOperationException("Photo observation retried refused pointer movement.");
            Console.WriteLine("PASS: six complete photo/Manager/tree returns prepare one pointer move above the real photo before observation, preserving tooltip/identity/query; missing geometry and refused input fail without retry. Native tooltip dismissal and pixels remain hosted-only evidence.");
            Console.WriteLine("PASS: complete photo/overlay/long-reading/query/menu-binding journey retains exact note reading, all original Alex/Morgan targets and subtree/outside/search-clear reset boundaries in a capped 184px tree at six sizes.");
            Settle();
            if (tree.ItemContainerGenerator.ContainerFromItem(manager) is TreeViewItem initialManager)
                ((RoutedUICommand)type.GetProperty("CollapseSubtreeCommand")!.GetValue(null)!)
                    .Execute(manager.Person.Email, initialManager);
            Settle();
            var scroll = VisualDescendants(tree).OfType<ScrollViewer>().First();
            if (tree.ItemContainerGenerator.ContainerFromItem(manager) is not TreeViewItem)
                throw new InvalidOperationException("The initial captured-stage replay must expose Morgan before deep scrolling.");
            var depth = tree.Items.Cast<ReportingNode>().Single(node => node.Person.Email == "depth00@example.com");
            scroll.ScrollToBottom();
            Settle();
            var branch = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(depth);
            DragPercent(45);
            clock.Advance(TimeSpan.FromSeconds(2.1));
            Settle();
            var expandCommand = (RoutedUICommand)type.GetProperty("ExpandSubtreeCommand")!.GetValue(null)!;
            expandCommand.Execute(depth.Person.Email, branch);
            PumpUntil(() => model.PeopleTreeExpansion is not { IsRunning: true });
            Settle();
            clock.Advance(TimeSpan.FromMilliseconds(150));
            Settle();
            if (Math.Abs(host.ColumnDefinitions[0].ActualWidth - (host.ActualWidth - 8) / 2) > 1)
                throw new InvalidOperationException("The original captured replay must exercise actual bounded automatic growth.");
            scroll.ScrollToBottom();
            Settle();
            var discoveryReads = 0;
            var targetX = host.TransformToAncestor(root).Transform(new Point()).X + (host.ActualWidth - 8) * .45;
            DividerDragObservation ObserveDivider()
            {
                var peer = UIElementAutomationPeer.CreatePeerForElement(divider);
                if (peer.GetAutomationId() != "PeopleDivider")
                    throw new InvalidOperationException("The compiled drag must discover the actual named divider provider.");
                Rect Bounds(FrameworkElement element) =>
                    element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
                return new(Bounds(divider), Bounds((FrameworkElement)window.FindName("PersonScroll")),
                    Bounds(host), peer.IsEnabled(), divider.Visibility != Visibility.Visible);
            }
            var prepared = PrepareDividerDrag(() => ++discoveryReads == 1 ? null : ObserveDivider(), targetX, PumpUntil);
            if (discoveryReads < 2 || prepared != ObserveDivider() ||
                Math.Abs(host.ColumnDefinitions[0].ActualWidth - (host.ActualWidth - 8) / 2) > 1)
                throw new InvalidOperationException("Divider preparation must observe fresh actual geometry without moving the grown pane.");
            void ExpectPreparationFailure(Func<DividerDragObservation?> observe, double target)
            {
                var refused = false;
                try
                {
                    PrepareDividerDrag(observe, target, condition =>
                    {
                        for (var poll = 0; poll < 3; poll++)
                            if (condition()) return;
                        throw new TimeoutException("Controlled unchanged observation bound expired.");
                    });
                }
                catch (TimeoutException error)
                {
                    refused = error.Message.Contains("No drag input was sent.");
                }
                if (!refused || Math.Abs(host.ColumnDefinitions[0].ActualWidth - (host.ActualWidth - 8) / 2) > 1)
                    throw new InvalidOperationException("Missing/unreachable divider preparation must fail without moving the pane.");
            }
            ExpectPreparationFailure(() => null, targetX);
            ExpectPreparationFailure(() => ObserveDivider() with { Offscreen = true }, targetX);
            ExpectPreparationFailure(() => ObserveDivider() with { Enabled = false }, targetX);
            ExpectPreparationFailure(() => ObserveDivider() with { Divider = Rect.Empty }, targetX);
            ExpectPreparationFailure(ObserveDivider, prepared.Host.Right + 1);
            DragPercent(45);
            if (Math.Abs(host.ColumnDefinitions[0].ActualWidth - (host.ActualWidth - 8) * .45) > 1)
                throw new InvalidOperationException("The prepared second drag must narrow the actual compiled divider once.");
            Console.WriteLine("PASS: captured missing-then-present divider discovery after bulk growth/end-scroll prepares fresh actual provider geometry before one drag; permanent absence, offscreen/disabled/empty divider and outside-host targets remain bounded failures without input.");
            divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Left)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Settle();
            clock.Advance(TimeSpan.FromSeconds(2.1));
            Settle();
            DragPercent(27);
            scroll.ScrollToBottom();
            Settle();
            TreeViewItem VisibleRow(string email)
            {
                var row = VisualDescendants(tree).OfType<TreeViewItem>().Single(item =>
                    item.DataContext is ReportingNode node && node.Person.Email == email);
                var header = (FrameworkElement)row.Template.FindName("PART_Header", row);
                var viewport = (FrameworkElement)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
                var bounds = header.TransformToAncestor(viewport).TransformBounds(new Rect(header.RenderSize));
                if (!new Rect(viewport.RenderSize).Contains(bounds))
                    throw new InvalidOperationException("The captured-stage fixture requires a genuinely visible header: " + email);
                return row;
            }
            VisibleRow("depth22@example.com");
            scroll.ScrollToTop();
            Settle();
            var treePeer = UIElementAutomationPeer.CreatePeerForElement(tree);
            TreeItemRealization.ReportingTarget(AutomationPeerDescendants(treePeer), "morgan@example.com",
                peer => peer.GetAutomationId(), peer => peer.GetAutomationControlType() == AutomationControlType.TreeItem);
            var managerRow = VisibleRow("morgan@example.com");
            var expansion = (IExpandCollapseProvider)UIElementAutomationPeer.CreatePeerForElement(managerRow)
                .GetPattern(PatternInterface.ExpandCollapse);
            TreeItemRealization.AwaitExpanded(true,
                () => expansion.ExpandCollapseState == System.Windows.Automation.ExpandCollapseState.Expanded,
                expansion.Expand, PumpUntil);
            Settle();
            Settle(700, 900);
            if (((GroupBox)window.FindName("PeoplePanel")).Visibility != Visibility.Visible)
                ((Button)window.FindName("OpenPeopleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(700, 900);
            scroll.ScrollToBottom();
            Settle(700, 900);
            VisibleRow("depth22@example.com");
            scroll.ScrollToTop();
            Settle(700, 900);
            managerRow = VisibleRow("morgan@example.com");
            var compactExpansion = (IExpandCollapseProvider)UIElementAutomationPeer.CreatePeerForElement(managerRow)
                .GetPattern(PatternInterface.ExpandCollapse);
            TreeItemRealization.AwaitExpanded(false,
                () => compactExpansion.ExpandCollapseState == System.Windows.Automation.ExpandCollapseState.Expanded,
                () => throw new InvalidOperationException("Compact browsing must never re-expand Morgan."), PumpUntil);
            if (model.PeopleNavigation.SelectedEmail != "avery@example.com" ||
                !model.PeopleNavigation.ExpandedPeople.Contains("depth21@example.com"))
                throw new InvalidOperationException("The captured replay must preserve its actual owner and deep expansion.");
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Captured browsing replay must remain invisible.");
            Console.WriteLine("PASS: captured growth/manual/deep end-scroll then leading-manager preparation retains visible headers, selected owner and deep/compact expansion without corrective reveal input.");
        }
        finally { ClosePublishedCompiledWindow(window); }
    }

    private static void VerifyAdaptiveTreeGrowth(Type type, string settings, Func<Window, string?> chooseFolder)
    {
        var folder = Path.Combine(settings, "adaptive-tree-growth");
        var people = Enumerable.Range(0, 160).Select(index => new
        {
            email = $"report{index:D3}@example.com",
            displayName = index == 159 ? "ZZZ " + new string('W', 200) : $"Report {index:D3}",
            managerEmail = (string?)"manager@example.com", preferredName = (string?)null
        }).Prepend(new { email = "manager@example.com", displayName = "(Directory " + new string('W', 200) + ")",
            managerEmail = (string?)null, preferredName = (string?)"Manager" })
            .Append(new { email = "second@example.com", displayName = "A Second", managerEmail = (string?)null, preferredName = (string?)null })
            .Append(new { email = "smaller@example.com", displayName = new string('W', 20),
                managerEmail = (string?)"second@example.com", preferredName = (string?)new string('W', 5) })
            .Append(new { email = "editable@example.com", displayName = "ZZZ Edit",
                managerEmail = (string?)null, preferredName = (string?)null })
            .Concat(Enumerable.Range(0, 24).Select(index => new
            {
                email = $"depth{index:D2}@example.com", displayName = index == 0 ? "Z Depth" : "D",
                managerEmail = index == 0 ? null : $"depth{index - 1:D2}@example.com", preferredName = (string?)null
            }))
            .Concat(Enumerable.Range(0, 4).Select(index => new
            {
                email = $"indented{index}@example.com", displayName = index == 0 ? "ZZ Wide" : index == 3 ? new string('W', 14) : "D",
                managerEmail = index == 0 ? null : $"indented{index - 1}@example.com", preferredName = (string?)null
            }));
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!seed.OpenWorkspace(folder) || !seed.ApplyImport(seed.PreviewImport(JsonSerializer.Serialize(new
                { schemaVersion = 1, batchId = Guid.NewGuid(), observedAt = "2026-12-05T00:00:00Z", people })).Id))
                throw new InvalidOperationException("Adaptive tree fixture failed: " + seed.Status);
        var preferences = Path.Combine(settings, "workspace-settings.json");
        if (!new WorkspaceSettings(preferences).SetPaneProportions(folder, new(27, 35)))
            throw new InvalidOperationException("Adaptive tree preference fixture failed.");
        var clock = new CountingFakeTimeProvider();
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), chooseFolder, (Action<string>)(_ => { }),
                TimeProvider.System, TimeProvider.System, TimeProvider.System, clock], null)!;
        try
        {
            ChooseCompiledWorkspace(window, folder);
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility == Visibility.Visible)
                ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var root = (FrameworkElement)window.Content;
            var host = (Grid)window.FindName("ExplorerPanel");
            var tree = (TreeView)window.FindName("PeopleList");
            var divider = (GridSplitter)window.FindName("PeopleDivider");
            var layoutWidth = 1100d;
            var layoutHeight = 900d;
            void Layout(double? width = null, double? height = null)
            {
                if (width is { } nextWidth) layoutWidth = nextWidth;
                if (height is { } nextHeight) layoutHeight = nextHeight;
                root.Measure(new Size(layoutWidth, layoutHeight));
                root.Arrange(new Rect(0, 0, layoutWidth, layoutHeight));
                root.UpdateLayout();
            }
            void Settle()
            {
                var done = false;
                window.Dispatcher.BeginInvoke(() => done = true, DispatcherPriority.ApplicationIdle);
                PumpUntil(() => done);
                Layout();
            }
            void Advance(int milliseconds) { clock.Advance(TimeSpan.FromMilliseconds(milliseconds)); Settle(); }
            double Width() => host.ColumnDefinitions[0].ActualWidth;
            static double NaturalTextWidth(TextBlock header) => new FormattedText(header.Text,
                CultureInfo.CurrentCulture, header.FlowDirection,
                new Typeface(header.FontFamily, header.FontStyle, header.FontWeight, header.FontStretch),
                header.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(header).PixelsPerDip).WidthIncludingTrailingWhitespace;
            void Equal(double expected, string stage)
            {
                if (Math.Abs(Width() - expected) > 1)
                    throw new InvalidOperationException($"Adaptive tree {stage}: expected {expected}, actual {Width()}.");
            }
            Layout();
            Settle();
            var preferred = (host.ActualWidth - 8) * .27;
            Equal(preferred, "saved preference");
            var manager = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(1);
            var second = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            var depthRoot = tree.Items.Cast<ReportingNode>().Single(node => node.Person.Email == "depth00@example.com");
            var depthRow = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(depthRoot);
            var timersBeforeExpand = clock.CreatedTimers;
            depthRow.IsExpanded = true;
            Settle();
            if (clock.CreatedTimers <= timersBeforeExpand)
                throw new InvalidOperationException("Expanding a branch did not schedule a controlled tree-sizing timer.");
            Advance(150);
            var timersBeforeUnchangedNavigation = clock.CreatedTimers;
            var leafRoot = tree.Items.Cast<ReportingNode>().Single(node => node.Person.Email == "editable@example.com");
            var leafRow = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(leafRoot);
            leafRow.IsSelected = true;
            Settle();
            if (((TextBlock)window.FindName("Email")).Text != "editable@example.com" ||
                clock.CreatedTimers != timersBeforeUnchangedNavigation)
                throw new InvalidOperationException("Selecting an already-exposed leaf scheduled an unexpected tree-sizing timer.");
            depthRow.IsSelected = true;
            Settle();
            if (((TextBlock)window.FindName("Email")).Text != "depth00@example.com" ||
                clock.CreatedTimers != timersBeforeUnchangedNavigation)
                throw new InvalidOperationException("Selecting an already-expanded Manager scheduled an unexpected tree-sizing timer.");
            var negativeQuery = (TextBox)window.FindName("SearchQuery");
            var negativeResults = (ListBox)window.FindName("SearchResults");
            negativeQuery.Text = "Z Depth";
            PumpUntil(() => negativeResults.SelectedItem is PersonSearchResult { Person.Email: "depth00@example.com" });
            negativeQuery.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            PumpUntil(() => negativeQuery.Text == "");
            Settle();
            if (((TextBlock)window.FindName("Email")).Text != "depth00@example.com" ||
                clock.CreatedTimers != timersBeforeUnchangedNavigation)
                throw new InvalidOperationException("Accepting an already-expanded Manager from search scheduled an unexpected tree-sizing timer.");
            depthRow = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(depthRoot);
            depthRow.IsExpanded = false;
            Settle();
            var baselineStart = GC.GetAllocatedBytesForCurrentThread();
            Advance(150);
            var singleFitAllocation = GC.GetAllocatedBytesForCurrentThread() - baselineStart;
            Equal(preferred, "short disclosure baseline retains preferred width");
            void VerifySettledFit(string stage)
            {
                var start = GC.GetAllocatedBytesForCurrentThread();
                Advance(150);
                var allocation = GC.GetAllocatedBytesForCurrentThread() - start;
                if (allocation > singleFitAllocation * 1.25)
                    throw new InvalidOperationException($"Settled {stage} fit allocated {allocation} bytes versus " +
                        $"{singleFitAllocation} for the same exposed rows without temporary growth; do not repeat the complete measurement.");
            }
            foreach (var canceled in new[] { true, false })
            {
                manager.IsExpanded = true;
                Settle();
                Advance(100);
                divider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                divider.RaiseEvent(new DragCompletedEventArgs(0, 0, canceled) { RoutedEvent = Thumb.DragCompletedEvent });
                Settle();
                Advance(149);
                Equal(preferred, "resumed sizing still waits for settling");
                Advance(1);
                Equal((host.ActualWidth - 8) * .5, canceled
                    ? "canceled divider gesture resumes pending expansion growth"
                    : "unchanged divider gesture resumes pending expansion growth");
                if (new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent != 27)
                    throw new InvalidOperationException("A canceled or unchanged divider gesture changed the manual preference.");
                manager.IsExpanded = false;
                Settle();
                Advance(150);
                Advance(2000);
                Equal(preferred, "resumed growth returns to original preference");
            }
            manager.IsExpanded = true;
            Settle();
            Advance(100);
            manager.IsExpanded = false;
            Settle();
            Advance(100);
            Equal(preferred, "expansion burst has not settled");
            manager.IsExpanded = true;
            Settle();
            Advance(149);
            Equal(preferred, "before burst settles");
            Advance(1);
            Equal((host.ActualWidth - 8) * .5, "offscreen exposed name reaches automatic ceiling");
            if (manager.ItemContainerGenerator.ContainerFromIndex(159) is not null ||
                new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent != 27)
                throw new InvalidOperationException("Growth realized the offscreen row or persisted an automatic percentage.");
            var grown = Width();
            divider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            divider.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Settle();
            if (new WorkspaceSettings(preferences).GetPaneProportions(folder)?.PeoplePercent != 27)
                throw new InvalidOperationException("An unchanged divider gesture persisted temporary automatic growth.");
            Equal(grown, "unchanged divider gesture retains temporary allocation");
            var scroll = VisualDescendants(tree).OfType<ScrollViewer>().First();
            scroll.ScrollToVerticalOffset(20);
            Settle();
            Advance(300);
            Equal(grown, "scroll does not resize");
            scroll.ScrollToTop();
            Settle();
            manager = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(1);
            second = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            second.IsExpanded = true;
            Settle();
            Advance(150);
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            Advance(5000);
            Equal(grown, "partial collapse never shrinks to intermediate required width");
            second.IsExpanded = false;
            Settle();
            VerifySettledFit("retained growth");
            Advance(1999);
            Equal(grown, "complete fit holds until two seconds");
            manager.IsExpanded = true;
            Settle();
            Advance(150);
            Advance(2000);
            Equal(grown, "renewed overflow cancels quiet return");
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            Advance(1999);
            tree.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Down)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Advance(1999);
            Equal(grown, "tree interaction restarts quiet return");
            Advance(1);
            Equal(preferred, "single direct return after two quiet seconds");
            long InputAllocation()
            {
                var start = GC.GetAllocatedBytesForCurrentThread();
                for (var index = 0; index < 20; index++)
                    tree.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Down)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                return GC.GetAllocatedBytesForCurrentThread() - start;
            }
            var idleInputAllocation = InputAllocation();
            manager.IsExpanded = true;
            Settle();
            Advance(150);
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            var interactionAllocation = InputAllocation();
            if (interactionAllocation > idleInputAllocation * 4)
                throw new InvalidOperationException($"Quiet-period input allocated {interactionAllocation} bytes versus " +
                    $"{idleInputAllocation} for the same idle input burst; unchanged input must not repeat row measurement.");
            Advance(1999);
            Equal(grown, "input burst retains temporary width");
            Advance(1);
            Equal(preferred, "single direct return after two quiet seconds");
            foreach (var height in new[] { double.NaN, 50d })
            {
                tree.Height = height;
                Layout();
                Settle();
                manager.IsExpanded = true;
                Settle();
                Advance(150);
                manager.IsExpanded = false;
                Settle();
                Advance(150);
                if (double.IsNaN(height) ? scroll.ScrollableHeight != 0 : scroll.ScrollableHeight <= 0)
                    throw new InvalidOperationException("Wheel quiet-period fixture must cover both non-scrollable and scrollable trees.");
                Advance(1999);
                foreach (var delta in new[] { 120, -120 })
                {
                    if (delta > 0) scroll.ScrollToTop();
                    else scroll.ScrollToBottom();
                    Settle();
                    var offset = scroll.VerticalOffset;
                    tree.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
                        { RoutedEvent = Mouse.PreviewMouseWheelEvent });
                    if (scroll.VerticalOffset != offset)
                        throw new InvalidOperationException("Boundary wheel input must not change the vertical offset.");
                    Advance(1999);
                    Equal(grown, "boundary wheel restarts quiet return without scrolling");
                }
                Advance(1);
                Equal(preferred, "boundary wheel quiet return expires once after two seconds");
            }
            tree.Height = double.NaN;
            Layout();
            Settle();
            manager.IsExpanded = true;
            Settle();
            Advance(149);
            clock.Advance(TimeSpan.FromMilliseconds(1)); // Queue growth before the manual transaction.
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Left)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            divider.RaiseEvent(key);
            Settle();
            var manual = preferred - 10;
            Equal(manual, "keyboard wins over queued growth");
            Advance(86400000);
            Equal(manual, "overflow pause survives a day");
            manager.IsExpanded = false;
            Settle();
            VerifySettledFit("manual pause");
            Advance(1999);
            Equal(manual, "manual re-arm has no intermediate movement");
            tree.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            Advance(1999);
            manager.IsExpanded = true;
            Settle();
            Advance(150);
            Equal(manual, "boundary wheel prevents premature manual re-arm");
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            Advance(1999);
            Advance(1);
            Equal(manual, "manual re-arm does not move divider");
            manager.IsExpanded = true;
            Settle();
            Advance(150);
            Equal(grown, "subsequent expansion grows after content-based re-arm");
            var saved = new WorkspaceSettings(preferences).GetPaneProportions(folder)!;
            if (Math.Abs(saved.PeoplePercent - 100 * manual / (host.ActualWidth - 8)) > .01)
                throw new InvalidOperationException("A real reopened preference lost the keyboard-only percentage.");
            divider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            manager.IsExpanded = false;
            Settle();
            Advance(5000);
            Equal(grown, "active mouse drag suspends automatic return");
            divider.RaiseEvent(new DragDeltaEventArgs(manual - grown, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            Layout();
            divider.RaiseEvent(new DragCompletedEventArgs(manual - grown, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Settle();
            Equal(manual, "mouse completion establishes manual preference");
            manager.IsExpanded = true;
            Settle();
            Advance(86400000);
            Equal(manual, "mouse manual pause also survives overflow");
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            Advance(2000);
            var model = (WorkspaceViewModel)tree.DataContext;
            var expandCommand = (RoutedUICommand)type.GetProperty("ExpandSubtreeCommand")!.GetValue(null)!;
            expandCommand.Execute("manager@example.com", manager);
            if (model.PeopleTreeExpansion is not { IsRunning: true })
                throw new InvalidOperationException("Bulk growth must exercise the real running expansion.");
            Advance(5000);
            Equal(manual, "bulk expansion holds allocation while running");
            PumpUntil(() => model.PeopleTreeExpansion is not { IsRunning: true });
            Settle();
            Advance(149);
            Equal(manual, "bulk completion settles once");
            Advance(1);
            Equal(grown, "bulk completion measures resulting exposed rows");
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            Advance(2000);
            expandCommand.Execute("manager@example.com", manager);
            PumpUntil(() => model.PeopleTreeExpansion is { VisitedPeople: >= 64 });
            if (model.PeopleTreeExpansion is not { IsRunning: true })
                throw new InvalidOperationException("Bulk cancellation fixture completed before its first partial observation.");
            Equal(manual, "partial bulk does not move divider");
            ((Button)window.FindName("CancelTreeExpansionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            Advance(150);
            Equal(grown, "bulk cancellation measures reached expansion state");

            var destination = Path.Combine(settings, "adaptive-tree-destination");
            using (var seed = ApplicationWorkflow.CreateFileBacked())
                if (!seed.OpenWorkspace(destination) || !seed.ApplyImport(seed.PreviewImport(JsonSerializer.Serialize(new
                    { schemaVersion = 1, batchId = Guid.NewGuid(), observedAt = "2026-12-05T00:00:00Z", people })).Id))
                    throw new InvalidOperationException("Destination fixture failed: " + seed.Status);
            if (!new WorkspaceSettings(preferences).SetPaneProportions(destination, new(58, 35)))
                throw new InvalidOperationException("Destination preference fixture failed.");
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            clock.Advance(TimeSpan.FromSeconds(2)); // Leave the old callback queued.
            ChooseCompiledWorkspace(window, destination);
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility == Visibility.Visible)
                ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            var aboveCeiling = (host.ActualWidth - 8) * .58;
            Equal(aboveCeiling, "workspace reset restores destination percentage despite stale return");
            manager = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(1);
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            manager.IsExpanded = true;
            Settle();
            Advance(150);
            Equal(aboveCeiling, "manual preference above automatic ceiling is not reduced or grown");
            Layout(700, 500);
            clock.Advance(TimeSpan.FromSeconds(10));
            Layout(1100, 900);
            Settle();
            Equal(aboveCeiling, "compact round trip retains wide preference");
            Layout(1000, 900);
            if (Math.Abs(Width() - (host.ActualWidth - 8 - 420)) > 1 ||
                new WorkspaceSettings(preferences).GetPaneProportions(destination)?.PeoplePercent != 58)
                throw new InvalidOperationException("Current opposing minimums must constrain allocation without saving constrained pixels.");
            Layout(1100, 900);
            Settle();
            Equal(aboveCeiling, "space recovery restores saved percentage");
            ChooseCompiledWorkspace(window, folder);
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility == Visibility.Visible)
                ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            Equal(manual, "real workspace reopen discards automatic growth and restores manual-only value");
            manager = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(1);
            manager.IsExpanded = false;
            Settle();
            Advance(150);
            second = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            second.IsExpanded = true;
            Settle();
            Advance(150);
            if (Width() <= manual || Width() >= grown)
                throw new InvalidOperationException($"Moderate exposed content must grow only as needed: preference={manual}, actual={Width()}, ceiling={grown}.");
            var completeName = VisualDescendants(second).OfType<TextBlock>().Single(
                text => text.Text == new string('W', 5) + " (" + new string('W', 20) + ")");
            if (NaturalTextWidth(completeName) > completeName.ActualWidth + 1)
                throw new InvalidOperationException("Complete displayed text and row chrome must fit after moderate growth.");
            var moderateWidth = Width();
            Layout(1920, 900);
            Settle();
            Advance(150);
            Advance(2000);
            var query = (TextBox)window.FindName("SearchQuery");
            query.Text = "Manager";
            Settle();
            if (((FrameworkElement)window.FindName("BrowsingPanel")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Search resize must exercise the collapsed reporting tree.");
            Layout(1100, 900);
            Settle();
            Advance(150);
            Equal(moderateWidth, "search resize measures the same complete row and gutter");
            var searchWidth = Width();
            ((Button)window.FindName("ClearSearchButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            Equal(searchWidth, "clearing search does not independently resize the tree");
            second = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            completeName = VisualDescendants(second).OfType<TextBlock>().Single(
                text => text.Text == new string('W', 5) + " (" + new string('W', 20) + ")");
            if (NaturalTextWidth(completeName) > completeName.ActualWidth + 1)
                throw new InvalidOperationException("Search resize lost full displayed row space after clearing.");
            second.IsExpanded = false;
            Settle();
            Advance(150);
            Advance(2000);
            Equal(manual, "tooltip-only Directory name does not prevent complete fit");
            var deep = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(2);
            expandCommand.Execute("depth00@example.com", deep);
            PumpUntil(() => model.PeopleTreeExpansion is not { IsRunning: true });
            Settle();
            Advance(150);
            Equal(manual, "compressed deep indentation with fitting short names does not need growth");
            deep.IsExpanded = false;
            Settle();
            var indented = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(3);
            expandCommand.Execute("indented0@example.com", indented);
            PumpUntil(() => model.PeopleTreeExpansion is not { IsRunning: true });
            Settle();
            Advance(150);
            if (Width() <= manual || Width() >= grown)
                throw new InvalidOperationException("Indentation must contribute even when the displayed name alone fits the preference.");
            var indentedName = VisualDescendants(indented).OfType<TextBlock>().Single(text => text.Text == new string('W', 14));
            var natural = NaturalTextWidth(indentedName);
            if (natural > indentedName.ActualWidth + 1 || natural >= manual - 64)
                throw new InvalidOperationException("Indented growth must fit the full row rather than measuring only the name.");
            indented.IsExpanded = false;
            Settle();
            Advance(150);
            Advance(2000);
            Equal(manual, "indented growth returns once at complete fit");
            var editable = tree.Items.Cast<ReportingNode>().Single(node => node.Person.Email == "editable@example.com");
            var editableRow = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(editable);
            ((ISelectionItemProvider)UIElementAutomationPeer.CreatePeerForElement(editableRow)
                .GetPattern(PatternInterface.SelectionItem)).Select();
            PumpUntil(() => ((TextBlock)window.FindName("Email")).Text == "editable@example.com");
            void EditName(string name)
            {
                ((Button)window.FindName("EditPreferredNameButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ((TextBox)window.FindName("PreferredName")).Text = name;
                ((Button)window.FindName("SavePreferredNameButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => model.GetRelationships("editable@example.com")!.Person.PreferredName == name &&
                    ((FrameworkElement)window.FindName("PreferredNameEditorPanel")).Visibility != Visibility.Visible);
                Settle();
            }
            EditName(new string('W', 200));
            Advance(149);
            Equal(manual, "displayed-name Save coalesces without another expansion");
            Advance(1);
            Equal(grown, "displayed-name Save grows the actual exposed tree");
            EditName("Short");
            Advance(150);
            Advance(1999);
            Equal(grown, "shortened displayed name holds until complete quiet fit");
            Advance(1);
            Equal(manual, "shortened displayed name returns directly to manual preference");
            EditName("MMMMMMMM");
            Advance(150);
            Equal(manual, "ordinary typography fits the complete displayed row");
            tree.FontSize = 28;
            Layout();
            Settle();
            Advance(149);
            Equal(manual, "live typography waits for settling");
            Advance(1);
            if (Width() <= manual || Width() > grown)
                throw new InvalidOperationException($"Live tree typography must grow using current full text: actual={Width()}, preference={manual}.");
            var enlarged = VisualDescendants(tree).OfType<TextBlock>().Single(text => text.Text == "MMMMMMMM (ZZZ Edit)");
            if (NaturalTextWidth(enlarged) > enlarged.ActualWidth + 1)
                throw new InvalidOperationException("Live typography growth must fit the actual compiled header, not an obsolete text width.");
            tree.FontSize = 14;
            Layout();
            Settle();
            Advance(150);
            Advance(2000);
            Equal(manual, "restored typography returns only after complete quiet fit");
            Layout(700, 500);
            EditName(new string('W', 200));
            Advance(5000);
            Equal(0, "compact live edits retain compact allocation");
            Layout(1100, 900);
            Settle();
            Advance(149);
            Equal(manual, "wide re-entry coalesces current content");
            Advance(1);
            Equal(grown, "wide re-entry recomputes content changed in compact mode");
            Layout(1000, 900);
            Settle();
            Advance(150);
            Equal((host.ActualWidth - 8) * .5, "resized growth uses current usable automatic ceiling");
            Layout(1100, 900);
            Settle();
            Advance(150);
            Equal(grown, "returning space recomputes automatic limits without a new expansion");
            EditName("Short");
            Advance(150);
            Advance(2000);
            Equal(manual, "live geometry does not replace the saved manual percentage");
            EditName(new string('W', 200));
            clock.Advance(TimeSpan.FromMilliseconds(150));
            Layout(700, 500);
            Layout(1100, 900);
            Settle();
            Equal(manual, "same-width compact round trip rejects an already queued old layout callback");
            Advance(149);
            Equal(manual, "current layout restarts settling after compact transition");
            Advance(1);
            Equal(grown, "new layout alone sizes current exposed content");
            EditName("Short");
            Advance(150);
            Advance(2000);
            using (var peer = OpenSmokeWorkspace(folder))
            {
                void RefreshPerson(string email, string displayName)
                {
                    if (!peer.ApplyImport(peer.PreviewImport(JsonSerializer.Serialize(new
                        {
                            schemaVersion = 1, batchId = Guid.NewGuid(), observedAt = "2026-12-06T00:00:00Z",
                            people = new[] { new { email, displayName } }
                        })).Id) || !model.RefreshWorkspace())
                        throw new InvalidOperationException("Accepted live tree refresh failed: " + model.Status);
                    Settle();
                    if (((TextBlock)window.FindName("Email")).Text != "editable@example.com")
                        throw new InvalidOperationException("Accepted tree content changed the selected Person identity.");
                }
                TreeViewItem ManagerRow() => (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(
                    tree.Items.Cast<ReportingNode>().Single(node => node.Person.Email == "manager@example.com"));
                RefreshPerson("report159@example.com", "ZZZ Short");
                ManagerRow().IsExpanded = true;
                Settle();
                Advance(150);
                Equal(manual, "complete refreshed short rows fit before offscreen update");
                RefreshPerson("report159@example.com", "ZZZ " + new string('W', 200));
                Advance(149);
                Equal(manual, "accepted offscreen refresh coalesces");
                Advance(1);
                Equal(grown, "accepted refresh includes an exposed unrealized row");
                if (ManagerRow().ItemContainerGenerator.ContainerFromIndex(159) is not null ||
                    !ManagerRow().IsExpanded || scroll.VerticalOffset != 0)
                    throw new InvalidOperationException("Live refresh realized/scrolled the offscreen row or lost expansion.");
                RefreshPerson("report159@example.com", "ZZZ Short");
                Advance(150);
                Advance(1999);
                Equal(grown, "accepted short refresh waits for complete quiet fit");
                RefreshPerson("report159@example.com", "ZZZ " + new string('W', 200));
                Advance(150);
                Advance(2000);
                Equal(grown, "new accepted overflow cancels a pending return");
                RefreshPerson("report159@example.com", "ZZZ Short");
                Advance(150);
                Advance(2000);
                Equal(manual, "accepted complete fit returns directly to saved preference");
                RefreshPerson("manager@example.com", "(Directory " + new string('W', 500) + ")");
                Advance(150);
                Equal(manual, "tooltip-only accepted Directory changes cannot trigger growth");
                RefreshPerson("report159@example.com", "ZZZ " + new string('W', 200));
                clock.Advance(TimeSpan.FromMilliseconds(150));
                RefreshPerson("report159@example.com", "ZZZ Short");
                Equal(manual, "new accepted content rejects an already queued obsolete growth callback");
                Advance(150);
                Advance(2000);
                ManagerRow().IsExpanded = false;
                Settle();
                Advance(150);
                Advance(2000);
            }
            tree.FontSize = 28;
            Settle();
            clock.Advance(TimeSpan.FromMilliseconds(150));
            tree.FontSize = 14;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(1.5, 1.5));
            Settle();
            Equal(manual, "new display state rejects already queued old typography");
            Advance(150);
            if (VisualTreeHelper.GetDpi(tree).PixelsPerDip != 1.5)
                throw new InvalidOperationException("The compiled display-change fixture did not update the actual tree DPI.");
            VisualTreeHelper.SetRootDpi(root, new DpiScale(1, 1));
            Settle();
            Advance(150);
            Equal(manual, "current DPI uses complete logical row geometry without a saved pixel allocation");
            EditName("MMMMMMMM");
            Advance(150);
            tree.FontSize = 28;
            Settle();
            Advance(149);
            VisualTreeHelper.SetRootDpi(root, new DpiScale(1.5, 1.5));
            Settle();
            Advance(149);
            Equal(manual, "actual DPI change cancels obsolete typography settling");
            Advance(1);
            var scaledHeader = VisualDescendants(tree).OfType<TextBlock>().Single(text => text.Text == "MMMMMMMM (ZZZ Edit)");
            if (Width() <= manual || Width() > grown || VisualTreeHelper.GetDpi(scaledHeader).PixelsPerDip != 1.5 ||
                NaturalTextWidth(scaledHeader) > scaledHeader.ActualWidth + 1)
                throw new InvalidOperationException("Actual DPI change must measure and fit current complete compiled text and row chrome.");
            tree.FontSize = 14;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(1, 1));
            EditName("Short");
            Advance(150);
            Advance(2000);
            EditName(new string('W', 200));
            clock.Advance(TimeSpan.FromMilliseconds(150));
            divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Left)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Settle();
            manual -= 10;
            Equal(manual, "manual keyboard adjustment rejects queued live-edit growth");
            tree.FontSize = 28;
            Settle();
            Advance(86400000);
            Equal(manual, "live typography cannot expire a manual overflow pause");
            Layout(700, 500);
            Settle();
            Layout(1100, 900);
            Settle();
            Advance(5000);
            Equal(manual, "compact round trip retains live-content manual pause");
            tree.FontSize = 14;
            EditName("Short");
            Advance(150);
            Advance(1999);
            Equal(manual, "live content re-arms without intermediate movement");
            Advance(1);
            Equal(manual, "live content re-arm never changes the manual width");
            EditName(new string('W', 200));
            Advance(150);
            Equal(grown, "subsequent real name Save grows after live-content re-arm");
            EditName("Short");
            Advance(150);
            Advance(2000);
            using (var locked = new FileStream(preferences, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = root }, 0, Key.Right)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Settle();
                Equal(manual, "failed manual write retains durable preference");
                if (string.IsNullOrWhiteSpace(model.LayoutPreferenceFeedback) ||
                    ((FrameworkElement)window.FindName("OperationalNotice")).Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Rejected pane preference write must remain explicit in the real layout and feedback.");
            }
            if (Math.Abs(new WorkspaceSettings(preferences).GetPaneProportions(folder)!.PeoplePercent -
                100 * manual / (host.ActualWidth - 8)) > .01)
                throw new InvalidOperationException("Rejected preference write replaced the durable manual percentage.");
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Adaptive tree checks must remain invisible.");
            Console.WriteLine("PASS: compiled offscreen expansion/accepted refresh, actual name Save, live typography/DPI/compact/resize, stale content/display callbacks, 150ms burst/bulk completion/cancellation, two-second quiet return/re-arm, mouse/keyboard precedence, persistent overflow, workspace reset, >50% preference and real manual-only save/reopen/failure behavior.");
        }
        finally { ClosePublishedCompiledWindow(window); }
    }
}
