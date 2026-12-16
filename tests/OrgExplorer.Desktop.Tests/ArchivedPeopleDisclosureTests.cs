using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class ArchivedPeopleDisclosureTests(WpfStaFixture sta)
{
    private const string ExpectedHelpText = "Retained profiles, not part of the current reporting org";

    [Fact]
    public Task Archived_people_disclosure_structure_styling_accessibility_zero_count_and_lifecycle() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-lifecycle");
        var settingsDir = Path.Combine(host.Root, "settings");
        host.UseSettingsDirectory(settingsDir);

        var activeFolder = Path.Combine(host.Root, "workspace-active");
        WpfTestHost.SeedWorkspace(activeFolder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000294",
             "observedAt":"2026-12-15T12:00:00Z","people":[
             {"email":"alex@example.com","displayName":"Alex Lead","managerEmail":null},
             {"email":"blair@example.com","displayName":"Blair Report","managerEmail":"alex@example.com"},
             {"email":"casey@example.com","displayName":"Casey Member","preferredName":"Case","managerEmail":"alex@example.com"}]}
            """);

        var allArchivedFolder = Path.Combine(host.Root, "workspace-all-archived");
        WpfTestHost.SeedWorkspace(allArchivedFolder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000295",
             "observedAt":"2026-12-15T12:00:00Z","people":[
             {"email":"solo@example.com","displayName":"Solo Archived","managerEmail":null,"archived":true}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, activeFolder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window);

            // Removed controls and clean single-line heading above the tree.
            Assert.Null(window.FindName("ShowArchivedPeople"));
            Assert.Null(window.FindName("ArchivedPeoplePanel"));
            Assert.Null(window.FindName("ArchivedPeopleCount"));
            Assert.DoesNotContain(WpfTestHost.LogicalDescendants(window.SettingsPanel).OfType<FrameworkElement>(),
                el => (AutomationProperties.GetAutomationId(el) ?? "").Contains("Archived", StringComparison.OrdinalIgnoreCase) ||
                      (el is ContentControl cc && (cc.Content?.ToString() ?? "").Contains("archived", StringComparison.OrdinalIgnoreCase)));
            Assert.DoesNotContain(WpfTestHost.LogicalDescendants((DependencyObject)window.OpenSettingsButton.Parent).OfType<FrameworkElement>(),
                el => (AutomationProperties.GetAutomationId(el) ?? "").Contains("Archived", StringComparison.OrdinalIgnoreCase));

            var browsingTexts = WpfTestHost.LogicalDescendants(window.BrowsingPanel).OfType<TextBlock>().ToArray();
            Assert.Single(browsingTexts, text => text.Text == "Imported reporting population");
            Assert.DoesNotContain(browsingTexts, text => text.Text.Contains("Archived profiles:", StringComparison.Ordinal));

            // Bottom docking beneath a subtle top separator and above TreeExpansionPanel.
            Assert.True(WpfTestHost.ContainsLogical(window.BrowsingPanel, window.ArchivedPeopleSection));
            Assert.Equal(Dock.Bottom, DockPanel.GetDock(window.ArchivedPeopleSection));
            Assert.Equal(new Thickness(0, 1, 0, 0), window.ArchivedPeopleSection.BorderThickness);
            Assert.Equal(0, Grid.GetRow(window.BrowsingPanel));
            Assert.Equal(1, Grid.GetRow(window.TreeExpansionPanel));

            // Quiet secondary disclosure style, header-scoped tooltip, help text, and Favorites-matching list styling.
            Assert.Same(window.FindResource("ReadingDisclosure"), window.ArchivedPeopleDisclosure.Style);
            Assert.Equal("ArchivedPeopleDisclosure", AutomationProperties.GetAutomationId(window.ArchivedPeopleDisclosure));
            Assert.Equal(ExpectedHelpText, AutomationProperties.GetHelpText(window.ArchivedPeopleDisclosure));
            Assert.Null(window.ArchivedPeopleDisclosure.ToolTip);
            Assert.Equal("ArchivedPeople", AutomationProperties.GetAutomationId(window.ArchivedPeopleList));
            Assert.Equal(Brushes.Transparent, window.ArchivedPeopleList.Background);
            Assert.Equal(new Thickness(0), window.ArchivedPeopleList.BorderThickness);
            Assert.Equal(220, window.ArchivedPeopleList.MaxHeight);
            Assert.Same(window.FindResource("NavigationRow"), window.ArchivedPeopleList.ItemContainerStyle.BasedOn);

            // Hidden at zero archived people.
            Assert.Equal(Visibility.Collapsed, window.ArchivedPeopleSection.Visibility);
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            // 0 -> 1: appears collapsed with live count.
            Assert.True(model.EditPersonArchived("casey@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleSection.Visibility == Visibility.Visible &&
                window.ArchivedPeopleHeader.Text == "Archived people (1)");
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Equal("Archived people (1)", AutomationProperties.GetName(window.ArchivedPeopleDisclosure));

            // Accessibility: ExpandCollapsePattern + keyboard-focusable header ToggleButton with HelpText and header-scoped ToolTip.
            WpfTestHost.Layout(window);
            var disclosurePeer = Assert.IsAssignableFrom<AutomationPeer>(
                UIElementAutomationPeer.CreatePeerForElement(window.ArchivedPeopleDisclosure));
            var expandCollapse = GetExpandCollapsePattern(window.ArchivedPeopleDisclosure);
            Assert.Equal(ExpandCollapseState.Collapsed, expandCollapse.ExpandCollapseState);
            Assert.Equal(ExpectedHelpText, disclosurePeer.GetHelpText());

            var headerToggle = Assert.IsType<ToggleButton>(
                window.ArchivedPeopleDisclosure.Template.FindName("HeaderToggle", window.ArchivedPeopleDisclosure));
            Assert.Equal(ExpectedHelpText, headerToggle.ToolTip);
            Assert.Equal(ExpectedHelpText, AutomationProperties.GetHelpText(headerToggle));
            var togglePeer = Assert.IsAssignableFrom<AutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(headerToggle));
            Assert.True(headerToggle.Focusable && KeyboardNavigation.GetIsTabStop(headerToggle));
            Assert.Equal("Archived people (1)", togglePeer.GetName());
            Assert.Equal(ExpectedHelpText, togglePeer.GetHelpText());
            FocusManager.SetFocusedElement(window, headerToggle);
            Assert.Same(headerToggle, FocusManager.GetFocusedElement(window));

            // ReadingDisclosure without HelpText keeps HeaderToggle.ToolTip null (never an empty tooltip).
            Assert.Same(window.FindResource("ReadingDisclosure"), window.HistoryAccess.Style);
            Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(window.HistoryAccess)));
            var historyToggle = Assert.IsType<ToggleButton>(
                window.HistoryAccess.Template.FindName("HeaderToggle", window.HistoryAccess));
            Assert.Null(historyToggle.ToolTip);

            // Expand via UIA ExpandCollapsePattern and verify combined heading and AutomationIds on rows.
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleDisclosure.IsExpanded && model.PeopleNavigation.ArchivedPeopleVisible);
            WpfTestHost.Layout(window);
            Assert.Equal(ExpandCollapseState.Expanded, expandCollapse.ExpandCollapseState);

            var caseyItem = Assert.IsType<ListBoxItem>(
                window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Equal("casey@example.com", AutomationProperties.GetAutomationId(caseyItem));
            Assert.Equal("Case (Casey Member)", AutomationProperties.GetName(caseyItem));
            Assert.Equal("Case (Casey Member)", caseyItem.ToolTip);

            // 1 -> 2: live count updates while staying expanded.
            Assert.True(model.EditPersonArchived("blair@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleHeader.Text == "Archived people (2)");
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Equal("Archived people (2)", AutomationProperties.GetName(window.ArchivedPeopleDisclosure));

            // Collapse and re-expand via header ToggleButton toggle provider.
            var headerToggleProvider = Assert.IsAssignableFrom<IToggleProvider>(
                togglePeer.GetPattern(PatternInterface.Toggle));
            headerToggleProvider.Toggle();
            await WpfTestHost.WaitUntilAsync(window, () =>
                !window.ArchivedPeopleDisclosure.IsExpanded && !model.PeopleNavigation.ArchivedPeopleVisible);
            headerToggleProvider.Toggle();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleDisclosure.IsExpanded && model.PeopleNavigation.ArchivedPeopleVisible);

            // 2 -> 1 -> 0: hides and resets expansion to collapsed when last archived person is reactivated.
            Assert.True(model.EditPersonArchived("blair@example.com", false));
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleHeader.Text == "Archived people (1)");
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);

            Assert.True(model.EditPersonArchived("casey@example.com", false));
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleSection.Visibility == Visibility.Collapsed);
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            // 0 -> 1 again: reappears collapsed rather than popping open.
            Assert.True(model.EditPersonArchived("casey@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleSection.Visibility == Visibility.Visible &&
                window.ArchivedPeopleHeader.Text == "Archived people (1)");
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            // Expand, then switch to an all-archived Workspace: starts collapsed and never persists setting.
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleDisclosure.IsExpanded);

            await WpfTestHost.OpenWorkspaceAsync(window, choices, allArchivedFolder);
            WpfTestHost.Layout(window);
            Assert.Equal(Visibility.Visible, window.ExplorerPanel.Visibility);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            Assert.Equal(Visibility.Visible, window.ArchivedPeopleSection.Visibility);
            Assert.Equal("Archived people (1)", window.ArchivedPeopleHeader.Text);
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            var settingsPath = Path.Combine(settingsDir, "workspace-settings.json");
            if (File.Exists(settingsPath))
                Assert.DoesNotContain("ArchivedPeopleVisible", File.ReadAllText(settingsPath), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Search_and_history_reveal_archived_person_in_wide_and_compact_layouts_without_unarchiving() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-search-history");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray(
            new JsonObject { ["email"] = "alex@example.com", ["displayName"] = "Alex Active", ["managerEmail"] = null },
            new JsonObject { ["email"] = "blair@example.com", ["displayName"] = "Blair Active", ["managerEmail"] = "alex@example.com" });
        for (var i = 1; i <= 11; i++)
            people.Add(new JsonObject
            {
                ["email"] = $"archived{i:00}@example.com",
                ["displayName"] = $"Archived Person {i:00}",
                ["managerEmail"] = null,
                ["archived"] = true
            });
        people.Add(new JsonObject
        {
            ["email"] = "zara@example.com",
            ["displayName"] = "Zara Last Archived",
            ["managerEmail"] = null,
            ["archived"] = true
        });
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.Parse("39000000-0000-4000-8000-000000000296"),
            observedAt = "2026-12-15T12:00:00Z",
            people
        }));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window, 1100, 900);

            Assert.Equal("alex@example.com", window.Email.Text);
            Assert.Equal(Visibility.Visible, window.ArchivedPeopleSection.Visibility);
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);

            // Wide-layout Search replaces browsing regions, then activation expands disclosure, scrolls & focuses row without unarchiving.
            window.SearchQuery.Text = "Zara";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchPanel.Visibility == Visibility.Visible &&
                window.BrowsingPanel.Visibility == Visibility.Collapsed &&
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "zara@example.com"));

            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "zara@example.com" &&
                window.SearchQuery.Text == "" &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                FocusManager.GetFocusedElement(window) is ListBoxItem item &&
                AutomationProperties.GetAutomationId(item) == "zara@example.com");
            WpfTestHost.Layout(window, 1100, 900);
            Assert.True(model.GetRelationships("zara@example.com")!.Person.Archived);
            Assert.DoesNotContain(model.ReportingRoots, node => node.Person.Email == "zara@example.com");
            var zaraItem = Assert.IsType<PersonProfile>(window.ArchivedPeopleList.SelectedItem);
            Assert.Equal("zara@example.com", zaraItem.Email);
            var archivedScroll = Assert.Single(WpfTestHost.VisualDescendants(window.ArchivedPeopleList).OfType<ScrollViewer>());
            var zaraContainer = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(zaraItem));
            var content = (FrameworkElement)window.Content;
            var viewportHost = (FrameworkElement)(archivedScroll.Template.FindName("PART_ScrollContentPresenter", archivedScroll) ?? archivedScroll);
            var viewportBounds = WpfTestHost.BoundsIn(content, viewportHost);
            var itemBounds = WpfTestHost.BoundsIn(content, zaraContainer);
            Assert.True(archivedScroll.VerticalOffset > 0, "Expected Zara at the bottom of 12 archived rows to scroll into view.");
            Assert.True(
                itemBounds.Top >= viewportBounds.Top - 0.5 && itemBounds.Bottom <= viewportBounds.Bottom + 0.5,
                $"Expected revealed archived row inside viewport: item={itemBounds}; viewport={viewportBounds}; offset={archivedScroll.VerticalOffset}.");

            // Navigate to active Blair, collapse disclosure, then Back & Forward history auto-expand and reveal Zara.
            WpfTestHost.SelectTreePerson(window, "blair@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "blair@example.com");

            var expandCollapse = GetExpandCollapsePattern(window.ArchivedPeopleDisclosure);
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);

            FocusManager.SetFocusedElement(window, window.PersonBackButton);
            WpfTestHost.Click(window.PersonBackButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "zara@example.com" &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                window.ArchivedPeopleList.SelectedItem is PersonProfile backSelected &&
                backSelected.Email == "zara@example.com");
            await WpfTestHost.SettleAsync();
            Assert.True(model.GetRelationships("zara@example.com")!.Person.Archived);
            Assert.Equal("zara@example.com", Assert.IsType<PersonProfile>(window.ArchivedPeopleList.SelectedItem).Email);
            Assert.Same(window.PersonBackButton, FocusManager.GetFocusedElement(window));

            WpfTestHost.Click(window.PersonBackButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "alex@example.com");
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);

            FocusManager.SetFocusedElement(window, window.PersonForwardButton);
            WpfTestHost.Click(window.PersonForwardButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "zara@example.com" &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                window.ArchivedPeopleList.SelectedItem is PersonProfile forwardSelected &&
                forwardSelected.Email == "zara@example.com");
            await WpfTestHost.SettleAsync();
            Assert.Same(window.PersonForwardButton, FocusManager.GetFocusedElement(window));

            // Compact layout Search activation dismisses overlay, focuses People button, and keeps disclosure expanded on reopen.
            WpfTestHost.SelectTreePerson(window, "alex@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "alex@example.com");
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);

            WpfTestHost.Layout(window, 700, 600);
            Assert.Equal(Visibility.Visible, window.OpenPeopleButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            window.SearchQuery.Text = "Zara";
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.PeopleNavigation.OverlayOpen &&
                window.PeoplePanel.Visibility == Visibility.Visible &&
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "zara@example.com"));

            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "zara@example.com" &&
                window.SearchQuery.Text == "" &&
                !model.PeopleNavigation.OverlayOpen &&
                window.PeoplePanel.Visibility == Visibility.Collapsed);
            Assert.Same(window.OpenPeopleButton, FocusManager.GetFocusedElement(window));
            Assert.True(model.PeopleNavigation.ArchivedPeopleVisible);
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);

            WpfTestHost.Click(window.OpenPeopleButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.PeopleNavigation.OverlayOpen &&
                window.PeoplePanel.Visibility == Visibility.Visible &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                window.ArchivedPeopleList.SelectedItem is PersonProfile selected &&
                selected.Email == "zara@example.com");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Favorites_and_manager_links_auto_expand_disclosure_while_active_navigation_manual_archival_and_search_clear_preserve_state() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-non-auto-expand");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000297",
             "observedAt":"2026-12-15T12:00:00Z","people":[
             {"email":"boss@example.com","displayName":"Boss Archived","managerEmail":null,"archived":true},
             {"email":"former@example.com","displayName":"Former Favorite","managerEmail":"boss@example.com","isFavorite":true,"archived":true},
             {"email":"alex@example.com","displayName":"Alex Active","managerEmail":null,"isFavorite":true},
             {"email":"blair@example.com","displayName":"Blair Report","managerEmail":"alex@example.com"},
             {"email":"casey@example.com","displayName":"Casey Report","managerEmail":"alex@example.com"}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window, 1100, 900);

            Assert.Equal(Visibility.Visible, window.ArchivedPeopleSection.Visibility);
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            await WpfTestHost.WaitUntilAsync(window, () => window.FavoritesList.Items.Count == 2);

            static void SelectFavorite(MainWindow target, string email)
            {
                var listPeer = Assert.IsType<ListBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(target.FavoritesList));
                var match = listPeer.GetChildren()
                    .FirstOrDefault(child => string.Equals(child.GetAutomationId(), email, StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(match);
                Assert.IsAssignableFrom<ISelectionItemProvider>(match!.GetPattern(PatternInterface.SelectionItem)).Select();
            }

            // Collapsed state: Favorites click on an archived Favorite auto-expands disclosure and selects row.
            SelectFavorite(window, "former@example.com");
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "former@example.com" &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                window.ArchivedPeopleList.SelectedItem is PersonProfile favSelected &&
                favSelected.Email == "former@example.com");
            Assert.True(model.PeopleNavigation.ArchivedPeopleVisible);

            // Collapse again, then Manager-link click to archived manager auto-expands disclosure and selects row.
            var expandCollapse = GetExpandCollapsePattern(window.ArchivedPeopleDisclosure);
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.True(window.Manager.IsEnabled);
            WpfTestHost.Click(window.Manager);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "boss@example.com" &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                window.ArchivedPeopleList.SelectedItem is PersonProfile mgrSelected &&
                mgrSelected.Email == "boss@example.com");
            Assert.True(model.PeopleNavigation.ArchivedPeopleVisible);

            // Collapsed state: selecting an active Person and manual archival keep disclosure collapsed.
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);
            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "casey@example.com");
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);
            Assert.True(model.EditPersonArchived("casey@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleHeader.Text == "Archived people (3)");
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            // Search clear while collapsed restores collapsed disclosure state.
            window.SearchQuery.Text = "Alex";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchPanel.Visibility == Visibility.Visible &&
                window.BrowsingPanel.Visibility == Visibility.Collapsed);
            WpfTestHost.Click(window.ClearSearchButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.BrowsingPanel.Visibility == Visibility.Visible &&
                window.SearchPanel.Visibility == Visibility.Collapsed);
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            // Open disclosure: Favorites click, Manager-link click, active-person selection, and manual archival stay open and sync selection.
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleDisclosure.IsExpanded);

            SelectFavorite(window, "former@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "former@example.com");
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Equal("former@example.com", Assert.IsType<PersonProfile>(window.ArchivedPeopleList.SelectedItem).Email);

            WpfTestHost.Click(window.Manager);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "boss@example.com");
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Equal("boss@example.com", Assert.IsType<PersonProfile>(window.ArchivedPeopleList.SelectedItem).Email);

            SelectFavorite(window, "alex@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "alex@example.com");
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Null(window.ArchivedPeopleList.SelectedItem);

            WpfTestHost.SelectTreePerson(window, "blair@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "blair@example.com");
            Assert.True(model.EditPersonArchived("blair@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleHeader.Text == "Archived people (4)" &&
                window.ArchivedPeopleList.SelectedItem is PersonProfile selected &&
                selected.Email == "blair@example.com");
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);

            // Search clear while expanded restores expanded disclosure state.
            window.SearchQuery.Text = "Alex";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchPanel.Visibility == Visibility.Visible &&
                window.BrowsingPanel.Visibility == Visibility.Collapsed);
            WpfTestHost.Click(window.ClearSearchButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.BrowsingPanel.Visibility == Visibility.Visible &&
                window.SearchPanel.Visibility == Visibility.Collapsed);
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.True(model.PeopleNavigation.ArchivedPeopleVisible);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Direct_archived_row_selection_honors_navigation_guards_preserves_drafts_and_dismisses_compact_overlay() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-direct-selection");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000298",
             "observedAt":"2026-12-15T12:00:00Z","people":[
             {"email":"alex@example.com","displayName":"Alex Active","managerEmail":null},
             {"email":"dana@example.com","displayName":"Dana Archived","managerEmail":null,"archived":true}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);

            // Stage pending profile and preferred-name drafts on Alex.
            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Unsaved Engineering";
            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = "Lexi";

            // Switch to compact layout, open People overlay, and expand Archived people.
            WpfTestHost.Layout(window, 700, 600);
            WpfTestHost.Click(window.OpenPeopleButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.PeopleNavigation.OverlayOpen && window.PeoplePanel.Visibility == Visibility.Visible);
            var expandCollapse = GetExpandCollapsePattern(window.ArchivedPeopleDisclosure);
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleDisclosure.IsExpanded);

            // Rejected direct archived-row selection leaves profile, drafts, selection, and compact overlay intact.
            var unavailable = new PersonProfile("missing@example.com", "Missing Archived", null, null, true);
            window.ArchivedPeopleList.ItemsSource = new[] { unavailable, model.ArchivedPeople[0] };
            window.ArchivedPeopleList.SelectedItem = unavailable;
            await WpfTestHost.SettleAsync();

            Assert.Equal("alex@example.com", window.Email.Text);
            Assert.Equal("Unsaved Engineering", window.Department.Text);
            Assert.Equal("Lexi", window.PreferredName.Text);
            Assert.Null(window.ArchivedPeopleList.SelectedItem);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Contains("unavailable", window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);

            // Accepted direct archived-row selection opens Dana, dismisses compact overlay, focuses Email, and preserves Alex's drafts.
            var dana = Assert.Single(window.ArchivedPeopleList.Items.Cast<PersonProfile>(), p => p.Email == "dana@example.com");
            window.ArchivedPeopleList.SelectedItem = dana;
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "dana@example.com" &&
                !model.PeopleNavigation.OverlayOpen &&
                window.PeoplePanel.Visibility == Visibility.Collapsed &&
                ReferenceEquals(FocusManager.GetFocusedElement(window), window.Email));

            Assert.Equal("Dana Archived", window.ProfileHeading.Text);
            Assert.Equal("dana@example.com", Assert.IsType<PersonProfile>(window.ArchivedPeopleList.SelectedItem).Email);

            // Returning to Alex restores the retained profile & preferred-name drafts intact.
            WpfTestHost.Click(window.OpenPeopleButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.PeopleNavigation.OverlayOpen && window.PeoplePanel.Visibility == Visibility.Visible);
            WpfTestHost.SelectTreePerson(window, "alex@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "alex@example.com");
            Assert.Equal("Unsaved Engineering", window.Department.Text);
            Assert.Equal("Lexi", window.PreferredName.Text);

            WpfTestHost.Click(window.CancelPreferredNameButton);
            WpfTestHost.Click(window.CancelProfileButton);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Archived_people_list_dynamically_caps_height_across_window_sizes_reclaims_space_and_restores_ceiling() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-responsive-cap");
        var folder = Path.Combine(host.Root, "workspace");
        SeedLargeWorkspace(folder, activeReports: 16, archivedPeople: 16);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window, 1920, 1080);

            var expandCollapse = GetExpandCollapsePattern(window.ArchivedPeopleDisclosure);
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleDisclosure.IsExpanded);

            var tallWide = await MeasureBrowsingGeometryAsync(window, model, 1920, 1080);
            AssertBrowsingGeometry(window, tallWide, expectCeiling: true, minPeopleHeight: 400, minArchivedHeight: 200);

            var tallStandard = await MeasureBrowsingGeometryAsync(window, model, 1024, 768);
            AssertBrowsingGeometry(window, tallStandard, expectCeiling: true, minPeopleHeight: 300, minArchivedHeight: 200);

            var medium = await MeasureBrowsingGeometryAsync(window, model, 900, 600);
            AssertBrowsingGeometry(window, medium, expectCeiling: false, minPeopleHeight: 200, minArchivedHeight: 80);

            var shortWindow = await MeasureBrowsingGeometryAsync(window, model, 700, 500);
            AssertBrowsingGeometry(window, shortWindow, expectCeiling: false, minPeopleHeight: 150, minArchivedHeight: 60);

            var shortClient = await MeasureBrowsingGeometryAsync(window, model, 684, 461);
            AssertBrowsingGeometry(window, shortClient, expectCeiling: false, minPeopleHeight: 130, minArchivedHeight: 60);

            Assert.True(shortClient.ArchivedMaxHeight < shortWindow.ArchivedMaxHeight,
                $"Expected tighter cap at 684x461 ({shortClient.ArchivedMaxHeight}) than 700x500 ({shortWindow.ArchivedMaxHeight}).");
            Assert.True(shortWindow.ArchivedMaxHeight < medium.ArchivedMaxHeight,
                $"Expected tighter cap at 700x500 ({shortWindow.ArchivedMaxHeight}) than 900x600 ({medium.ArchivedMaxHeight}).");
            Assert.True(medium.ArchivedMaxHeight < tallStandard.ArchivedMaxHeight,
                $"Expected tighter cap at 900x600 ({medium.ArchivedMaxHeight}) than 1024x768 ({tallStandard.ArchivedMaxHeight}).");

            // Collapsing on a short window immediately reclaims the archived list height for PeopleList.
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);
            WpfTestHost.Layout(window, 684, 461);
            var collapsedPeopleHeight = window.PeopleList.ActualHeight;
            Assert.True(collapsedPeopleHeight >= shortClient.PeopleHeight + shortClient.ArchivedHeight - 2,
                $"Expected PeopleList ({collapsedPeopleHeight}) to reclaim collapsed archived list height ({shortClient.ArchivedHeight}) from {shortClient.PeopleHeight}.");

            // Re-expanding and resizing back to a tall window restores the full 220 DIP ceiling without stale constraints.
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleDisclosure.IsExpanded);
            var restoredTall = await MeasureBrowsingGeometryAsync(window, model, 1920, 1080);
            AssertBrowsingGeometry(window, restoredTall, expectCeiling: true, minPeopleHeight: 400, minArchivedHeight: 200);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Archived_people_height_cap_recomputes_for_populated_favorites_and_scrolls_within_short_bounds() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-favorites-cap");
        var folder = Path.Combine(host.Root, "workspace");
        SeedLargeWorkspace(folder, activeReports: 16, archivedPeople: 16);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window, 1100, 900);

            var expandCollapse = GetExpandCollapsePattern(window.ArchivedPeopleDisclosure);
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleDisclosure.IsExpanded);

            var emptyShort = await MeasureBrowsingGeometryAsync(window, model, 684, 461);
            AssertBrowsingGeometry(window, emptyShort, expectCeiling: false, minPeopleHeight: 130, minArchivedHeight: 60);

            // Adding 3 Favorites shrinks the cap dynamically without any window resize.
            for (var i = 1; i <= 3; i++) Assert.True(model.EditFavorite($"active{i:D2}@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () => window.FavoriteCount.Text == "Favorites: 3");
            var threeFavoritesShort = await MeasureBrowsingGeometryAsync(window, model, 684, 461);
            AssertBrowsingGeometry(window, threeFavoritesShort, expectCeiling: false, minPeopleHeight: 90, minArchivedHeight: 40);
            Assert.True(threeFavoritesShort.ArchivedMaxHeight < emptyShort.ArchivedMaxHeight,
                $"Expected cap to shrink with 3 Favorites ({threeFavoritesShort.ArchivedMaxHeight} vs {emptyShort.ArchivedMaxHeight}).");

            // Maxing out Favorites (8 items hitting the 180 DIP FavoritesList cap) shrinks further while keeping PeopleList usable.
            for (var i = 4; i <= 8; i++) Assert.True(model.EditFavorite($"active{i:D2}@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () => window.FavoriteCount.Text == "Favorites: 8");
            var maxedFavoritesShort = await MeasureBrowsingGeometryAsync(window, model, 684, 461);
            Assert.True(window.FavoritesList.ActualHeight >= 175,
                $"Expected FavoritesList to hit its 180 DIP cap, got {window.FavoritesList.ActualHeight}.");
            AssertBrowsingGeometry(window, maxedFavoritesShort, expectCeiling: false, minPeopleHeight: 45, minArchivedHeight: 28);
            Assert.True(maxedFavoritesShort.ArchivedMaxHeight < threeFavoritesShort.ArchivedMaxHeight,
                $"Expected cap to shrink further with maxed Favorites ({maxedFavoritesShort.ArchivedMaxHeight} vs {threeFavoritesShort.ArchivedMaxHeight}).");

            // Scrolling inside the tightly capped ArchivedPeopleList brings the last archived item into view within bounds.
            var lastArchived = Assert.Single(window.ArchivedPeopleList.Items.Cast<PersonProfile>(),
                p => p.Email == "archived16@example.com");
            var archivedScroll = Assert.IsType<ScrollViewer>(
                WpfTestHost.VisualDescendants(window.ArchivedPeopleList).OfType<ScrollViewer>().First());
            archivedScroll.ScrollToVerticalOffset(archivedScroll.ScrollableHeight);
            WpfTestHost.Layout(window, 684, 461);
            Assert.True(archivedScroll.VerticalOffset > 0);
            var lastContainer = Assert.IsType<ListBoxItem>(
                window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(lastArchived));
            var lastBounds = WpfTestHost.BoundsIn(window.ArchivedPeopleList, lastContainer);
            Assert.True(lastBounds.Top >= -0.5 && lastBounds.Bottom <= window.ArchivedPeopleList.ActualHeight + 0.5,
                $"Expected scrolled last archived row ({lastBounds}) within ArchivedPeopleList height ({window.ArchivedPeopleList.ActualHeight}).");

            // Verify maxed Favorites across 700x500, 900x600, 1024x768, and 1920x1080.
            var maxed700 = await MeasureBrowsingGeometryAsync(window, model, 700, 500);
            AssertBrowsingGeometry(window, maxed700, expectCeiling: false, minPeopleHeight: 70, minArchivedHeight: 28);

            var maxed900 = await MeasureBrowsingGeometryAsync(window, model, 900, 600);
            AssertBrowsingGeometry(window, maxed900, expectCeiling: false, minPeopleHeight: 120, minArchivedHeight: 80);

            var maxed1024 = await MeasureBrowsingGeometryAsync(window, model, 1024, 768);
            AssertBrowsingGeometry(window, maxed1024, expectCeiling: false, minPeopleHeight: 200, minArchivedHeight: 130);

            var maxed1920 = await MeasureBrowsingGeometryAsync(window, model, 1920, 1080);
            AssertBrowsingGeometry(window, maxed1920, expectCeiling: true, minPeopleHeight: 400, minArchivedHeight: 200);

            // Clearing Favorites on 684x461 dynamically expands the cap back to the empty-Favorites short cap.
            _ = await MeasureBrowsingGeometryAsync(window, model, 684, 461);
            for (var i = 1; i <= 8; i++) Assert.True(model.EditFavorite($"active{i:D2}@example.com", false));
            await WpfTestHost.WaitUntilAsync(window, () => window.FavoriteCount.Text == "Favorites: 0");
            var clearedShort = await MeasureBrowsingGeometryAsync(window, model, 684, 461);
            AssertBrowsingGeometry(window, clearedShort, expectCeiling: false, minPeopleHeight: 130, minArchivedHeight: 60);
            Assert.InRange(clearedShort.ArchivedMaxHeight, emptyShort.ArchivedMaxHeight - 1, emptyShort.ArchivedMaxHeight + 1);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Archived_people_height_cap_accounts_for_tree_expansion_panel_search_reveal_and_converges_without_oscillation() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-expansion-and-reveal");
        var folder = Path.Combine(host.Root, "workspace");
        SeedLargeWorkspace(folder, activeReports: 16, archivedPeople: 16);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window, 1100, 900);

            var expandCollapse = GetExpandCollapsePattern(window.ArchivedPeopleDisclosure);
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () => window.ArchivedPeopleDisclosure.IsExpanded);

            var baseline700 = await MeasureBrowsingGeometryAsync(window, model, 700, 500);
            AssertBrowsingGeometry(window, baseline700, expectCeiling: false, minPeopleHeight: 150, minArchivedHeight: 60);

            // Active bottom TreeExpansionPanel reduces BrowsingPanel height and tightens the archived cap with zero overlap.
            window.TreeExpansionStatus.Text = "Expanding subtree: 12 imported People checked; 3 branches expanded.";
            window.CancelTreeExpansionButton.Visibility = Visibility.Visible;
            window.TreeExpansionPanel.Visibility = Visibility.Visible;
            var withProgress700 = await MeasureBrowsingGeometryAsync(window, model, 700, 500);
            Assert.True(withProgress700.BrowsingHeight < baseline700.BrowsingHeight);
            Assert.True(withProgress700.ArchivedMaxHeight < baseline700.ArchivedMaxHeight,
                $"Expected cap to tighten when TreeExpansionPanel is visible ({withProgress700.ArchivedMaxHeight} vs {baseline700.ArchivedMaxHeight}).");
            AssertBrowsingGeometry(window, withProgress700, expectCeiling: false, minPeopleHeight: 120, minArchivedHeight: 50);

            var archivedInPane = WpfTestHost.BoundsIn(window.PeoplePanel, window.ArchivedPeopleSection);
            var progressInPane = WpfTestHost.BoundsIn(window.PeoplePanel, window.TreeExpansionPanel);
            Assert.True(archivedInPane.Bottom <= progressInPane.Top + 0.5,
                $"ArchivedPeopleSection ({archivedInPane.Bottom}) overlaps TreeExpansionPanel ({progressInPane.Top}).");

            // Hiding TreeExpansionPanel immediately restores the baseline short-window cap.
            window.TreeExpansionPanel.Visibility = Visibility.Collapsed;
            var restored700 = await MeasureBrowsingGeometryAsync(window, model, 700, 500);
            Assert.InRange(restored700.ArchivedMaxHeight, baseline700.ArchivedMaxHeight - 1, baseline700.ArchivedMaxHeight + 1);

            // Adding Favorites while BrowsingPanel is hidden in Search and then revealing an archived person on a short window
            // updates the cap cleanly and reveals the archived row inside the capped viewport.
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);
            window.SearchQuery.Text = "Archived Member 16";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchPanel.Visibility == Visibility.Visible &&
                window.BrowsingPanel.Visibility == Visibility.Collapsed &&
                window.SearchResults.Items.Count == 1);

            for (var i = 1; i <= 5; i++) Assert.True(model.EditFavorite($"active{i:D2}@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () => window.FavoriteCount.Text == "Favorites: 5");

            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "archived16@example.com" &&
                window.BrowsingPanel.Visibility == Visibility.Visible &&
                !model.PeopleNavigation.OverlayOpen);

            var revealed700 = await MeasureBrowsingGeometryAsync(window, model, 700, 500);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleDisclosure.IsExpanded &&
                window.ArchivedPeopleList.SelectedItem is PersonProfile selected &&
                selected.Email == "archived16@example.com");
            await WpfTestHost.SettleAsync();
            revealed700 = await MeasureBrowsingGeometryAsync(window, model, 700, 500);

            AssertBrowsingGeometry(window, revealed700, expectCeiling: false, minPeopleHeight: 80, minArchivedHeight: 40);
            Assert.True(revealed700.ArchivedMaxHeight < baseline700.ArchivedMaxHeight,
                $"Expected cap to reflect Favorites added during Search ({revealed700.ArchivedMaxHeight} vs {baseline700.ArchivedMaxHeight}).");

            var revealedItem = Assert.IsType<PersonProfile>(window.ArchivedPeopleList.SelectedItem);
            var revealedContainer = Assert.IsType<ListBoxItem>(
                window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(revealedItem));
            var revealedBounds = WpfTestHost.BoundsIn(window.ArchivedPeopleList, revealedContainer);
            Assert.True(revealedBounds.Top >= -0.5 && revealedBounds.Bottom <= window.ArchivedPeopleList.ActualHeight + 0.5,
                $"Expected revealed archived row ({revealedBounds}) within capped ArchivedPeopleList ({window.ArchivedPeopleList.ActualHeight}).");

            // Repeated layout passes converge identically with zero feedback-loop oscillation.
            for (var pass = 0; pass < 3; pass++)
            {
                WpfTestHost.Layout(window, 700, 500);
                Assert.Equal(revealed700.ArchivedMaxHeight, window.ArchivedPeopleList.MaxHeight);
                Assert.Equal(revealed700.ArchivedHeight, window.ArchivedPeopleList.ActualHeight);
                Assert.Equal(revealed700.PeopleHeight, window.PeopleList.ActualHeight);
            }
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Keyboard_tab_order_visits_favorites_then_reporting_tree_then_archived_disclosure() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("archived-disclosure-tab-order");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000296",
             "observedAt":"2026-12-15T12:00:00Z","people":[
             {"email":"alex@example.com","displayName":"Alex Lead","managerEmail":null},
             {"email":"blair@example.com","displayName":"Blair Report","managerEmail":"alex@example.com"},
             {"email":"dana@example.com","displayName":"Dana Former","managerEmail":null,"archived":true},
             {"email":"evan@example.com","displayName":"Evan Former","managerEmail":null,"archived":true}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            Assert.True(model.EditFavorite("blair@example.com", true));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.FavoritesList.Items.Count == 1 &&
                window.ArchivedPeopleSection.Visibility == Visibility.Visible);
            WpfTestHost.Layout(window, 1100, 900);

            Assert.Equal(KeyboardNavigationMode.Local, KeyboardNavigation.GetTabNavigation(window.BrowsingPanel));
            Assert.Equal(KeyboardNavigationMode.Local, KeyboardNavigation.GetTabNavigation(window.ArchivedPeopleSection));
            Assert.True(KeyboardNavigation.GetTabIndex(window.FavoritesList) < KeyboardNavigation.GetTabIndex(window.PeopleList));
            Assert.True(KeyboardNavigation.GetTabIndex(window.PeopleList) < KeyboardNavigation.GetTabIndex(window.ArchivedPeopleSection));

            var headerToggle = Assert.IsType<ToggleButton>(
                window.ArchivedPeopleDisclosure.Template.FindName("HeaderToggle", window.ArchivedPeopleDisclosure));
            var favoriteRow = Assert.IsType<ListBoxItem>(
                window.FavoritesList.ItemContainerGenerator.ContainerFromIndex(0));

            static bool IsInside(DependencyObject? element, DependencyObject ancestor)
            {
                for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
                    if (ReferenceEquals(current, ancestor)) return true;
                return false;
            }

            using var presentation = new HeadlessPresentationSource((Visual)window.Content);
            WpfTestHost.AssertInvisible(window);

            var knType = typeof(KeyboardNavigation);
            var knCurrent = knType.GetProperty("Current", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            var navPropField = knType.GetField("_navigationProperty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var getGroupParent = knType.GetMethod("GetGroupParent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, [typeof(DependencyObject)], null)!;
            var getNextTab = knType.GetMethod("GetNextTab", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var getPrevTab = knType.GetMethod("GetPrevTab", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            DependencyObject StepFocus(DependencyObject start, FocusNavigationDirection direction)
            {
                var previousNavProp = navPropField.GetValue(knCurrent);
                try
                {
                    navPropField.SetValue(knCurrent, KeyboardNavigation.TabNavigationProperty);
                    var groupParent = (DependencyObject)getGroupParent.Invoke(knCurrent, [start])!;
                    var next = direction == FocusNavigationDirection.Next
                        ? (DependencyObject?)getNextTab.Invoke(knCurrent, [start, groupParent, false])
                        : (DependencyObject?)getPrevTab.Invoke(knCurrent, [start, groupParent, false]);
                    Assert.NotNull(next);
                    Assert.NotSame(start, next);
                    return next;
                }
                finally
                {
                    navPropField.SetValue(knCurrent, previousNavProp);
                }
            }

            // Collapsed disclosure: Tab walks SearchQuery -> Favorites -> reporting tree -> Archived people header toggle -> out of BrowsingPanel.
            var firstInBrowsing = StepFocus(window.SearchQuery, FocusNavigationDirection.Next);
            Assert.True(IsInside(firstInBrowsing, window.FavoritesList),
                $"Expected Tab from SearchQuery to enter FavoritesList first, got {firstInBrowsing}.");

            var afterFavorites = StepFocus(favoriteRow, FocusNavigationDirection.Next);
            Assert.True(IsInside(afterFavorites, window.PeopleList),
                $"Expected Tab from FavoritesList to enter PeopleList, got {afterFavorites}.");
            Assert.False(IsInside(afterFavorites, window.ArchivedPeopleSection));

            var currentFocus = afterFavorites;
            for (var step = 0; step < 10 && IsInside(currentFocus, window.PeopleList); step++)
                currentFocus = StepFocus(currentFocus, FocusNavigationDirection.Next);
            Assert.Same(headerToggle, currentFocus);

            var afterCollapsedDisclosure = StepFocus(headerToggle, FocusNavigationDirection.Next);
            Assert.False(IsInside(afterCollapsedDisclosure, window.BrowsingPanel),
                $"Expected Tab from collapsed Archived disclosure header to leave BrowsingPanel, got {afterCollapsedDisclosure}.");

            // Tab from an active TreeViewItem inside the reporting tree also moves directly to Archived people header.
            var rootTreeItem = Assert.IsAssignableFrom<TreeViewItem>(
                window.PeopleList.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Same(headerToggle, StepFocus(rootTreeItem, FocusNavigationDirection.Next));

            // Reverse Tab from Archived people header returns into the reporting tree, then Favorites.
            var previousFromHeader = StepFocus(headerToggle, FocusNavigationDirection.Previous);
            Assert.True(IsInside(previousFromHeader, window.PeopleList),
                $"Expected Shift+Tab from Archived disclosure header to return to PeopleList, got {previousFromHeader}.");
            var previousFromTree = StepFocus(window.PeopleList, FocusNavigationDirection.Previous);
            Assert.True(IsInside(previousFromTree, window.FavoritesList),
                $"Expected Shift+Tab from PeopleList to return to FavoritesList, got {previousFromTree}.");

            // Expanded disclosure: Tab walks Favorites -> reporting tree -> Archived header -> Archived list items -> out of BrowsingPanel.
            GetExpandCollapsePattern(window.ArchivedPeopleDisclosure).Expand();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleDisclosure.IsExpanded &&
                window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem);
            WpfTestHost.Layout(window, 1100, 900);

            var expandedAfterFavorites = StepFocus(favoriteRow, FocusNavigationDirection.Next);
            Assert.True(IsInside(expandedAfterFavorites, window.PeopleList),
                $"Expected Tab from FavoritesList with expanded disclosure to enter PeopleList, got {expandedAfterFavorites}.");

            currentFocus = expandedAfterFavorites;
            for (var step = 0; step < 10 && IsInside(currentFocus, window.PeopleList); step++)
                currentFocus = StepFocus(currentFocus, FocusNavigationDirection.Next);
            Assert.Same(headerToggle, currentFocus);

            var archivedRowFocus = StepFocus(headerToggle, FocusNavigationDirection.Next);
            Assert.True(IsInside(archivedRowFocus, window.ArchivedPeopleList),
                $"Expected Tab from expanded Archived disclosure header to enter ArchivedPeopleList, got {archivedRowFocus}.");

            var afterExpandedDisclosure = StepFocus(archivedRowFocus, FocusNavigationDirection.Next);
            Assert.False(IsInside(afterExpandedDisclosure, window.BrowsingPanel),
                $"Expected Tab from ArchivedPeopleList to leave BrowsingPanel, got {afterExpandedDisclosure}.");

            // Reverse Tab walks Archived list -> Archived header -> reporting tree.
            Assert.Same(headerToggle, StepFocus(archivedRowFocus, FocusNavigationDirection.Previous));
            var backToTree = StepFocus(headerToggle, FocusNavigationDirection.Previous);
            Assert.True(IsInside(backToTree, window.PeopleList),
                $"Expected Shift+Tab from expanded Archived disclosure header to return to PeopleList, got {backToTree}.");

            // With no Favorites, Tab from SearchQuery enters PeopleList before Archived people.
            Assert.True(model.EditFavorite("blair@example.com", false));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.FavoritesList.Items.Count == 0);
            WpfTestHost.Layout(window, 1100, 900);

            var withoutFavorites = StepFocus(window.SearchQuery, FocusNavigationDirection.Next);
            Assert.True(IsInside(withoutFavorites, window.PeopleList),
                $"Expected Tab from SearchQuery without Favorites to enter PeopleList before ArchivedPeopleSection, got {withoutFavorites}.");
            Assert.Same(headerToggle, StepFocus(withoutFavorites, FocusNavigationDirection.Next));
            WpfTestHost.AssertInvisible(window);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    private static IExpandCollapseProvider GetExpandCollapsePattern(Expander disclosure) =>
        Assert.IsAssignableFrom<IExpandCollapseProvider>(
            Assert.IsAssignableFrom<AutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(disclosure))
                .GetPattern(PatternInterface.ExpandCollapse));

    private sealed class HeadlessPresentationSource : PresentationSource, IDisposable
    {
        private Visual? rootVisual;
        private bool disposed;

        public HeadlessPresentationSource(Visual root)
        {
            AddSource();
            RootVisual = root;
        }

        public override Visual RootVisual
        {
            get => rootVisual!;
            set
            {
                var previous = rootVisual;
                rootVisual = value;
                RootChanged(previous, value);
            }
        }

        public override bool IsDisposed => disposed;

        protected override CompositionTarget GetCompositionTargetCore() => null!;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (rootVisual is not null)
                RootVisual = null!;
            RemoveSource();
        }
    }

    private sealed record BrowsingGeometry(
        double BrowsingHeight,
        double PeopleHeight,
        double ArchivedMaxHeight,
        double ArchivedHeight,
        Rect PeopleBounds,
        Rect ArchivedSectionBounds,
        Rect ArchivedListBounds);

    private static void SeedLargeWorkspace(string folder, int activeReports, int archivedPeople)
    {
        var people = new JsonArray
        {
            new JsonObject
            {
                ["email"] = "lead@example.com",
                ["displayName"] = "Lead Manager",
                ["managerEmail"] = null
            }
        };
        for (var i = 1; i <= activeReports; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"active{i:D2}@example.com",
                ["displayName"] = $"Active Member {i:D2}",
                ["managerEmail"] = "lead@example.com"
            });
        }
        for (var i = 1; i <= archivedPeople; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"archived{i:D2}@example.com",
                ["displayName"] = $"Archived Member {i:D2}",
                ["managerEmail"] = null,
                ["archived"] = true
            });
        }
        var payload = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["batchId"] = "39000000-0000-4000-8000-000000000295",
            ["observedAt"] = "2026-12-15T12:00:00Z",
            ["people"] = people
        };
        WpfTestHost.SeedWorkspace(folder, payload.ToJsonString());
    }

    private static async Task<BrowsingGeometry> MeasureBrowsingGeometryAsync(
        MainWindow window, WorkspaceViewModel model, double width, double height)
    {
        WpfTestHost.Layout(window, width, height);
        if (window.OpenPeopleButton.Visibility == Visibility.Visible && !model.PeopleNavigation.OverlayOpen)
        {
            WpfTestHost.Click(window.OpenPeopleButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.PeopleNavigation.OverlayOpen && window.PeoplePanel.Visibility == Visibility.Visible);
            WpfTestHost.Layout(window, width, height);
        }
        return new BrowsingGeometry(
            window.BrowsingPanel.ActualHeight,
            window.PeopleList.ActualHeight,
            window.ArchivedPeopleList.MaxHeight,
            window.ArchivedPeopleList.ActualHeight,
            WpfTestHost.BoundsIn(window.BrowsingPanel, window.PeopleList),
            WpfTestHost.BoundsIn(window.BrowsingPanel, window.ArchivedPeopleSection),
            WpfTestHost.BoundsIn(window.BrowsingPanel, window.ArchivedPeopleList));
    }

    private static void AssertBrowsingGeometry(
        MainWindow window,
        BrowsingGeometry geometry,
        bool expectCeiling,
        double minPeopleHeight,
        double minArchivedHeight)
    {
        Assert.True(geometry.BrowsingHeight > 0);
        Assert.InRange(geometry.ArchivedMaxHeight, 0, 220);
        if (expectCeiling)
        {
            Assert.Equal(220, geometry.ArchivedMaxHeight);
            Assert.InRange(geometry.ArchivedHeight, minArchivedHeight, 220.5);
        }
        else
        {
            Assert.True(geometry.ArchivedMaxHeight < 220,
                $"Expected dynamic cap below 220 DIP, got {geometry.ArchivedMaxHeight}.");
            Assert.True(geometry.ArchivedHeight <= geometry.ArchivedMaxHeight + 0.5,
                $"Expected ArchivedPeopleList ActualHeight ({geometry.ArchivedHeight}) <= MaxHeight ({geometry.ArchivedMaxHeight}).");
            Assert.True(geometry.ArchivedHeight >= minArchivedHeight,
                $"Expected ArchivedPeopleList ActualHeight ({geometry.ArchivedHeight}) >= {minArchivedHeight}.");
        }

        Assert.True(geometry.PeopleHeight >= minPeopleHeight,
            $"Expected PeopleList ActualHeight ({geometry.PeopleHeight}) >= {minPeopleHeight} (archived cap={geometry.ArchivedMaxHeight}, browsing={geometry.BrowsingHeight}).");
        Assert.True(geometry.PeopleHeight > geometry.ArchivedHeight,
            $"Expected PeopleList ({geometry.PeopleHeight}) taller than ArchivedPeopleList ({geometry.ArchivedHeight}).");

        // Non-overlap and exact containment within BrowsingPanel.
        Assert.True(geometry.PeopleBounds.Top >= -0.5);
        Assert.True(geometry.ArchivedSectionBounds.Top >= geometry.PeopleBounds.Bottom - 0.5,
            $"ArchivedPeopleSection ({geometry.ArchivedSectionBounds.Top}) overlaps PeopleList ({geometry.PeopleBounds.Bottom}).");
        Assert.True(geometry.ArchivedListBounds.Bottom <= geometry.ArchivedSectionBounds.Bottom + 0.5,
            $"ArchivedPeopleList ({geometry.ArchivedListBounds.Bottom}) overflows ArchivedPeopleSection ({geometry.ArchivedSectionBounds.Bottom}).");
        Assert.True(geometry.ArchivedSectionBounds.Bottom <= geometry.BrowsingHeight + 0.5,
            $"ArchivedPeopleSection ({geometry.ArchivedSectionBounds.Bottom}) overflows BrowsingPanel ({geometry.BrowsingHeight}).");

        // Both PeopleList and ArchivedPeopleList scroll cleanly within their bounds.
        var archivedScroll = Assert.IsType<ScrollViewer>(
            WpfTestHost.VisualDescendants(window.ArchivedPeopleList).OfType<ScrollViewer>().First());
        Assert.True(archivedScroll.ViewportHeight > 0);
        Assert.True(archivedScroll.ScrollableHeight > 0,
            $"Expected ArchivedPeopleList to scroll within cap ({geometry.ArchivedMaxHeight}), got ScrollableHeight={archivedScroll.ScrollableHeight}.");

        var peopleScroll = Assert.IsType<ScrollViewer>(
            WpfTestHost.VisualDescendants(window.PeopleList).OfType<ScrollViewer>().First());
        Assert.True(peopleScroll.ViewportHeight > 0);
    }
}
