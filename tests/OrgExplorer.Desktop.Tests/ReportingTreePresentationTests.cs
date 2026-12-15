using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class ReportingTreePresentationTests(WpfStaFixture sta)
{
    [Fact]
    public Task Adaptive_tree_growth_expands_on_disclosure_skips_redundant_timers_and_never_persists_temporary_fit() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("tree-growth");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new object[]
        {
            new { email = "manager00@example.com", displayName = "Manager 00", managerEmail = (string?)null },
            new { email = "manager01@example.com", displayName = "Manager 01", managerEmail = (string?)"manager00@example.com" },
            new { email = "person00@example.com", displayName = "Alexandra Subramanian (PARTNER SERVICES LIMITED)", managerEmail = (string?)"manager01@example.com" },
            new { email = "leaf@example.com", displayName = "ZZZ Leaf", managerEmail = (string?)null }
        };
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.NewGuid(),
            observedAt = "2026-12-12T00:00:00Z",
            people
        }));
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        Assert.True(new WorkspaceSettings(prefsPath).SetPaneProportions(folder, new(25, 35)));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var root = (FrameworkElement)window.Content;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(1.25, 1.25));
            WpfTestHost.Layout(window, 1074, 1045);
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, 1074, 1045);

            var preferred = (window.ExplorerPanel.ActualWidth - 8) * 0.25;
            Assert.True(Math.Abs(window.ExplorerPanel.ColumnDefinitions[0].ActualWidth - preferred) <= 1);

            // Expanding Manager 00 -> Manager 01 exposes long report and schedules controlled tree-sizing timer.
            var manager00 = (TreeViewItem)window.PeopleList.ItemContainerGenerator.ContainerFromIndex(0);
            manager00.ApplyTemplate();
            var timersBeforeExpand = host.TreeSizingClock.CreatedTimers;
            var toggle0 = (IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(
                (ToggleButton)manager00.Template.FindName("Expander", manager00))!.GetPattern(PatternInterface.Toggle)!;
            if (manager00.IsExpanded) toggle0.Toggle();
            toggle0.Toggle();
            WpfTestHost.Layout(window, 1074, 1045);
            Assert.True(manager00.IsExpanded);

            var manager01 = (TreeViewItem)manager00.ItemContainerGenerator.ContainerFromIndex(0);
            manager01.ApplyTemplate();
            manager01.IsSelected = true;
            WpfTestHost.Layout(window, 1074, 1045);
            var toggle1 = (IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(
                (ToggleButton)manager01.Template.FindName("Expander", manager01))!.GetPattern(PatternInterface.Toggle)!;
            if (!manager01.IsExpanded) toggle1.Toggle();
            WpfTestHost.Layout(window, 1074, 1045);
            await WpfTestHost.SettleAsync();
            Assert.True(host.TreeSizingClock.CreatedTimers > timersBeforeExpand);

            host.TreeSizingClock.Advance(TimeSpan.FromMilliseconds(150));
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, 1074, 1045);

            var grownWidth = window.ExplorerPanel.ColumnDefinitions[0].ActualWidth;
            Assert.True(grownWidth > preferred + 1, $"Expected tree pane growth beyond {preferred}, actual {grownWidth}.");
            Assert.Equal(25, new WorkspaceSettings(prefsPath).GetPaneProportions(folder)?.PeoplePercent);

            // Selecting an already-exposed leaf or already-expanded Manager schedules ZERO redundant tree-sizing timers.
            var timersBeforeUnchanged = host.TreeSizingClock.CreatedTimers;
            var leafNode = WpfTestHost.FindTreeNode(WpfTestHost.ModelOf(window).ReportingRoots, "leaf@example.com");
            var leafRow = (TreeViewItem)window.PeopleList.ItemContainerGenerator.ContainerFromItem(leafNode);
            leafRow.IsSelected = true;
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, 1074, 1045);
            Assert.Equal("leaf@example.com", window.Email.Text);
            Assert.Equal(timersBeforeUnchanged, host.TreeSizingClock.CreatedTimers);

            manager01.IsSelected = true;
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, 1074, 1045);
            Assert.Equal("manager01@example.com", window.Email.Text);
            Assert.Equal(timersBeforeUnchanged, host.TreeSizingClock.CreatedTimers);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(true, 1920)]
    [InlineData(false, 1920)]
    [InlineData(false, 1100)]
    public Task Reopened_people_width_honors_manual_preference_grants_bounded_content_fit_and_preserves_archived_favorite(
        bool shortenRoot, double layoutWidth) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reopen-width");
        var path = Path.Combine(host.Root, "workspace");
        var longHeading = shortenRoot
            ? "Short root"
            : "Alexandra Reference with a deliberately long Directory name for accessible Person reading";
        WpfTestHost.SeedWorkspace(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.NewGuid(),
            observedAt = "2026-11-01T17:00:00Z",
            people = new object[]
            {
                new { email = "alex@example.com", displayName = "Alex Example", managerEmail = (string?)null },
                new { email = "avery@example.com", displayName = "Avery Example", managerEmail = (string?)"alex@example.com", isFavorite = true, archived = true },
                new { email = "v-longread@example.com", displayName = longHeading, managerEmail = (string?)null },
                new { email = "depth00@example.com", displayName = "Depth Root", managerEmail = (string?)null },
                new { email = "depth01@example.com", displayName = new string('W', 120), managerEmail = (string?)"depth00@example.com" }
            }
        }), seed =>
        {
            Assert.NotNull(seed.CreatePersonNote("avery@example.com", "Individual context", "# Orchid\nPrivate Person writing"));
            var sync = Path.Combine(host.Root, "sync");
            Directory.CreateDirectory(sync);
            Assert.True(seed.ConfigureSynchronizationFolder(sync));
            Assert.True(seed.SyncNow());
        });

        const double savedPercent = 26.549145299145298;
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        var prefs = new WorkspaceSettings(prefsPath);
        using (var prefFlow = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(prefs.OpenWorkspace(prefFlow, path));
            Assert.True(prefs.SetPaneProportions(path, new(savedPercent, 35)));
            Assert.True(prefs.SetLastView(path, new("avery@example.com")));
        }
        var originalBytes = WorkspaceFixtures.Bytes(path);

        var window = host.CreateWindow(chooseFolder: _ => path);
        try
        {
            var model = WpfTestHost.ModelOf(window);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(window, () => model.IsWorkspaceCurrent && window.WorkflowActivity.Text == "Ready");
            WpfTestHost.Layout(window, layoutWidth, 1009);
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, layoutWidth, 1009);

            var usable = window.ExplorerPanel.ActualWidth - 8;
            var initialPercent = 100 * window.ExplorerPanel.ColumnDefinitions[0].ActualWidth / usable;
            Assert.True(Math.Abs(initialPercent - savedPercent) <= 0.05);

            var longRoot = model.ReportingRoots.Single(r => r.Person.Email == "v-longread@example.com");
            var longRootItem = (TreeViewItem)window.PeopleList.ItemContainerGenerator.ContainerFromItem(longRoot);
            Assert.Contains(longHeading, UIElementAutomationPeer.CreatePeerForElement(longRootItem)!.GetName(), StringComparison.Ordinal);

            var deepRoot = model.ReportingRoots.Single(r => r.Person.Email == "depth00@example.com");
            var deepRow = Assert.IsAssignableFrom<TreeViewItem>(window.PeopleList.ItemContainerGenerator.ContainerFromItem(deepRoot));
            Assert.False(deepRow.IsExpanded);

            host.TreeSizingClock.Advance(TimeSpan.FromMilliseconds(150));
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, layoutWidth, 1009);

            var actualWidth = window.ExplorerPanel.ColumnDefinitions[0].ActualWidth;
            var ceiling = Math.Min(usable / 2, usable - 420);
            var preferredWidth = usable * savedPercent / 100;
            if (shortenRoot)
                Assert.True(Math.Abs(actualWidth - preferredWidth) < 1);
            else
                Assert.True(actualWidth > preferredWidth + 1 && actualWidth <= ceiling + 1,
                    $"Expected bounded growth between {preferredWidth} and {ceiling}, got {actualWidth}.");

            Assert.Equal(0, WpfTestHost.VisualDescendants(window.PeopleList).OfType<ScrollViewer>().First().ScrollableWidth);
            Assert.Equal(new PaneProportions(savedPercent, 35), new WorkspaceSettings(prefsPath).GetPaneProportions(path));

            Assert.True(model.NavigatePerson("avery@example.com"));
            await WpfTestHost.SettleAsync();
            Assert.Equal("avery@example.com", model.PeopleNavigation.SelectedEmail);
            WpfTestHost.AssertWorkspaceBytesUnchanged(path, originalBytes);

            // Constrained reporting names ellipsize within the tree viewport without horizontal scrolling
            // and retain full accessible/tooltip identity in both wide and compact layouts (CompiledXaml.cs:4978-4996).
            foreach (var compact in new[] { false, true })
            {
                WpfTestHost.Layout(window, compact ? 700 : 1100, 900);
                if (compact && window.PeoplePanel.Visibility != Visibility.Visible)
                    WpfTestHost.Click(window.OpenPeopleButton);
                WpfTestHost.Layout(window, compact ? 700 : 1100, 900);

                var treeScroll = WpfTestHost.VisualDescendants(window.PeopleList).OfType<ScrollViewer>().First();
                var scrollPeer = Assert.IsAssignableFrom<IScrollProvider>(
                    UIElementAutomationPeer.CreatePeerForElement(treeScroll)!.GetPattern(PatternInterface.Scroll));
                var header = (FrameworkElement)longRootItem.Template.FindName("PART_Header", longRootItem);
                var nameBlock = WpfTestHost.VisualDescendants(header).OfType<TextBlock>().Single();
                var fullName = UIElementAutomationPeer.CreatePeerForElement(longRootItem)!.GetName();
                var nameBounds = nameBlock.TransformToAncestor(window.PeopleList)
                    .TransformBounds(new Rect(nameBlock.RenderSize));

                Assert.False(scrollPeer.HorizontallyScrollable);
                Assert.Equal(0, treeScroll.ScrollableWidth);
                Assert.Equal(0, treeScroll.HorizontalOffset);
                Assert.Equal(longRoot.Person.Heading, nameBlock.Text);
                Assert.Equal(TextTrimming.CharacterEllipsis, nameBlock.TextTrimming);
                Assert.True(nameBlock.ActualWidth > 0 && nameBounds.Left >= 0 &&
                    nameBounds.Right <= treeScroll.ViewportWidth + 1,
                    $"Reporting name overflowed viewport (compact={compact}): bounds={nameBounds}, viewport={treeScroll.ViewportWidth}.");
                Assert.Contains(longRoot.Person.Heading, fullName, StringComparison.Ordinal);
                Assert.NotNull(longRoot.Person.DirectoryName);
                Assert.Contains(longRoot.Person.DirectoryName!, fullName, StringComparison.Ordinal);
                Assert.Contains(longRoot.Person.Email, fullName, StringComparison.Ordinal);
                Assert.Equal(fullName, longRootItem.ToolTip);
            }
            WpfTestHost.Layout(window, layoutWidth, 1009);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        Assert.Equal(new PaneProportions(savedPercent, 35), new WorkspaceSettings(prefsPath).GetPaneProportions(path));
    });

    [Fact]
    public Task Live_preferred_name_refresh_preserves_manual_divider_pause_and_reporting_structure_shows_category_counts() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("tree-live-refresh");
        var path = Path.Combine(host.Root, "workspace");
        var sync = Path.Combine(host.Root, "sync");
        Directory.CreateDirectory(sync);
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000224",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"morgan@example.com","displayName":"Morgan Directory","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Directory","preferredName":"Ave Preferred","managerEmail":"morgan@example.com"},
             {"email":"v-one@example.com","displayName":"Vendor One","managerEmail":"morgan@example.com"},
             {"email":"v-two@example.com","displayName":"Vendor Two","managerEmail":"avery@example.com"}]}
            """, seed =>
        {
            Assert.NotNull(seed.CreatePersonNote("avery@example.com", "Individual context", "# Original writing"));
            Assert.True(seed.ConfigureSynchronizationFolder(sync));
            Assert.True(seed.SyncNow());
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);

            // Reporting structure descendant counts (3 total: 1 employee, 2 vendors on Morgan; ReportsSection visible in compact, hidden in wide browsing).
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            WpfTestHost.Layout(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.ReportingStructureSlot.Visibility);
            Assert.Contains("3 total", window.ReportingStructureValue.Text, StringComparison.Ordinal);
            Assert.Contains("1 employee", window.ReportingStructureValue.Text, StringComparison.Ordinal);
            Assert.Contains("2 vendors", window.ReportingStructureValue.Text, StringComparison.Ordinal);
            Assert.Equal(Visibility.Collapsed, window.ReportsSection.Visibility);
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.ReportsSection.Visibility);
            WpfTestHost.Layout(window, 1100, 900);

            WpfTestHost.SelectTreePerson(window, "v-two@example.com");
            Assert.Equal(Visibility.Collapsed, window.ReportingStructureSlot.Visibility);
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal(Visibility.Collapsed, window.ReportsSection.Visibility);
            WpfTestHost.Layout(window, 1100, 900);

            // Live preferred-name edit -> growth -> manual divider nudge -> peer refresh preserves manual width & note Read.
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Layout(window, 1100, 900);
            var liveName = "Live tree " + new string('W', 180);
            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = liveName;
            WpfTestHost.Click(window.SavePreferredNameButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ProfileHeading.Text == liveName + " (Avery Directory)" &&
                window.PreferredNameEditorPanel.Visibility == Visibility.Collapsed);
            await WpfTestHost.SettleAsync();
            host.TreeSizingClock.Advance(TimeSpan.FromMilliseconds(150));
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, 1100, 900);

            var beforeManual = window.ExplorerPanel.ColumnDefinitions[0].ActualWidth;
            WpfTestHost.RaiseKey(window, window.PeopleDivider, Key.Left);
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, 1100, 900);
            var manualWidth = window.ExplorerPanel.ColumnDefinitions[0].ActualWidth;
            Assert.True(Math.Abs(manualWidth - (beforeManual - 10)) <= 1);

            Assert.True(model.SyncNow());
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(peer.OpenWorkspace(Path.Combine(host.Root, "peer")));
                Assert.True(peer.ConfigureSynchronizationFolder(sync, joinExistingWorkspace: true));
                Assert.True(peer.SyncNow());
                Assert.True(peer.EditPreferredName("avery@example.com", "Refreshed " + liveName));
                Assert.True(peer.SyncNow());
            }
            Assert.True(model.SyncNow());
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ProfileHeading.Text == "Refreshed " + liveName + " (Avery Directory)");
            host.TreeSizingClock.Advance(TimeSpan.FromSeconds(2.1));
            await WpfTestHost.SettleAsync();
            WpfTestHost.Layout(window, 1100, 900);

            Assert.True(Math.Abs(window.ExplorerPanel.ColumnDefinitions[0].ActualWidth - manualWidth) <= 1);
            var readingText = new TextRange(
                window.PersonNotes.Reading.Document.ContentStart,
                window.PersonNotes.Reading.Document.ContentEnd).Text;
            Assert.Contains("Original writing", readingText, StringComparison.Ordinal);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Settings_sync_now_adopts_incoming_selected_person_note_edits_in_read_mode_and_persists_both_revisions() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("incoming-note-sync");
        var path = Path.Combine(host.Root, "workspace");
        var syncFolder = Path.Combine(host.Root, "sync");
        Directory.CreateDirectory(syncFolder);
        Guid noteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000115",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
            """, seed =>
        {
            noteId = seed.CreatePersonNote("owner@example.com", "Exact note", "# Original writing")!.Id;
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
        });

        using var peer = ApplicationWorkflow.CreateFileBacked();
        Assert.True(peer.OpenWorkspace(Path.Combine(host.Root, "peer")));
        Assert.True(peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true));
        Assert.True(peer.SyncNow());

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            if (window.SettingsPanel.Visibility == Visibility.Visible)
                WpfTestHost.Click(window.OpenSettingsButton);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "owner@example.com");
            Assert.Equal(noteId, model.PersonNotesView.SelectedNote?.Id);
            Assert.False(model.PersonNotesView.IsEditing);
            Assert.Same(window.PersonNotes.ReadTab, window.PersonNotes.Views.SelectedItem);

            var priorRevision = model.Synchronization.LocalRevision;

            async Task SyncIncomingAndVerifyAsync(string preferredName, string markdown, string expectedReadingSubstring, Guid? previousRevision)
            {
                Assert.True(peer.EditPreferredName("owner@example.com", preferredName));
                Assert.True(peer.EditPersonNote(noteId, "Exact note", markdown));
                Assert.True(peer.SyncNow());
                var incomingRevision = peer.Synchronization.LocalRevision;
                Assert.NotEqual(previousRevision, incomingRevision);

                if (window.SettingsPanel.Visibility != Visibility.Visible)
                    WpfTestHost.Click(window.OpenSettingsButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.SettingsPanel.Visibility == Visibility.Visible && window.SyncNowButton.IsEnabled);

                WpfTestHost.Click(window.SyncNowButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    !model.IsSynchronizing &&
                    !model.Synchronization.HasUnpublishedChanges &&
                    model.Synchronization.PublishedRevision == model.Synchronization.LocalRevision &&
                    window.SyncNowButton.IsEnabled);

                WpfTestHost.Click(window.OpenSettingsButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.ProfileHeading.Text == $"{preferredName} (Owner)" &&
                    new TextRange(window.PersonNotes.Reading.Document.ContentStart,
                        window.PersonNotes.Reading.Document.ContentEnd).Text
                        .Contains(expectedReadingSubstring, StringComparison.Ordinal));

                Assert.Equal("owner@example.com", model.PeopleNavigation.SelectedEmail);
                Assert.Equal(noteId, model.PersonNotesView.SelectedNote?.Id);
                Assert.False(model.PersonNotesView.IsEditing);
                Assert.Same(window.PersonNotes.ReadTab, window.PersonNotes.Views.SelectedItem);

                using var independent = ApplicationWorkflow.CreateFileBacked();
                Assert.True(independent.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal(incomingRevision, independent.Synchronization.LocalRevision);
                Assert.Equal(incomingRevision, independent.Synchronization.PublishedRevision);
                Assert.False(independent.Synchronization.HasUnpublishedChanges);
                Assert.Equal(preferredName, independent.GetRelationships("owner@example.com")?.Person.PreferredName);
                Assert.Equal(markdown, independent.BeginNoteDraft(NoteScope.Person, "owner@example.com", noteId)?.Markdown);
            }

            await SyncIncomingAndVerifyAsync("Incoming owner", "# Incoming exact writing", "Incoming exact writing", priorRevision);
            var firstIncomingRevision = peer.Synchronization.LocalRevision;
            await SyncIncomingAndVerifyAsync("Second incoming owner", "# Second incoming exact writing", "Second incoming exact writing", firstIncomingRevision);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
