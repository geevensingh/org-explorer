using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class MainWindowStructureAndBindingsTests(WpfStaFixture sta)
{
    [Fact]
    public Task MainWindow_BAML_exposes_quiet_chrome_native_icon_accessibility_and_tab_order() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("structure");
        var window = host.CreateWindow();
        try
        {
            var icon = Assert.IsAssignableFrom<BitmapFrame>(window.Icon);
            var decoder = Assert.IsType<IconBitmapDecoder>(icon.Decoder);
            Assert.Equal([16, 20, 24, 32, 40, 48, 64, 96, 128, 256],
                decoder.Frames.Select(frame => frame.PixelWidth).Order().ToArray());

            Assert.Equal("Org explorer", window.Title);
            Assert.Null(window.FindName("WorkspaceName"));
            Assert.Null(window.FindName("ProfileDivider"));
            Assert.Null(window.FindName("ProfileDetails"));
            Assert.Null(window.FindName("ClosePeopleButton"));
            foreach (var removed in new[]
            {
                "UpdateSummary", "ViewPreferenceStatus", "PanePreferenceStatus", "NoticeRecoveryButton",
                "ShowArchivedPeople", "ArchivedPeoplePanel", "ArchivedPeopleCount"
            })
                Assert.Null(window.FindName(removed));

            foreach (var control in new FrameworkElement[] { window.WorkspaceControls, window.WorkspacePath, window.OpenImportButton })
                Assert.True(WpfTestHost.ContainsLogical(window.SettingsPanel, control),
                    $"{control.Name} must reside in SettingsPanel.");

            Assert.True(window.WorkspacePath.Focusable);
            Assert.NotNull(window.WorkspacePath.ContextMenu);
            Assert.True(KeyboardNavigation.GetIsTabStop(window.WorkspacePath));
            Assert.Empty(WpfTestHost.LogicalDescendants(window.SettingsPanel).OfType<TextBox>());

            var folderActions = WpfTestHost.LogicalDescendants(window.SettingsPanel).OfType<Button>()
                .Where(button => AutomationProperties.GetAutomationId(button) is "ChooseWorkspace" or "OpenWorkspace")
                .ToArray();
            Assert.Single(folderActions);
            Assert.Equal("OpenWorkspace", AutomationProperties.GetAutomationId(folderActions[0]));

            var expectedVersion = typeof(MainWindow).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
            Assert.True(window.ApplicationVersion.Focusable);
            Assert.True(KeyboardNavigation.GetIsTabStop(window.ApplicationVersion));
            Assert.True(WpfTestHost.ContainsLogical(window.SettingsPanel, window.ApplicationVersion));
            Assert.False(WpfTestHost.ContainsLogical(window.TechnicalDetails, window.ApplicationVersion));
            Assert.Equal("ApplicationVersion", AutomationProperties.GetAutomationId(window.ApplicationVersion));
            Assert.Equal($"Org explorer {expectedVersion} (Windows x64 / win)", window.ApplicationVersion.Text);

            Assert.True(WpfTestHost.ContainsLogical(window.SettingsPanel, window.UpdateGuidance));
            Assert.False(WpfTestHost.ContainsLogical(window.TechnicalDetails, window.UpdateGuidance));
            Assert.Equal("UpdateGuidance", AutomationProperties.GetAutomationId(window.UpdateGuidance));
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(window.UpdateGuidance));
            Assert.False(window.TechnicalDetails.IsExpanded);

            var chromePeer = Assert.IsAssignableFrom<AutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(window.WorkspaceChrome));
            Assert.False(window.WorkspaceChrome.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(window.WorkspaceChrome));
            Assert.Equal("WorkspaceChrome", chromePeer.GetAutomationId());
            Assert.False(chromePeer.IsKeyboardFocusable());

            foreach (var indicator in new FrameworkElement[] { window.WorkspaceSaveStatus, window.WorkspaceSyncStatus })
            {
                Assert.False(indicator.Focusable);
                Assert.False(KeyboardNavigation.GetIsTabStop(indicator));
                Assert.Equal(20, indicator.Width);
                Assert.Equal(20, indicator.Height);
                Assert.Null(indicator.ToolTip);
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(indicator)));
                var peer = Assert.IsAssignableFrom<AutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(indicator));
                Assert.Equal(AutomationControlType.Text, peer.GetAutomationControlType());
                Assert.Equal("status indicator", peer.GetLocalizedControlType());
                Assert.False(peer.IsKeyboardFocusable());
                Assert.Null(peer.GetPattern(PatternInterface.Invoke));
            }
            Assert.Equal("Blank", AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus));

            foreach (var (arrow, accessibleName) in new[]
                { (window.PersonBackButton, "Back"), (window.PersonForwardButton, "Forward") })
            {
                Assert.True(arrow.Focusable);
                Assert.False(arrow.IsEnabled);
                Assert.Equal(Visibility.Visible, arrow.Visibility);
                Assert.True(KeyboardNavigation.GetIsTabStop(arrow));
                Assert.Equal(accessibleName, AutomationProperties.GetName(arrow));
                Assert.NotNull(UIElementAutomationPeer.CreatePeerForElement(arrow)?.GetPattern(PatternInterface.Invoke));
                Assert.False(WpfTestHost.ContainsLogical(window.ExplorerPanel, arrow));
            }

            Assert.False(WpfTestHost.ContainsLogical(window.ExplorerPanel, window.SearchQuery));
            Assert.Equal("People", AutomationProperties.GetName(window.OpenPeopleButton));
            Assert.True(window.OpenPeopleButton.Focusable);
            Assert.True(window.ClearSearchButton.Focusable);
            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(window.ClearSearchButton)));

            Assert.Null(window.PeoplePanel.Header);
            Assert.Equal("PeopleNavigation", AutomationProperties.GetAutomationId(window.PeoplePanel));
            Assert.Equal("People", AutomationProperties.GetName(window.PeoplePanel));
            Assert.Equal("People", UIElementAutomationPeer.CreatePeerForElement(window.PeoplePanel)?.GetName());
            Assert.DoesNotContain(WpfTestHost.LogicalDescendants(window.PeoplePanel).OfType<TextBlock>(),
                text => string.Equals(text.Text, "People", StringComparison.Ordinal));
            Assert.NotEqual(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(window.PeoplePanel));

            Assert.True(window.PeopleDivider.Focusable);
            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(window.PeopleDivider)));

            Assert.False(WpfTestHost.ContainsLogical(window.PersonScroll, window.PersonIdentity));
            Assert.True(WpfTestHost.ContainsLogical(window.PersonScroll, window.ProfileSummary));
            Assert.True(WpfTestHost.ContainsLogical(window.PersonScroll, window.NotesPane));

            Assert.Equal(KeyboardNavigationMode.Local, KeyboardNavigation.GetTabNavigation(window.ProfileHeadingRow));
            Assert.Equal(Visibility.Collapsed, window.PersonCategoryBadge.Visibility);
            Assert.True(window.PersonCategoryLabel.Focusable);
            Assert.True(KeyboardNavigation.GetIsTabStop(window.PersonCategoryLabel));
            Assert.True(WpfTestHost.ContainsLogical(window.PersonIdentity, window.PersonCategoryLabel));
            Assert.Equal("", window.PersonCategoryLabel.Text);
            Assert.Equal("", AutomationProperties.GetName(window.PersonCategoryLabel));
            Assert.Contains("classification", AutomationProperties.GetHelpText(window.PersonCategoryLabel), StringComparison.Ordinal);
            Assert.True(KeyboardNavigation.GetTabIndex(window.ProfileHeading) < KeyboardNavigation.GetTabIndex(window.PersonCategoryLabel));
            Assert.True(KeyboardNavigation.GetTabIndex(window.PersonCategoryLabel) < KeyboardNavigation.GetTabIndex(window.EditPreferredNameButton));

            foreach (var surface in new UIElement[]
                { window.WorkspaceSurface, window.WorkspaceStartPanel, window.PeoplePanel, window.ProfileSummary, window.NotesPane, window.OperationalNotice })
                Assert.NotNull(UIElementAutomationPeer.CreatePeerForElement(surface));

            // Notes & History distinct automation identities and collapsed-disclosure invariants (CompiledXaml.cs:519-538).
            var personNotesPeer = UIElementAutomationPeer.CreatePeerForElement(window.PersonNotes)!;
            var personNotesListPeer = UIElementAutomationPeer.CreatePeerForElement(window.PersonNotes.NotesList)!;
            Assert.NotEqual(personNotesPeer.GetAutomationId(), personNotesListPeer.GetAutomationId());

            Assert.False(window.TeamNotes.OtherNotes.IsExpanded);
            Assert.True(WpfTestHost.ContainsLogical(window.TeamNotes.OtherNotes, window.TeamNotes.NotesList));

            Assert.False(window.TeamNotes.CurrentTeamContext.IsExpanded);
            Assert.False(WpfTestHost.ContainsLogical(window.TeamNotes.CurrentTeamContext, window.TeamNotes.InheritedReviewWarnings));

            Assert.False(window.HistoryAccess.IsExpanded);
            foreach (var historyElement in new DependencyObject[]
            {
                window.ProfileTimelineText, window.FieldConfirmationsText, window.ProfileObservationsText,
                window.HistoricalTeamSummary, window.HistoricalTeamReading
            })
                Assert.True(WpfTestHost.ContainsLogical(window.HistoryAccess, historyElement));
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Combined_person_name_displays_raw_directory_copy_primary_initials_and_archival_chrome() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("combined-names");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000220",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"frank@example.com","displayName":"Dave Egbert (of Boston)","preferredName":"Frank","managerEmail":null,"isFavorite":true},
             {"email":"charlie@example.com","displayName":"Alice","preferredName":"Charlie","managerEmail":"frank@example.com","isFavorite":true},
             {"email":"moved@example.com","displayName":"Morgan Moved","managerEmail":"frank@example.com"},
             {"email":"v-long@example.com","displayName":"Alexandra Long-Directory Name (of North Campus Boston)",
              "preferredName":"Alex Preferred With Very Long Combined Heading","managerEmail":"frank@example.com",
              "jobTitle":"Architect","officeBuilding":"North","officeNumber":"402"},
             {"email":"archived@example.com","displayName":"Pat (Old Org) Lee","preferredName":"Patty","managerEmail":null,"archived":true}]}
            """, seed =>
        {
            Assert.True(seed.BeginProfileEdit("frank@example.com"));
            Assert.True(seed.StageProfileTeamName("Platform"));
            Assert.True(seed.SaveProfileEdit());
            Assert.NotNull(seed.CreateTeamNote("frank@example.com", "Team charter", "Shared charter writing"));
            Assert.True(seed.EditPersonManager("moved@example.com", null));
        });

        var copied = "";
        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue(), writeClipboard: text => copied = text);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);

            WpfTestHost.SelectTreePerson(window, "charlie@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "charlie@example.com");
            WpfTestHost.Layout(window);

            Assert.Equal("Charlie (Alice)", window.ProfileHeading.Text);
            Assert.Equal("Alice", window.DirectoryName.Text);
            Assert.Equal("C", window.Photo.Placeholder.Text);
            Assert.Equal("No local photo. Initials: C", AutomationProperties.GetName(window.Photo.Placeholder));
            Assert.Equal("No local photo for Charlie (Alice)", window.Photo.Placeholder.ToolTip);
            Assert.Equal("Frank (Dave Egbert)", window.Manager.Content);

            var teamSegment = WpfTestHost.VisualDescendants(window.TeamNames).OfType<TextBlock>()
                .Single(block => AutomationProperties.GetAutomationId(block) == "TeamNameSegment");
            Assert.Equal("Owned by Frank (Dave Egbert) (frank@example.com)", AutomationProperties.GetHelpText(teamSegment));
            Assert.Contains("Frank (Dave Egbert) (frank@example.com)", window.TeamNotes.ContextAttribution.Text, StringComparison.Ordinal);
            Assert.Contains("Frank (Dave Egbert) (frank@example.com)", window.TeamNotes.InheritedSummary.Text, StringComparison.Ordinal);

            await WpfTestHost.WaitUntilAsync(window, () => window.FavoritesList.Items.Count == 2);
            WpfTestHost.Layout(window);
            var favoriteLabels = Enumerable.Range(0, window.FavoritesList.Items.Count)
                .Select(index => AutomationProperties.GetName(
                    (ListBoxItem)window.FavoritesList.ItemContainerGenerator.ContainerFromIndex(index)))
                .ToArray();
            Assert.Equal(["Charlie (Alice) (charlie@example.com)", "Frank (Dave Egbert) (frank@example.com)"],
                favoriteLabels);

            Assert.Equal("Edit preferred name", AutomationProperties.GetName(window.EditPreferredNameButton));
            WpfTestHost.Click(window.EditPreferredNameButton);
            Assert.Equal("Charlie", window.PreferredName.Text);
            WpfTestHost.Click(window.CancelPreferredNameButton);

            WpfTestHost.Click(window.EditProfileButton);
            Assert.Equal("Label", window.ManagerChoices.DisplayMemberPath);
            var managerLabels = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Select(option => option.Label)
                .ToArray();
            Assert.Contains("Frank (Dave Egbert) (frank@example.com)", managerLabels);
            Assert.Contains("Patty (Pat Lee) (archived@example.com) — Archived", managerLabels);
            WpfTestHost.Click(window.CancelProfileButton);

            // PersonMore shows only Archive for an active Person, never Reactivate.
            Assert.Equal(Visibility.Visible, window.ArchivePersonMenuItem.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ReactivatePersonMenuItem.Visibility);

            // Raw DirectoryName display & copy with parentheses, reporting tree label, and clearing PreferredName.
            WpfTestHost.SelectTreePerson(window, "frank@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "frank@example.com");
            WpfTestHost.Layout(window);
            Assert.Equal("Frank (Dave Egbert)", window.ProfileHeading.Text);
            Assert.Equal("Dave Egbert (of Boston)", window.DirectoryName.Text);
            Assert.Equal("F", window.Photo.Placeholder.Text);
            window.DirectoryName.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });
            Assert.Equal("Dave Egbert (of Boston)", copied);
            Assert.Contains("Charlie (Alice)", window.ReportsList.Items.Cast<PersonProfile>().Select(p => p.Heading));

            var frankContainer = (TreeViewItem)window.PeopleList.ItemContainerGenerator.ContainerFromItem(
                WpfTestHost.FindTreeNode(model.ReportingRoots, "frank@example.com"));
            Assert.Equal("Frank (Dave Egbert) (frank@example.com); Directory name: Dave Egbert (of Boston)",
                AutomationProperties.GetName(frankContainer));

            WpfTestHost.Click(window.EditPreferredNameButton);
            Assert.Equal("Frank", window.PreferredName.Text);
            window.PreferredName.Text = "";
            WpfTestHost.Click(window.SavePreferredNameButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileHeading.Text == "Dave Egbert (of Boston)");
            Assert.Equal("Add preferred name", AutomationProperties.GetName(window.EditPreferredNameButton));

            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = "Frank";
            WpfTestHost.Click(window.SavePreferredNameButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileHeading.Text == "Frank (Dave Egbert)");

            // Archived people bottom disclosure, PersonMore Reactivate-only visibility, and dormant TeamNameEditor hidden.
            Assert.Equal(Visibility.Visible, window.ArchivedPeopleSection.Visibility);
            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Equal("Archived people (1)", window.ArchivedPeopleHeader.Text);
            var disclosurePeer = Assert.IsAssignableFrom<AutomationPeer>(
                UIElementAutomationPeer.CreatePeerForElement(window.ArchivedPeopleDisclosure));
            var expandCollapse = Assert.IsAssignableFrom<IExpandCollapseProvider>(
                disclosurePeer.GetPattern(PatternInterface.ExpandCollapse));
            expandCollapse.Expand();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ArchivedPeopleDisclosure.IsExpanded && window.ArchivedPeopleList.Items.Count == 1);
            var archivedPerson = Assert.IsType<PersonProfile>(window.ArchivedPeopleList.Items[0]);
            Assert.Equal("Patty (Pat Lee)", archivedPerson.Heading);
            window.ArchivedPeopleList.SelectedItem = archivedPerson;
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "archived@example.com");
            Assert.Equal("Patty (Pat Lee)", window.ProfileHeading.Text);
            Assert.Equal("Pat (Old Org) Lee", window.DirectoryName.Text);
            Assert.Equal(Visibility.Collapsed, window.ArchivePersonMenuItem.Visibility);
            Assert.Equal(Visibility.Visible, window.ReactivatePersonMenuItem.Visibility);
            WpfTestHost.Click(window.EditProfileButton);
            Assert.Equal(Visibility.Collapsed, window.TeamNameEditorRow.Visibility);
            WpfTestHost.Click(window.CancelProfileButton);

            // Historical team context combined headings and disabled Manager navigation after Manager clear.
            WpfTestHost.SelectTreePerson(window, "moved@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "moved@example.com");
            Assert.False(window.Manager.IsEnabled);
            Assert.Equal("—", window.Manager.Content);
            var historicalText = new TextRange(
                window.HistoricalTeamReading.Document.ContentStart,
                window.HistoricalTeamReading.Document.ContentEnd).Text;
            Assert.Contains("Former Reporting chain: Frank (Dave Egbert) (frank@example.com)", historicalText, StringComparison.Ordinal);
            Assert.Contains("Owned by Frank (Dave Egbert) (frank@example.com)", historicalText, StringComparison.Ordinal);

            // Search results binding.
            window.SearchQuery.Text = "Alice";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "charlie@example.com"));
            var aliceResult = window.SearchResults.Items.Cast<PersonSearchResult>().Single(r => r.Person.Email == "charlie@example.com");
            Assert.Equal("Charlie (Alice)", aliceResult.Person.Heading);
            Assert.StartsWith("Charlie (Alice) (charlie@example.com) — ", aliceResult.Label, StringComparison.Ordinal);
            window.SearchQuery.Text = "";
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
