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

            // Quiet secondary disclosure style, tooltip, help text, and Favorites-matching list styling.
            Assert.Same(window.FindResource("ReadingDisclosure"), window.ArchivedPeopleDisclosure.Style);
            Assert.Equal("ArchivedPeopleDisclosure", AutomationProperties.GetAutomationId(window.ArchivedPeopleDisclosure));
            Assert.Equal(ExpectedHelpText, AutomationProperties.GetHelpText(window.ArchivedPeopleDisclosure));
            Assert.Equal(ExpectedHelpText, window.ArchivedPeopleDisclosure.ToolTip);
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

            // Accessibility: ExpandCollapsePattern + keyboard-focusable header ToggleButton with HelpText.
            WpfTestHost.Layout(window);
            var disclosurePeer = Assert.IsAssignableFrom<AutomationPeer>(
                UIElementAutomationPeer.CreatePeerForElement(window.ArchivedPeopleDisclosure));
            var expandCollapse = Assert.IsAssignableFrom<IExpandCollapseProvider>(
                disclosurePeer.GetPattern(PatternInterface.ExpandCollapse));
            Assert.Equal(ExpandCollapseState.Collapsed, expandCollapse.ExpandCollapseState);
            Assert.Equal(ExpectedHelpText, disclosurePeer.GetHelpText());

            var headerToggle = Assert.Single(WpfTestHost.VisualDescendants(window.ArchivedPeopleDisclosure).OfType<ToggleButton>());
            var togglePeer = Assert.IsAssignableFrom<AutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(headerToggle));
            Assert.True(headerToggle.Focusable && KeyboardNavigation.GetIsTabStop(headerToggle));
            Assert.Equal("Archived people (1)", togglePeer.GetName());
            Assert.Equal(ExpectedHelpText, togglePeer.GetHelpText());
            FocusManager.SetFocusedElement(window, headerToggle);
            Assert.Same(headerToggle, FocusManager.GetFocusedElement(window));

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

            var expandCollapse = Assert.IsAssignableFrom<IExpandCollapseProvider>(
                UIElementAutomationPeer.CreatePeerForElement(window.ArchivedPeopleDisclosure)!.GetPattern(PatternInterface.ExpandCollapse));
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);

            WpfTestHost.Click(window.PersonBackButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "zara@example.com" &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                FocusManager.GetFocusedElement(window) is ListBoxItem backItem &&
                AutomationProperties.GetAutomationId(backItem) == "zara@example.com");
            Assert.True(model.GetRelationships("zara@example.com")!.Person.Archived);
            Assert.Equal("zara@example.com", Assert.IsType<PersonProfile>(window.ArchivedPeopleList.SelectedItem).Email);

            WpfTestHost.Click(window.PersonBackButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "alex@example.com");
            expandCollapse.Collapse();
            await WpfTestHost.WaitUntilAsync(window, () => !window.ArchivedPeopleDisclosure.IsExpanded);

            WpfTestHost.Click(window.PersonForwardButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "zara@example.com" &&
                window.ArchivedPeopleDisclosure.IsExpanded &&
                FocusManager.GetFocusedElement(window) is ListBoxItem forwardItem &&
                AutomationProperties.GetAutomationId(forwardItem) == "zara@example.com");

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
    public Task Manual_archival_favorites_manager_links_and_search_clear_preserve_disclosure_state() => sta.RunAsync(async () =>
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

            // Collapsed state: Favorites click on an archived Favorite opens profile without expanding disclosure.
            SelectFavorite(window, "former@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "former@example.com");
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            // Collapsed state: Manager-link click to archived manager opens profile without expanding disclosure.
            Assert.True(window.Manager.IsEnabled);
            WpfTestHost.Click(window.Manager);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "boss@example.com");
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);

            // Collapsed state: manual archival of currently viewed active Person keeps disclosure collapsed.
            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "casey@example.com");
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

            // Open disclosure: Favorites click, Manager-link click, and manual archival stay open and sync selection.
            var expandCollapse = Assert.IsAssignableFrom<IExpandCollapseProvider>(
                UIElementAutomationPeer.CreatePeerForElement(window.ArchivedPeopleDisclosure)!.GetPattern(PatternInterface.ExpandCollapse));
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
            var expandCollapse = Assert.IsAssignableFrom<IExpandCollapseProvider>(
                UIElementAutomationPeer.CreatePeerForElement(window.ArchivedPeopleDisclosure)!.GetPattern(PatternInterface.ExpandCollapse));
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
}
