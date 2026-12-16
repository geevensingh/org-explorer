using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class SelectionRevealStructuralMovesTests(WpfStaFixture sta)
{
    private static async Task LayoutAndSettleAsync(MainWindow window, double width = 1100, double height = 900)
    {
        WpfTestHost.Layout(window, width, height);
        await WpfTestHost.SettleAsync();
        WpfTestHost.Layout(window, width, height);
        await WpfTestHost.SettleAsync();
    }

    private static ScrollViewer FindScrollViewer(DependencyObject control) =>
        WpfTestHost.VisualDescendants(control).OfType<ScrollViewer>().First();

    private static FrameworkElement ViewportHostOf(FrameworkElement control, ScrollViewer scroll) =>
        scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is FrameworkElement presenter &&
        presenter.ActualHeight > 0
            ? presenter
            : control;

    private static TreeViewItem? TryFindRealizedTreeRow(MainWindow window, string email) =>
        WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
            .FirstOrDefault(item => item.DataContext is ReportingNode node &&
                node.Person.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

    private static bool IsTreeRowVisible(MainWindow window, string email)
    {
        if (TryFindRealizedTreeRow(window, email) is not { ActualHeight: > 0 } row) return false;
        for (DependencyObject? current = row; current is not null && !ReferenceEquals(current, window.PeopleList);
             current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement element && element.Visibility != Visibility.Visible)
                return false;
        }
        return true;
    }

    private static TreeViewItem FindRealizedTreeRow(MainWindow window, string email) =>
        WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
            .Single(item => item.DataContext is ReportingNode node &&
                node.Person.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

    private static Rect HeaderBoundsInViewport(FrameworkElement row, FrameworkElement viewportHost)
    {
        var header = row is TreeViewItem item
            ? (item.Template?.FindName("Row", item) as FrameworkElement
                ?? item.Template?.FindName("PART_Header", item) as FrameworkElement
                ?? row)
            : row;
        var height = ReferenceEquals(header, row) && row is TreeViewItem
            ? Math.Min(28, row.ActualHeight)
            : header.ActualHeight;
        return header.TransformToAncestor(viewportHost)
            .TransformBounds(new Rect(0, 0, Math.Max(1, header.ActualWidth), height));
    }

    private static async Task ActivateSearchAsync(MainWindow window, string query, string expectedEmail)
    {
        window.SearchQuery.Text = query;
        await WpfTestHost.WaitUntilAsync(window, () =>
            window.SearchResults.Items.Cast<PersonSearchResult>().Any(r =>
                r.Person.Email.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase)));
        window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>()
            .Single(r => r.Person.Email.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase));
        WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
        await WpfTestHost.WaitUntilAsync(window, () =>
            window.Email.Text.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase) &&
            window.SearchQuery.Text == "");
    }

    private static void ClickMenuItem(MenuItem item) =>
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    [Fact]
    public Task Reactivating_selected_archived_person_expands_reporting_chain_reveals_in_upper_third_and_preserves_focus() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("move-reactivate");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 45; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        // Deep collapsed chain under off-screen root30 -> lead30 -> arch-target.
        people.Add(new JsonObject
        {
            ["email"] = "lead30@example.com",
            ["displayName"] = "Lead 30",
            ["managerEmail"] = "root30@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "arch-target@example.com",
            ["displayName"] = "Archived Target",
            ["managerEmail"] = "lead30@example.com",
            ["archived"] = true
        });
        // Archived manager + archived report to verify rejected reactivation produces no reveal.
        people.Add(new JsonObject
        {
            ["email"] = "arch-mgr@example.com",
            ["displayName"] = "Archived Manager",
            ["managerEmail"] = null,
            ["archived"] = true
        });
        people.Add(new JsonObject
        {
            ["email"] = "arch-blocked@example.com",
            ["displayName"] = "Archived Blocked",
            ["managerEmail"] = "arch-mgr@example.com",
            ["archived"] = true
        });
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "99000000-0000-4000-8000-000000000001",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);

            // Open arch-blocked first and verify rejected reactivation (archived Manager) does not move scroll or expand.
            await ActivateSearchAsync(window, "arch-blocked@example.com", "arch-blocked@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            window.ConfirmPersonArchivalForTest = (_, _) => true;
            ClickMenuItem(window.ReactivatePersonMenuItem);
            await WpfTestHost.WaitUntilAsync(window, () => window.WorkflowActivity.Text == "Ready" && window.PersonMoreMenu.IsEnabled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(WpfTestHost.ModelOf(window).GetRelationships("arch-blocked@example.com")!.Person.Archived);
            Assert.Equal(0, scroll.VerticalOffset);

            // Open arch-target (whose stored Reporting chain root30 -> lead30 is collapsed and off-screen below).
            await ActivateSearchAsync(window, "arch-target@example.com", "arch-target@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            // Cancelled reactivation must not expand or scroll.
            window.ConfirmPersonArchivalForTest = (_, _) => false;
            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            ClickMenuItem(window.ReactivatePersonMenuItem);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(WpfTestHost.ModelOf(window).GetRelationships("arch-target@example.com")!.Person.Archived);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));

            // Confirmed reactivation expands root30 -> lead30, frames arch-target in upper third, and preserves focus.
            window.ConfirmPersonArchivalForTest = (_, _) => true;
            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            ClickMenuItem(window.ReactivatePersonMenuItem);
            await WpfTestHost.WaitUntilAsync(window, () =>
                !WpfTestHost.ModelOf(window).GetRelationships("arch-target@example.com")!.Person.Archived &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            var root30Row = FindRealizedTreeRow(window, "root30@example.com");
            var lead30Row = FindRealizedTreeRow(window, "lead30@example.com");
            var targetRow = FindRealizedTreeRow(window, "arch-target@example.com");
            Assert.True(root30Row.IsExpanded);
            Assert.True(lead30Row.IsExpanded);
            Assert.True(targetRow.IsSelected);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);

            var viewportHeight = viewport.ActualHeight;
            var header = HeaderBoundsInViewport(targetRow, viewport);
            Assert.True(Math.Abs(header.Top - viewportHeight / 3.0) <= 30,
                $"Expected reactivated arch-target in upper third ({viewportHeight / 3.0:F1}), got Top={header.Top:F1}, Viewport={viewportHeight:F1}, Offset={scroll.VerticalOffset:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Edit_profile_manager_change_reveals_new_chain_and_own_reports_keeps_comfort_band_stationary_and_ignores_cancel_or_reject() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("move-edit-mgr");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 60; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        people.Add(new JsonObject
        {
            ["email"] = "mover@example.com",
            ["displayName"] = "Mover Manager",
            ["managerEmail"] = "root02@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "sub00@example.com",
            ["displayName"] = "Subordinate 00",
            ["managerEmail"] = "mover@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "sub01@example.com",
            ["displayName"] = "Subordinate 01",
            ["managerEmail"] = "mover@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "lead32@example.com",
            ["displayName"] = "Lead 32",
            ["managerEmail"] = "root32@example.com"
        });
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "99000000-0000-4000-8000-000000000002",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var viewportHeight = viewport.ActualHeight;

            await ActivateSearchAsync(window, "mover@example.com", "mover@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            // Manually collapse mover so we verify a structural move re-expands own row when having Direct reports.
            var moverBefore = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(moverBefore.IsExpanded);
            moverBefore.IsExpanded = false;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.False(FindRealizedTreeRow(window, "mover@example.com").IsExpanded);
            var offsetAtTop = scroll.VerticalOffset;

            // 1. Cancelled Manager change produces no reveal and does not re-expand mover.
            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ManagerChoices.SelectedItem = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Single(c => c.Email == "lead32@example.com");
            WpfTestHost.Click(window.CancelProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root02@example.com", WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail);
            Assert.False(FindRealizedTreeRow(window, "mover@example.com").IsExpanded);
            Assert.Equal(offsetAtTop, scroll.VerticalOffset);
            Assert.Null(TryFindRealizedTreeRow(window, "lead32@example.com"));

            // 2. Rejected Manager change (cycle under own Direct report sub00) produces no reveal.
            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ManagerChoices.SelectedItem = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Single(c => c.Email == "sub00@example.com");
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.RetryProfileButton.Visibility == Visibility.Visible && window.SaveProfileButton.IsEnabled);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root02@example.com", WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail);
            Assert.Equal(offsetAtTop, scroll.VerticalOffset);
            Assert.False(FindRealizedTreeRow(window, "mover@example.com").IsExpanded);
            WpfTestHost.Click(window.CancelProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);

            // 3. Accepted Manager change to off-screen collapsed chain root32 -> lead32 expands new chain + mover, frames upper third, keeps focus on EditProfileButton.
            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ManagerChoices.SelectedItem = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Single(c => c.Email == "lead32@example.com");
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail == "lead32@example.com" &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            var root32Row = FindRealizedTreeRow(window, "root32@example.com");
            var lead32Row = FindRealizedTreeRow(window, "lead32@example.com");
            var moverRow = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(root32Row.IsExpanded);
            Assert.True(lead32Row.IsExpanded);
            Assert.True(moverRow.IsExpanded);
            Assert.True(moverRow.IsSelected);
            Assert.Same(window.EditProfileButton, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);

            var moverHeader = HeaderBoundsInViewport(moverRow, viewport);
            Assert.True(moverHeader.Height <= 34, $"Expected header-only height, got {moverHeader.Height}.");
            Assert.True(Math.Abs(moverHeader.Top - viewportHeight / 3.0) <= 30,
                $"Expected moved mover header in upper third ({viewportHeight / 3.0:F1}), got Top={moverHeader.Top:F1}, Viewport={viewportHeight:F1}, Offset={scroll.VerticalOffset:F1}.");

            // 4. Move to an adjacent collapsed root (root34) already inside the comfort band -> leaves scroll offset stationary.
            var root34Before = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root34@example.com"), viewport);
            Assert.True(root34Before.Top >= 56 && root34Before.Bottom + 34 <= viewportHeight - 56,
                $"Precondition: root34 and its new child must fit inside comfort band, got {root34Before} in {viewportHeight:F1}.");
            var offsetBeforeComfortMove = scroll.VerticalOffset;

            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ManagerChoices.SelectedItem = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Single(c => c.Email == "root34@example.com");
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail == "root34@example.com" &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(FindRealizedTreeRow(window, "root34@example.com").IsExpanded);
            Assert.True(FindRealizedTreeRow(window, "mover@example.com").IsSelected);
            Assert.Equal(offsetBeforeComfortMove, scroll.VerticalOffset);
            Assert.Same(window.EditProfileButton, FocusManager.GetFocusedElement(window));

            // 5. Move to explicit no-Manager (root level) -> reveals mover at top root position (clamped to 0).
            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ManagerChoices.SelectedItem = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Single(c => c.Email is null);
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail is null &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            var moverRootRow = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(moverRootRow.IsSelected);
            Assert.True(moverRootRow.IsExpanded);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Same(window.EditProfileButton, FocusManager.GetFocusedElement(window));
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Accepted_import_structural_moves_defer_until_browsing_resumes_while_unapplied_or_rejected_imports_do_not_reveal() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("move-import");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 60; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        people.Add(new JsonObject
        {
            ["email"] = "mover@example.com",
            ["displayName"] = "Mover Manager",
            ["managerEmail"] = "root02@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "sub00@example.com",
            ["displayName"] = "Subordinate 00",
            ["managerEmail"] = "mover@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "lead34@example.com",
            ["displayName"] = "Lead 34",
            ["managerEmail"] = "root34@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "arch-imp@example.com",
            ["displayName"] = "Archived Import Target",
            ["managerEmail"] = "root36@example.com",
            ["archived"] = true
        });
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "99000000-0000-4000-8000-000000000003",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        var moveBatchPath = Path.Combine(host.Root, "move-batch.json");
        File.WriteAllText(moveBatchPath, """
            {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000011",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"mover@example.com","managerEmail":"lead34@example.com"}]}
            """);
        var cycleBatchPath = Path.Combine(host.Root, "cycle-batch.json");
        File.WriteAllText(cycleBatchPath, """
            {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000012",
             "observedAt":"2026-11-03T17:00:00Z","people":[
             {"email":"mover@example.com","managerEmail":"sub00@example.com"}]}
            """);
        var reactivateBatchPath = Path.Combine(host.Root, "reactivate-batch.json");
        File.WriteAllText(reactivateBatchPath, """
            {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000013",
             "observedAt":"2026-11-04T17:00:00Z","people":[
             {"email":"arch-imp@example.com","archived":false}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var backToPeople = WpfTestHost.LogicalDescendants(window.ImportPanel).OfType<Button>()
                .Single(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "BackToPeople");

            await ActivateSearchAsync(window, "mover@example.com", "mover@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            FindRealizedTreeRow(window, "mover@example.com").IsExpanded = false;
            await LayoutAndSettleAsync(window, 1100, 900);
            var offsetBeforeImport = scroll.VerticalOffset;

            // 1. Previewing a move batch and leaving Import without Apply must not expand or scroll.
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = moveBatchPath;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Click(backToPeople);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root02@example.com", WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail);
            Assert.False(FindRealizedTreeRow(window, "mover@example.com").IsExpanded);
            Assert.Equal(offsetBeforeImport, scroll.VerticalOffset);

            // 2. Rejected Import (cycle) cannot apply and produces no reveal on BackToPeople.
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = cycleBatchPath;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.PreviewButton.IsEnabled && window.ImportPreviewStatus.Visibility == Visibility.Collapsed);
            Assert.False(window.ApplyButton.IsEnabled);
            WpfTestHost.Click(backToPeople);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root02@example.com", WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail);
            Assert.False(FindRealizedTreeRow(window, "mover@example.com").IsExpanded);
            Assert.Equal(offsetBeforeImport, scroll.VerticalOffset);

            // 3. Accepted Import Manager move defers while Import is open and reveals on BackToPeople (no focus theft).
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = moveBatchPath;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                WpfTestHost.ModelOf(window).GetRelationships("mover@example.com")!.Person.ManagerEmail == "lead34@example.com" &&
                window.PreviewButton.IsEnabled);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal(Visibility.Visible, window.ImportPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ExplorerPanel.Visibility);

            FocusManager.SetFocusedElement(window, window.SearchQuery);
            WpfTestHost.Click(backToPeople);
            await LayoutAndSettleAsync(window, 1100, 900);

            var root34Row = FindRealizedTreeRow(window, "root34@example.com");
            var lead34Row = FindRealizedTreeRow(window, "lead34@example.com");
            var moverRow = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(root34Row.IsExpanded);
            Assert.True(lead34Row.IsExpanded);
            Assert.True(moverRow.IsExpanded);
            Assert.True(moverRow.IsSelected);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);

            var moverHeader = HeaderBoundsInViewport(moverRow, viewport);
            Assert.True(Math.Abs(moverHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Import-moved mover in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={moverHeader.Top:F1}, Offset={scroll.VerticalOffset:F1}.");

            // 4. Accepted Import reactivation of currently selected Archived person defers until BackToPeople.
            await ActivateSearchAsync(window, "arch-imp@example.com", "arch-imp@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = reactivateBatchPath;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                !WpfTestHost.ModelOf(window).GetRelationships("arch-imp@example.com")!.Person.Archived &&
                window.PreviewButton.IsEnabled);
            await LayoutAndSettleAsync(window, 1100, 900);

            FocusManager.SetFocusedElement(window, window.SearchQuery);
            WpfTestHost.Click(backToPeople);
            await LayoutAndSettleAsync(window, 1100, 900);

            var root36Row = FindRealizedTreeRow(window, "root36@example.com");
            var archImpRow = FindRealizedTreeRow(window, "arch-imp@example.com");
            Assert.True(root36Row.IsExpanded);
            Assert.True(archImpRow.IsSelected);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);

            var archImpHeader = HeaderBoundsInViewport(archImpRow, viewport);
            Assert.True(Math.Abs(archImpHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Import-reactivated arch-imp in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={archImpHeader.Top:F1}, Offset={scroll.VerticalOffset:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Synchronized_external_refresh_structural_moves_reveal_immediately_when_browsing_and_defer_while_settings_is_open() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("move-sync");
        var folder = Path.Combine(host.Root, "workspace");
        var peerFolder = Path.Combine(host.Root, "peer");
        var transport = Path.Combine(host.Root, "sync");
        var people = new JsonArray();
        for (var i = 0; i < 60; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        people.Add(new JsonObject
        {
            ["email"] = "mover@example.com",
            ["displayName"] = "Mover Manager",
            ["managerEmail"] = "root02@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "sub00@example.com",
            ["displayName"] = "Subordinate 00",
            ["managerEmail"] = "mover@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "lead35@example.com",
            ["displayName"] = "Lead 35",
            ["managerEmail"] = "root35@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "arch-sync@example.com",
            ["displayName"] = "Archived Sync Target",
            ["managerEmail"] = "root38@example.com",
            ["archived"] = true
        });
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "99000000-0000-4000-8000-000000000004",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        using var peer = ApplicationWorkflow.CreateFileBacked();
        using (var source = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(source.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
            Assert.True(peer.OpenWorkspace(peerFolder));
            WorkspaceFixtures.JoinSnapshot(source, peer, transport);
        }

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var model = WpfTestHost.ModelOf(window);
            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);

            await ActivateSearchAsync(window, "mover@example.com", "mover@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            FindRealizedTreeRow(window, "mover@example.com").IsExpanded = false;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(0, scroll.VerticalOffset);

            // 1. Periodic external sync moves mover to off-screen collapsed root35 -> lead35 during ordinary browsing.
            Assert.True(peer.EditPersonManager("mover@example.com", "lead35@example.com"));
            Assert.True(peer.SyncNow());

            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("mover@example.com")!.Person.ManagerEmail == "lead35@example.com" &&
                !model.IsSynchronizing);
            await LayoutAndSettleAsync(window, 1100, 900);

            var root35Row = FindRealizedTreeRow(window, "root35@example.com");
            var lead35Row = FindRealizedTreeRow(window, "lead35@example.com");
            var moverRow = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(root35Row.IsExpanded);
            Assert.True(lead35Row.IsExpanded);
            Assert.True(moverRow.IsExpanded);
            Assert.True(moverRow.IsSelected);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);

            var moverHeader = HeaderBoundsInViewport(moverRow, viewport);
            Assert.True(Math.Abs(moverHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected sync-moved mover in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={moverHeader.Top:F1}, Offset={scroll.VerticalOffset:F1}.");

            // 2. While Settings is open, manual SyncNow moves mover to off-screen root12 -> defers until Settings closes.
            WpfTestHost.Click(window.OpenSettingsButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ExplorerPanel.Visibility);

            Assert.True(peer.EditPersonManager("mover@example.com", "root12@example.com"));
            Assert.True(peer.SyncNow());

            WpfTestHost.Click(window.SyncNowButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("mover@example.com")!.Person.ManagerEmail == "root12@example.com" &&
                !model.IsSynchronizing && window.SyncNowButton.IsEnabled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);

            // Close Settings -> deferred reveal frames mover under root12 in upper third without stealing focus from OpenSettingsButton.
            WpfTestHost.Click(window.OpenSettingsButton);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            Assert.Equal(Visibility.Visible, window.ExplorerPanel.Visibility);
            Assert.True(FindRealizedTreeRow(window, "root12@example.com").IsExpanded);
            var moverUnder12 = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(moverUnder12.IsSelected);
            Assert.True(moverUnder12.IsExpanded);
            Assert.Same(window.OpenSettingsButton, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);

            var mover12Header = HeaderBoundsInViewport(moverUnder12, viewport);
            Assert.True(Math.Abs(mover12Header.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Settings-deferred mover in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={mover12Header.Top:F1}, Offset={scroll.VerticalOffset:F1}.");

            // 3. Synchronized external refresh reactivating currently selected Archived person reveals in upper third without stealing focus.
            await ActivateSearchAsync(window, "arch-sync@example.com", "arch-sync@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(peer.EditPersonArchived("arch-sync@example.com", false));
            Assert.True(peer.SyncNow());

            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.GetRelationships("arch-sync@example.com")!.Person.Archived &&
                !model.IsSynchronizing);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(FindRealizedTreeRow(window, "root38@example.com").IsExpanded);
            var archSyncRow = FindRealizedTreeRow(window, "arch-sync@example.com");
            Assert.True(archSyncRow.IsSelected);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);

            var archSyncHeader = HeaderBoundsInViewport(archSyncRow, viewport);
            Assert.True(Math.Abs(archSyncHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected sync-reactivated arch-sync in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={archSyncHeader.Top:F1}, Offset={scroll.VerticalOffset:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Structural_moves_defer_across_active_search_and_closed_compact_overlay_without_restoring_stale_offset() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("move-defer");
        var folder = Path.Combine(host.Root, "workspace");
        var peerFolder = Path.Combine(host.Root, "peer");
        var transport = Path.Combine(host.Root, "sync");
        var people = new JsonArray();
        for (var i = 0; i < 60; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        people.Add(new JsonObject
        {
            ["email"] = "mover@example.com",
            ["displayName"] = "Mover Person",
            ["managerEmail"] = "root42@example.com"
        });
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "99000000-0000-4000-8000-000000000005",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        using var peer = ApplicationWorkflow.CreateFileBacked();
        using (var source = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(source.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
            Assert.True(peer.OpenWorkspace(peerFolder));
            WorkspaceFixtures.JoinSnapshot(source, peer, transport);
        }

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var model = WpfTestHost.ModelOf(window);
            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);

            // Start with mover under root42 near the bottom so pre-search BrowseOffset is large (> 500 DIP).
            await ActivateSearchAsync(window, "mover@example.com", "mover@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            var staleOffsetBeforeSearch = scroll.VerticalOffset;
            Assert.True(staleOffsetBeforeSearch > 500, $"Expected large pre-search offset, got {staleOffsetBeforeSearch:F1}.");

            // 1. Active Search: Edit profile moves mover to root10 -> keeps Search open, reveals mover on Search clear instead of restoring staleOffsetBeforeSearch.
            window.SearchQuery.Text = "root";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count > 0);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.BrowsingPanel.Visibility);

            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ManagerChoices.SelectedItem = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Single(c => c.Email == "root10@example.com");
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("mover@example.com")!.Person.ManagerEmail == "root10@example.com" &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.BrowsingPanel.Visibility);

            // Clear Search -> executes deferred reveal instead of restoring staleOffsetBeforeSearch.
            WpfTestHost.Click(window.ClearSearchButton);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal(Visibility.Visible, window.BrowsingPanel.Visibility);
            Assert.True(FindRealizedTreeRow(window, "root10@example.com").IsExpanded);
            var moverUnder10 = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(moverUnder10.IsSelected);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.True(scroll.VerticalOffset < staleOffsetBeforeSearch - 200,
                $"Expected deferred Search reveal to replace stale offset {staleOffsetBeforeSearch:F1}, got {scroll.VerticalOffset:F1}.");
            var mover10Header = HeaderBoundsInViewport(moverUnder10, viewport);
            Assert.True(Math.Abs(mover10Header.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Search-deferred mover in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={mover10Header.Top:F1}, Offset={scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 1b. Active Search: synchronized external refresh moves mover to root38 -> keeps Search open, reveals on Search clear.
            Assert.True(await model.SynchronizeAsync());
            Assert.True(peer.SyncNow());
            var offsetAtRoot10 = scroll.VerticalOffset;
            window.SearchQuery.Text = "root";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count > 0);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(peer.EditPersonManager("mover@example.com", "root38@example.com"));
            Assert.True(peer.SyncNow());
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("mover@example.com")!.Person.ManagerEmail == "root38@example.com" &&
                !model.IsSynchronizing);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);

            WpfTestHost.Click(window.ClearSearchButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(FindRealizedTreeRow(window, "root38@example.com").IsExpanded);
            var moverUnder38 = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(moverUnder38.IsSelected);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.True(scroll.VerticalOffset > offsetAtRoot10 + 400);
            var mover38Header = HeaderBoundsInViewport(moverUnder38, viewport);
            Assert.True(Math.Abs(mover38Header.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Search-deferred sync mover in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={mover38Header.Top:F1}, Offset={scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 2. Compact mode with closed People overlay -> reopen People executes deferred reveal instead of stale offset.
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.OpenPeopleButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            // Open overlay, scroll to top (offset = 0) and close so stale BrowseOffset is 0.
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Equal(0, model.PeopleNavigation.BrowseOffset);

            // Move mover to off-screen root36 via Edit profile while compact People overlay is closed.
            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 700, 500);
            window.ManagerChoices.SelectedItem = window.ManagerChoices.Items.Cast<MainWindow.ManagerChoice>()
                .Single(c => c.Email == "root36@example.com");
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("mover@example.com")!.Person.ManagerEmail == "root36@example.com" &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            // Reopen compact People overlay -> deferred reveal frames mover under root36 instead of stale offset 0.
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            Assert.True(FindRealizedTreeRow(window, "root36@example.com").IsExpanded);
            var moverUnder36 = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(moverUnder36.IsSelected);
            Assert.True(scroll.VerticalOffset > 500, $"Expected compact deferred reveal to scroll away from stale 0, got {scroll.VerticalOffset:F1}.");
            var compactViewport = ViewportHostOf(window.PeopleList, scroll);
            var mover36Header = HeaderBoundsInViewport(moverUnder36, compactViewport);
            Assert.True(Math.Abs(mover36Header.Top - compactViewport.ActualHeight / 3.0) <= 30,
                $"Expected compact overlay deferred mover in upper third ({compactViewport.ActualHeight / 3.0:F1}), got Top={mover36Header.Top:F1}, Viewport={compactViewport.ActualHeight:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 3. Compact overlay closed -> external sync moves mover to root15 -> widening to wide mode executes deferred reveal.
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            var staleCompactOffset = model.PeopleNavigation.BrowseOffset;
            Assert.True(staleCompactOffset > 500);

            Assert.True(await model.SynchronizeAsync());
            Assert.True(peer.SyncNow());
            Assert.True(peer.EditPersonManager("mover@example.com", "root15@example.com"));
            Assert.True(peer.SyncNow());
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("mover@example.com")!.Person.ManagerEmail == "root15@example.com" &&
                !model.IsSynchronizing);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            // Widen to wide mode -> deferred reveal frames mover under root15 instead of restoring staleCompactOffset.
            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(FindRealizedTreeRow(window, "root15@example.com").IsExpanded);
            var moverUnder15 = FindRealizedTreeRow(window, "mover@example.com");
            Assert.True(moverUnder15.IsSelected);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));
            Assert.True(scroll.VerticalOffset < staleCompactOffset - 200,
                $"Expected compact-to-wide deferred reveal to replace stale offset {staleCompactOffset:F1}, got {scroll.VerticalOffset:F1}.");
            var wideViewport = ViewportHostOf(window.PeopleList, scroll);
            var mover15Header = HeaderBoundsInViewport(moverUnder15, wideViewport);
            Assert.True(Math.Abs(mover15Header.Top - wideViewport.ActualHeight / 3.0) <= 30,
                $"Expected compact-to-wide deferred mover in upper third ({wideViewport.ActualHeight / 3.0:F1}), got Top={mover15Header.Top:F1}, Offset={scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Unchanged_position_refreshes_and_deliberate_tree_collapses_never_reexpand_or_jump_scroll() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("move-nontrig");
        var folder = Path.Combine(host.Root, "workspace");
        var secondFolder = Path.Combine(host.Root, "workspace-two");
        var peerFolder = Path.Combine(host.Root, "peer");
        var transport = Path.Combine(host.Root, "sync");
        var people = new JsonArray();
        for (var i = 0; i < 60; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        people.Add(new JsonObject
        {
            ["email"] = "child05@example.com",
            ["displayName"] = "Child 05",
            ["managerEmail"] = "root05@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "report30@example.com",
            ["displayName"] = "Report 30",
            ["managerEmail"] = "root30@example.com"
        });
        people.Add(new JsonObject
        {
            ["email"] = "sibling31@example.com",
            ["displayName"] = "Sibling 31",
            ["managerEmail"] = "root31@example.com"
        });
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "99000000-0000-4000-8000-000000000006",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));
        WpfTestHost.SeedWorkspace(secondFolder, """
            {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000096",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"root01@example.com","displayName":"Root 01","managerEmail":null},
             {"email":"report30@example.com","displayName":"Report 30","managerEmail":"root01@example.com"}]}
            """);

        using var peer = ApplicationWorkflow.CreateFileBacked();
        using (var source = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(source.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
            Assert.True(peer.OpenWorkspace(peerFolder));
            WorkspaceFixtures.JoinSnapshot(source, peer, transport);
        }

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var model = WpfTestHost.ModelOf(window);
            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);

            // Open report30 (under root30) and also expand root31 so an expanded branch sits inside the viewport.
            await ActivateSearchAsync(window, "sibling31@example.com", "sibling31@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            await ActivateSearchAsync(window, "report30@example.com", "report30@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            // 1. Deliberate Collapse subtree on root30 hides report30 while keeping report30 open and root30 in view.
            var root30Row = FindRealizedTreeRow(window, "root30@example.com");
            Assert.True(root30Row.IsExpanded);
            Assert.True(MainWindow.CollapseSubtreeCommand.CanExecute("root30@example.com", root30Row));
            MainWindow.CollapseSubtreeCommand.Execute("root30@example.com", root30Row);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("report30@example.com", window.Email.Text);
            Assert.False(FindRealizedTreeRow(window, "root30@example.com").IsExpanded);
            Assert.False(IsTreeRowVisible(window, "report30@example.com"));
            var root30AfterCollapse = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root30@example.com"), viewport);
            Assert.True(root30AfterCollapse.Top >= 0 && root30AfterCollapse.Bottom <= viewport.ActualHeight + 1);
            var offsetAfterCollapse = scroll.VerticalOffset;
            Assert.True(offsetAfterCollapse > 300);

            // 2. Ordinary same-Person refreshes (PreferredName, Favorite, JobTitle Edit profile, non-structural Sync)
            //    must NOT re-expand collapsed root30 or jump scroll.VerticalOffset.
            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = "Report Thirty";
            WpfTestHost.Click(window.SavePreferredNameButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("report30@example.com")!.Person.PreferredName == "Report Thirty" &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.False(FindRealizedTreeRow(window, "root30@example.com").IsExpanded);
            Assert.False(IsTreeRowVisible(window, "report30@example.com"));
            Assert.Equal(offsetAfterCollapse, scroll.VerticalOffset);

            WpfTestHost.Click(window.FavoriteButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("report30@example.com")!.Person.IsFavorite &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.False(FindRealizedTreeRow(window, "root30@example.com").IsExpanded);
            Assert.False(IsTreeRowVisible(window, "report30@example.com"));
            Assert.Equal(offsetAfterCollapse, scroll.VerticalOffset);

            WpfTestHost.Click(window.EditProfileButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.JobTitle.Text = "Principal Engineer";
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("report30@example.com")!.Person.JobTitle == "Principal Engineer" &&
                window.WorkflowActivity.Text == "Ready");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.False(FindRealizedTreeRow(window, "root30@example.com").IsExpanded);
            Assert.False(IsTreeRowVisible(window, "report30@example.com"));
            Assert.Equal(offsetAfterCollapse, scroll.VerticalOffset);

            Assert.True(await model.SynchronizeAsync());
            Assert.True(peer.SyncNow());
            Assert.True(peer.EditPersonText("report30@example.com", PersonTextField.Department, "Systems"));
            Assert.True(peer.SyncNow());
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRelationships("report30@example.com")!.Person.Department == "Systems" &&
                !model.IsSynchronizing);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.False(FindRealizedTreeRow(window, "root30@example.com").IsExpanded);
            Assert.False(IsTreeRowVisible(window, "report30@example.com"));
            Assert.Equal(offsetAfterCollapse, scroll.VerticalOffset);

            // 3. Deliberate Collapse other branches on root05 keeps root05 in view and does not scroll back to report30.
            await ActivateSearchAsync(window, "child05@example.com", "child05@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            await ActivateSearchAsync(window, "report30@example.com", "report30@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            var root05Row = FindRealizedTreeRow(window, "root05@example.com");
            Assert.True(root05Row.IsExpanded);
            Assert.True(MainWindow.CollapseOtherBranchesCommand.CanExecute("root05@example.com", root05Row));
            MainWindow.CollapseOtherBranchesCommand.Execute("root05@example.com", root05Row);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("report30@example.com", window.Email.Text);
            Assert.True(FindRealizedTreeRow(window, "root05@example.com").IsExpanded);
            Assert.DoesNotContain("root30@example.com", model.PeopleNavigation.ExpandedPeople, StringComparer.OrdinalIgnoreCase);
            Assert.False(IsTreeRowVisible(window, "report30@example.com"));
            Assert.Equal(0, scroll.VerticalOffset);

            // 4. Manual disclosure-chevron collapse on root30 while report30 is open keeps root30 collapsed and stationary.
            await ActivateSearchAsync(window, "report30@example.com", "report30@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            var root30BeforeChevron = FindRealizedTreeRow(window, "root30@example.com");
            Assert.True(root30BeforeChevron.IsExpanded);
            var offsetBeforeChevron = scroll.VerticalOffset;

            root30BeforeChevron.ApplyTemplate();
            var chevron = (ToggleButton)root30BeforeChevron.Template.FindName("Expander", root30BeforeChevron);
            var toggle = (IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(chevron)!
                .GetPattern(PatternInterface.Toggle)!;
            toggle.Toggle();
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("report30@example.com", window.Email.Text);
            Assert.False(FindRealizedTreeRow(window, "root30@example.com").IsExpanded);
            Assert.False(FindRealizedTreeRow(window, "root30@example.com").IsSelected);
            Assert.False(IsTreeRowVisible(window, "report30@example.com"));
            Assert.DoesNotContain("root30@example.com", model.PeopleNavigation.ExpandedPeople, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(offsetBeforeChevron, scroll.VerticalOffset);

            // Re-expanding root30 via chevron restores report30's visual selection without changing the open Person.
            toggle.Toggle();
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("report30@example.com", window.Email.Text);
            Assert.True(FindRealizedTreeRow(window, "root30@example.com").IsExpanded);
            Assert.True(FindRealizedTreeRow(window, "report30@example.com").IsSelected);

            // 5. Switching to another Workspace that contains the same email under a different Manager resets tracking cleanly.
            await WpfTestHost.OpenWorkspaceAsync(window, choices, secondFolder);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root01@example.com", window.Email.Text);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
