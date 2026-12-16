using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class SelectionRevealIndirectTests(WpfStaFixture sta)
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

    private static TreeViewItem FindRealizedTreeRow(MainWindow window, string email) =>
        WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
            .Single(item => item.DataContext is ReportingNode node &&
                node.Person.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

    private static ListBoxItem FindFavoriteRow(MainWindow window, string email)
    {
        window.FavoritesList.ApplyTemplate();
        window.FavoritesList.UpdateLayout();
        for (var i = 0; i < window.FavoritesList.Items.Count; i++)
        {
            if (window.FavoritesList.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem item &&
                string.Equals(AutomationProperties.GetAutomationId(item), email, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        throw new InvalidOperationException($"Favorite row container not found: {email}");
    }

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

    private static string BuildTallWorkspaceJson(
        int rootCount = 50,
        int managerIndex = 25,
        int directReportCount = 10,
        IEnumerable<string>? favoriteEmails = null)
    {
        var favorites = new HashSet<string>(favoriteEmails ?? [], StringComparer.OrdinalIgnoreCase);
        var people = new JsonArray();
        for (var i = 0; i < rootCount; i++)
        {
            var email = $"root{i:00}@example.com";
            people.Add(new JsonObject
            {
                ["email"] = email,
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = favorites.Contains(email)
            });
        }
        var managerEmail = $"root{managerIndex:00}@example.com";
        for (var r = 0; r < directReportCount; r++)
        {
            var email = $"report{r:00}@example.com";
            people.Add(new JsonObject
            {
                ["email"] = email,
                ["displayName"] = $"Report {r:00}",
                ["managerEmail"] = managerEmail,
                ["isFavorite"] = favorites.Contains(email)
            });
        }
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98100000-0000-4000-8000-000000000001",
            observedAt = "2026-11-01T17:00:00Z",
            people
        });
    }

    [Fact]
    public Task Favorite_selection_frames_offscreen_and_margin_rows_in_upper_third_keeps_comfort_band_stationary_and_preserves_focus() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-fav");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildTallWorkspaceJson(
            rootCount: 50,
            managerIndex: 25,
            directReportCount: 10,
            favoriteEmails:
            [
                "root00@example.com",
                "root25@example.com",
                "report02@example.com",
                "root49@example.com"
            ]));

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
            Assert.True(viewportHeight >= 300, $"Expected tall viewport, got {viewportHeight:F1}.");
            Assert.True(scroll.ScrollableHeight > 0);

            // Start at root00 at the very top so root25 is completely off-screen.
            var root00Fav = FindFavoriteRow(window, "root00@example.com");
            FocusManager.SetFocusedElement(window, root00Fav);
            window.FavoritesList.SelectedItem = root00Fav.DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root00@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Same(root00Fav, FocusManager.GetFocusedElement(window));

            // 1. Selecting off-screen Favorite root25 expands its direct reports, frames in upper third, and keeps focus in FavoritesList.
            var root25Fav = FindFavoriteRow(window, "root25@example.com");
            FocusManager.SetFocusedElement(window, root25Fav);
            window.FavoritesList.SelectedItem = root25Fav.DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root25@example.com", window.Email.Text);
            var managerRow = FindRealizedTreeRow(window, "root25@example.com");
            Assert.True(managerRow.IsExpanded);
            Assert.True(managerRow.IsSelected);
            Assert.Same(root25Fav, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);

            var expectedUpperThird = viewportHeight / 3.0;
            var managerHeader = HeaderBoundsInViewport(managerRow, viewport);
            Assert.True(Math.Abs(managerHeader.Top - expectedUpperThird) <= 30,
                $"Expected offscreen Favorite root25 in upper third ({expectedUpperThird:F1}), got Top={managerHeader.Top:F1}, Viewport={viewportHeight:F1}, Offset={scroll.VerticalOffset:F1}.");

            // 2. Selecting Favorite report02 already completely inside the comfort band leaves scroll stationary and preserves focus.
            var offsetBeforeComfort = scroll.VerticalOffset;
            var margin = Math.Min(56.0, viewportHeight * 0.20);
            var report02Before = HeaderBoundsInViewport(FindRealizedTreeRow(window, "report02@example.com"), viewport);
            Assert.True(report02Before.Top >= margin && report02Before.Bottom <= viewportHeight - margin,
                $"Precondition: report02 must start inside comfort band [{margin:F1}, {viewportHeight - margin:F1}], got {report02Before}.");

            var report02Fav = FindFavoriteRow(window, "report02@example.com");
            FocusManager.SetFocusedElement(window, report02Fav);
            window.FavoritesList.SelectedItem = report02Fav.DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("report02@example.com", window.Email.Text);
            Assert.Equal(offsetBeforeComfort, scroll.VerticalOffset);
            Assert.Same(report02Fav, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);

            // 3. Position root25 inside the top edge comfort margin and select its Favorite -> scrolls to upper third.
            var root25BeforeMargin = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root25BeforeMargin.Top - 10), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1100, 900);
            var root25InTopMargin = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(root25InTopMargin.Top >= 0 && root25InTopMargin.Top < margin,
                $"Precondition: root25 should sit in top margin [0, {margin:F1}), got {root25InTopMargin}.");

            FocusManager.SetFocusedElement(window, root25Fav);
            window.FavoritesList.SelectedItem = root25Fav.DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            var root25AfterTopMargin = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(root25AfterTopMargin.Top - expectedUpperThird) <= 30,
                $"Expected top-margin Favorite root25 framed in upper third ({expectedUpperThird:F1}), got Top={root25AfterTopMargin.Top:F1}.");
            Assert.Same(root25Fav, FocusManager.GetFocusedElement(window));

            // 4. Bottom boundary clamp: selecting root49 Favorite clamps cleanly to ScrollableHeight.
            var root49Fav = FindFavoriteRow(window, "root49@example.com");
            FocusManager.SetFocusedElement(window, root49Fav);
            window.FavoritesList.SelectedItem = root49Fav.DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root49@example.com", window.Email.Text);
            Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1,
                $"Expected root49 clamped to ScrollableHeight ({scroll.ScrollableHeight:F1}), got {scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Same(root49Fav, FocusManager.GetFocusedElement(window));
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Manager_link_direct_reports_list_and_inherited_team_note_owner_comfortably_reveal_without_stealing_focus() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-links");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 50; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l1-{i:00}@example.com",
                ["displayName"] = $"Level1 {i:00}",
                ["managerEmail"] = "root25@example.com"
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l2-{i:00}@example.com",
                ["displayName"] = $"Level2 {i:00}",
                ["managerEmail"] = "l1-05@example.com"
            });
        }
        Guid root25TeamNoteId = Guid.Empty;
        var longPersonNote = string.Join("\n\n", Enumerable.Range(1, 24).Select(i => $"Long Person note paragraph {i}."));
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98100000-0000-4000-8000-000000000002",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed =>
        {
            root25TeamNoteId = seed.CreateTeamNote("root25@example.com", "Root 25 strategy", "Owned team guidance")!.Id;
            Assert.NotNull(seed.CreatePersonNote("root25@example.com", "Root 25 ongoing", longPersonNote));
        });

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
            var viewportHeight = viewport.ActualHeight;
            var expectedUpperThird = viewportHeight / 3.0;
            var margin = Math.Min(56.0, viewportHeight * 0.20);

            // Navigate to l2-03 via Search, then scroll PeopleList back to top so l1-05 is completely off-screen.
            window.SearchQuery.Text = "l2-03@example.com";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "l2-03@example.com"));
            window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>().Single();
            WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "l2-03@example.com" && window.SearchQuery.Text == "");
            await LayoutAndSettleAsync(window, 1100, 900);

            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            // 1. Manager link (l2-03 -> l1-05): reveals l1-05 in upper third and keeps keyboard focus on Manager button.
            Assert.True(window.Manager.IsEnabled);
            FocusManager.SetFocusedElement(window, window.Manager);
            WpfTestHost.Click(window.Manager);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("l1-05@example.com", window.Email.Text);
            Assert.True(window.Manager.IsEnabled);
            Assert.Same(window.Manager, FocusManager.GetFocusedElement(window));
            var l1Row = FindRealizedTreeRow(window, "l1-05@example.com");
            Assert.True(l1Row.IsExpanded);
            Assert.True(l1Row.IsSelected);
            var l1Header = HeaderBoundsInViewport(l1Row, viewport);
            Assert.True(Math.Abs(l1Header.Top - expectedUpperThird) <= 30,
                $"Expected Manager link reveal of l1-05 in upper third ({expectedUpperThird:F1}), got Top={l1Header.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 2. Manager link when destination (root25) is already completely inside comfort band leaves scroll stationary.
            var root25Before = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(root25Before.Top >= margin && root25Before.Bottom <= viewportHeight - margin,
                $"Precondition: root25 should already sit in comfort band [{margin:F1}, {viewportHeight - margin:F1}], got {root25Before}.");
            var offsetBeforeComfortManager = scroll.VerticalOffset;
            WpfTestHost.Click(window.Manager);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.Equal(offsetBeforeComfortManager, scroll.VerticalOffset);
            Assert.False(WpfTestHost.ContainsLogical(window.PeoplePanel, FocusManager.GetFocusedElement(window) as DependencyObject));

            // 3. Direct reports list while search is open (root25 -> l1-05): keeps search open, defers reveal, frames in upper third on clear.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.SearchQuery.Text = "root00";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "root00@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.ReportsSection.Visibility);

            window.ReportsList.SelectedItem = window.ReportsList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "l1-05@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("l1-05@example.com", window.Email.Text);
            Assert.Equal("root00", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);

            window.SearchQuery.Clear();
            await LayoutAndSettleAsync(window, 1100, 900);
            var l1AfterReportClear = HeaderBoundsInViewport(FindRealizedTreeRow(window, "l1-05@example.com"), viewport);
            Assert.True(Math.Abs(l1AfterReportClear.Top - expectedUpperThird) <= 30,
                $"Expected deferred Direct reports reveal of l1-05 in upper third ({expectedUpperThird:F1}), got Top={l1AfterReportClear.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 4. Inherited Team-note owner link (l2-03 -> root25): reveals root25 in upper third, opens the Team note, scrolls TeamNotes into view, and never steals focus to PeopleList.
            window.SearchQuery.Text = "l2-03@example.com";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "l2-03@example.com"));
            window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>().Single();
            WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "l2-03@example.com" && window.SearchQuery.Text == "");
            await LayoutAndSettleAsync(window, 1100, 900);

            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.TeamNotes.CurrentTeamContext.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1100, 900);
            var ownerLink = window.TeamNotes.ReviewOwners.Children.OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "ReviewTeamNote-" + root25TeamNoteId);
            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            WpfTestHost.Click(ownerLink);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.Equal(root25TeamNoteId, model.TeamNotesView.SelectedNote?.Id);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));
            var root25Row = FindRealizedTreeRow(window, "root25@example.com");
            Assert.True(root25Row.IsExpanded);
            Assert.True(root25Row.IsSelected);
            var root25Header = HeaderBoundsInViewport(root25Row, viewport);
            Assert.True(Math.Abs(root25Header.Top - expectedUpperThird) <= 30,
                $"Expected inherited Team-note owner root25 in upper third ({expectedUpperThird:F1}), got Top={root25Header.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            var teamNotesBounds = WpfTestHost.BoundsIn(window.PersonScroll, window.TeamNotes);
            Assert.True(teamNotesBounds.Top < window.PersonScroll.ActualHeight && teamNotesBounds.Bottom > 0,
                $"Expected TeamNotes scrolled into PersonScroll viewport, got {teamNotesBounds} in height {window.PersonScroll.ActualHeight:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Reselecting_active_favorite_via_click_enter_space_and_search_reexpands_and_reveals_without_duplicating_history_or_resetting_notes_and_drag_handle_never_activates() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-reselect");
        var folder = Path.Combine(host.Root, "workspace");
        Guid ongoingId = Guid.Empty;
        Guid secondaryId = Guid.Empty;
        WpfTestHost.SeedWorkspace(folder, BuildTallWorkspaceJson(
            rootCount: 50,
            managerIndex: 25,
            directReportCount: 10,
            favoriteEmails: ["root00@example.com", "report02@example.com", "root49@example.com"]),
            seed =>
            {
                ongoingId = seed.CreatePersonNote("report02@example.com", "Ongoing", "Saved ongoing body")!.Id;
                secondaryId = seed.CreatePersonNote("report02@example.com", "Secondary", "Saved secondary body")!.Id;
            });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var model = WpfTestHost.ModelOf(window);
            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var expectedUpperThird = viewport.ActualHeight / 3.0;

            // Build history: root00 -> report02 -> root49, then Back to report02 so both Back and Forward are available.
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "root00@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "report02@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(model.DesignateOngoingNote(NoteScope.Person, ongoingId));
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "root49@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            WpfTestHost.Click(window.PersonBackButton);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("report02@example.com", window.Email.Text);
            Assert.True(model.CanNavigateBack);
            Assert.True(model.CanNavigateForward);

            // Open secondary note in Edit mode with OtherNotes expanded, HistoryAccess expanded, and an unsaved draft.
            model.ShowOtherNotes(NoteScope.Person, true);
            window.PersonNotes.OpenNote(secondaryId);
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            window.PersonNotes.MarkdownEditor.Text = "Unsaved secondary draft";
            window.HistoryAccess.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(secondaryId, model.PersonNotesView.SelectedNote?.Id);
            Assert.True(model.PersonNotesView.IsEditing);
            Assert.False(model.CanSafelyClose);

            void AssertNoteAndHistoryIntact(string expectedDraft, bool expectUnsaved)
            {
                Assert.Equal("report02@example.com", window.Email.Text);
                Assert.True(model.CanNavigateBack);
                Assert.True(model.CanNavigateForward);
                Assert.Equal(secondaryId, model.PersonNotesView.SelectedNote?.Id);
                Assert.True(model.PersonNotesView.IsEditing);
                Assert.True(model.PersonNotesView.OtherNotesOpen);
                Assert.Equal(expectedDraft, window.PersonNotes.MarkdownEditor.Text);
                Assert.Equal(expectUnsaved, !model.CanSafelyClose);
                Assert.True(window.HistoryAccess.IsExpanded);
            }

            // 1. Clicking already-selected Favorite outside FavoriteDragHandle after scrolling away reveals comfortably.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            var report02Fav = FindFavoriteRow(window, "report02@example.com");
            var labelOutsideHandle = WpfTestHost.VisualDescendants(report02Fav).OfType<TextBlock>()
                .First(t => t.Text == "Report 02");
            FocusManager.SetFocusedElement(window, report02Fav);
            labelOutsideHandle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            await LayoutAndSettleAsync(window, 1100, 900);

            var headerAfterClick = HeaderBoundsInViewport(FindRealizedTreeRow(window, "report02@example.com"), viewport);
            Assert.True(Math.Abs(headerAfterClick.Top - expectedUpperThird) <= 30,
                $"Expected re-clicked active Favorite in upper third ({expectedUpperThird:F1}), got Top={headerAfterClick.Top:F1}.");
            Assert.Same(report02Fav, FocusManager.GetFocusedElement(window));
            AssertNoteAndHistoryIntact("Unsaved secondary draft", expectUnsaved: true);

            void CollapseRoot25Branch()
            {
                var root25 = FindRealizedTreeRow(window, "root25@example.com");
                MainWindow.CollapseSubtreeCommand.Execute("root25@example.com", root25);
                Assert.False(root25.IsExpanded);
                Assert.Equal("report02@example.com", window.Email.Text);
            }

            // 2. Collapsing branch and pressing Enter on already-selected Favorite re-expands and reveals comfortably.
            CollapseRoot25Branch();
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            FocusManager.SetFocusedElement(window, report02Fav);
            var enterArgs = WpfTestHost.RaiseKey(window, report02Fav, Key.Enter);
            Assert.True(enterArgs.Handled);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(FindRealizedTreeRow(window, "root25@example.com").IsExpanded);
            var headerAfterEnter = HeaderBoundsInViewport(FindRealizedTreeRow(window, "report02@example.com"), viewport);
            Assert.True(Math.Abs(headerAfterEnter.Top - expectedUpperThird) <= 30,
                $"Expected Enter on active Favorite in upper third ({expectedUpperThird:F1}), got Top={headerAfterEnter.Top:F1}.");
            Assert.Same(report02Fav, FocusManager.GetFocusedElement(window));
            AssertNoteAndHistoryIntact("Unsaved secondary draft", expectUnsaved: true);

            // 3. Collapsing branch and pressing Space on already-selected Favorite re-expands and reveals comfortably.
            CollapseRoot25Branch();
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            FocusManager.SetFocusedElement(window, report02Fav);
            var spaceArgs = WpfTestHost.RaiseKey(window, report02Fav, Key.Space);
            Assert.True(spaceArgs.Handled);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(FindRealizedTreeRow(window, "root25@example.com").IsExpanded);
            var headerAfterSpace = HeaderBoundsInViewport(FindRealizedTreeRow(window, "report02@example.com"), viewport);
            Assert.True(Math.Abs(headerAfterSpace.Top - expectedUpperThird) <= 30,
                $"Expected Space on active Favorite in upper third ({expectedUpperThird:F1}), got Top={headerAfterSpace.Top:F1}.");
            Assert.Same(report02Fav, FocusManager.GetFocusedElement(window));
            AssertNoteAndHistoryIntact("Unsaved secondary draft", expectUnsaved: true);

            // 4. Re-activating the already-open Person from Search re-expands collapsed path, frames comfortably, keeps unsaved draft, no duplicate history.
            CollapseRoot25Branch();
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.SearchQuery.Text = "report02@example.com";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "report02@example.com"));
            window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>().Single();
            WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchQuery.Text == "");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(FindRealizedTreeRow(window, "root25@example.com").IsExpanded);
            var report02RowAfterSearch = FindRealizedTreeRow(window, "report02@example.com");
            Assert.Same(report02RowAfterSearch, FocusManager.GetFocusedElement(window));
            var headerAfterSearch = HeaderBoundsInViewport(report02RowAfterSearch, viewport);
            Assert.True(Math.Abs(headerAfterSearch.Top - expectedUpperThird) <= 30,
                $"Expected Search re-activation in upper third ({expectedUpperThird:F1}), got Top={headerAfterSearch.Top:F1}.");
            AssertNoteAndHistoryIntact("Unsaved secondary draft", expectUnsaved: true);

            // 5. Clicking FavoriteDragHandle on already-selected or non-selected Favorite never activates, re-expands, or scrolls.
            CollapseRoot25Branch();
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            var activeHandle = WpfTestHost.VisualDescendants(report02Fav).OfType<Thumb>()
                .Single(t => AutomationProperties.GetAutomationId(t) == "FavoriteDragHandle");
            var activeHandleGlyph = WpfTestHost.VisualDescendants(activeHandle).OfType<TextBlock>().First();
            var activeHandleDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            activeHandleGlyph.RaiseEvent(activeHandleDown);
            activeHandleGlyph.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseUpEvent
            });
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(activeHandleDown.Handled);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal("report02@example.com", window.Email.Text);

            var root49Fav = FindFavoriteRow(window, "root49@example.com");
            var otherHandle = WpfTestHost.VisualDescendants(root49Fav).OfType<Thumb>()
                .Single(t => AutomationProperties.GetAutomationId(t) == "FavoriteDragHandle");
            var otherHandleDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            otherHandle.RaiseEvent(otherHandleDown);
            otherHandle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseUpEvent
            });
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(otherHandleDown.Handled);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal("report02@example.com", window.Email.Text);

            // 6. Clean secondary note view (no unsaved draft) is also preserved on active Favorite re-selection.
            model.DiscardUnsavedChanges(secondaryId);
            window.PersonNotes.OpenNote(secondaryId);
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(model.CanSafelyClose);

            labelOutsideHandle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(FindRealizedTreeRow(window, "root25@example.com").IsExpanded);
            var headerAfterCleanClick = HeaderBoundsInViewport(FindRealizedTreeRow(window, "report02@example.com"), viewport);
            Assert.True(Math.Abs(headerAfterCleanClick.Top - expectedUpperThird) <= 30,
                $"Expected clean-note active Favorite re-click in upper third ({expectedUpperThird:F1}), got Top={headerAfterCleanClick.Top:F1}.");
            AssertNoteAndHistoryIntact("Saved secondary body", expectUnsaved: false);

            // 7. Confirm zero consecutive duplicate history entries were recorded (Back goes straight to root00; Forward -> report02 -> root49).
            WpfTestHost.Click(window.PersonBackButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root00@example.com", window.Email.Text);
            WpfTestHost.Click(window.PersonForwardButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("report02@example.com", window.Email.Text);
            WpfTestHost.Click(window.PersonForwardButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root49@example.com", window.Email.Text);
            Assert.False(model.CanNavigateForward);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Archived_person_reveal_from_favorites_and_manager_link_enables_and_retains_archived_list_frames_comfortably_and_never_inserts_into_tree() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-arch-parity");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 20; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"active{i:00}@example.com",
                ["displayName"] = $"Active {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = i is 0 or 15
            });
        }
        for (var a = 0; a < 30; a++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"arch{a:00}@example.com",
                ["displayName"] = $"Archived {a:00}",
                ["managerEmail"] = a == 5 ? "arch22@example.com" : null,
                ["archived"] = true,
                ["isFavorite"] = a is 0 or 5 or 15 or 16 or 29
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98100000-0000-4000-8000-000000000004",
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

            var model = WpfTestHost.ModelOf(window);
            Assert.NotEqual(true, window.ShowArchivedPeople.IsChecked);
            Assert.False(model.PeopleNavigation.ArchivedPeopleVisible);
            Assert.Equal(Visibility.Collapsed, window.ArchivedPeoplePanel.Visibility);

            ListBoxItem FindArchivedRow(string email)
            {
                var item = window.ArchivedPeopleList.Items.Cast<PersonProfile>()
                    .Single(p => p.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
                return Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(item));
            }

            // 1. Selecting an off-screen Archived Favorite checks ShowArchivedPeople synchronously, reveals & frames in upper third, keeps focus on FavoritesList.
            var arch15Fav = FindFavoriteRow(window, "arch15@example.com");
            FocusManager.SetFocusedElement(window, arch15Fav);
            window.FavoritesList.SelectedItem = arch15Fav.DataContext;
            Assert.True(model.PeopleNavigation.ArchivedPeopleVisible);
            Assert.Equal(true, window.ShowArchivedPeople.IsChecked);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("arch15@example.com", window.Email.Text);
            Assert.True(model.GetRelationships("arch15@example.com")!.Person.Archived);
            Assert.Equal(Visibility.Visible, window.ArchivedPeoplePanel.Visibility);
            Assert.DoesNotContain(window.PeopleList.Items.OfType<ReportingNode>(),
                n => n.Person.Email.Equals("arch15@example.com", StringComparison.OrdinalIgnoreCase));
            Assert.Same(arch15Fav, FocusManager.GetFocusedElement(window));

            var archivedScroll = FindScrollViewer(window.ArchivedPeopleList);
            var archivedViewport = ViewportHostOf(window.ArchivedPeopleList, archivedScroll);
            var viewportHeight = archivedViewport.ActualHeight;
            Assert.True(viewportHeight > 120 && archivedScroll.ScrollableHeight > 0);
            var arch15Row = FindArchivedRow("arch15@example.com");
            Assert.True(arch15Row.IsSelected);
            var arch15Bounds = HeaderBoundsInViewport(arch15Row, archivedViewport);
            Assert.True(Math.Abs(arch15Bounds.Top - viewportHeight / 3.0) <= arch15Bounds.Height + 2,
                $"Expected Archived Favorite arch15 in upper third ({viewportHeight / 3.0:F1}), got Top={arch15Bounds.Top:F1}.");
            Assert.Equal(0, archivedScroll.HorizontalOffset);

            // 2. Archived Favorite already inside comfort band leaves ArchivedPeopleList stationary.
            var margin = Math.Min(56.0, viewportHeight * 0.20);
            var arch16Before = HeaderBoundsInViewport(FindArchivedRow("arch16@example.com"), archivedViewport);
            Assert.True(arch16Before.Top >= margin && arch16Before.Bottom <= viewportHeight - margin,
                $"Precondition: arch16 should sit in comfort band [{margin:F1}, {viewportHeight - margin:F1}], got {arch16Before}.");
            var offsetBeforeComfort = archivedScroll.VerticalOffset;

            var arch16Fav = FindFavoriteRow(window, "arch16@example.com");
            FocusManager.SetFocusedElement(window, arch16Fav);
            window.FavoritesList.SelectedItem = arch16Fav.DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(offsetBeforeComfort, archivedScroll.VerticalOffset);
            Assert.Same(arch16Fav, FocusManager.GetFocusedElement(window));

            // 3. Top and bottom clamping in ArchivedPeopleList via Favorites.
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "arch00@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(0, archivedScroll.VerticalOffset);

            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "arch29@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(Math.Abs(archivedScroll.VerticalOffset - archivedScroll.ScrollableHeight) <= 1);
            Assert.Equal(true, window.ShowArchivedPeople.IsChecked);

            // 4. Re-selecting already-selected Archived Favorite after unchecking ShowArchivedPeople re-enables and reveals.
            window.FavoritesList.SelectedItem = arch15Fav.DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ShowArchivedPeople.IsChecked = false;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Collapsed, window.ArchivedPeoplePanel.Visibility);

            var arch15Label = WpfTestHost.VisualDescendants(arch15Fav).OfType<TextBlock>()
                .First(t => t.Text == "Archived 15");
            FocusManager.SetFocusedElement(window, arch15Fav);
            arch15Label.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(true, window.ShowArchivedPeople.IsChecked);
            Assert.Equal(Visibility.Visible, window.ArchivedPeoplePanel.Visibility);
            Assert.True(FindArchivedRow("arch15@example.com").IsSelected);
            var arch15ReBounds = HeaderBoundsInViewport(FindArchivedRow("arch15@example.com"), archivedViewport);
            Assert.True(Math.Abs(arch15ReBounds.Top - viewportHeight / 3.0) <= arch15ReBounds.Height + 2);
            Assert.Same(arch15Fav, FocusManager.GetFocusedElement(window));

            // 5. ShowArchivedPeople remains checked after subsequently selecting a current Person.
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "active00@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("active00@example.com", window.Email.Text);
            Assert.Equal(true, window.ShowArchivedPeople.IsChecked);
            Assert.Equal(Visibility.Visible, window.ArchivedPeoplePanel.Visibility);

            // 6. Archived Manager link (arch05 -> arch22): checks & retains ShowArchivedPeople, reveals & frames arch22 in ArchivedPeopleList, never inserts into tree, preserves focus outside PeoplePanel.
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "arch05@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            window.ShowArchivedPeople.IsChecked = false;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Collapsed, window.ArchivedPeoplePanel.Visibility);
            Assert.True(window.Manager.IsEnabled);

            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            WpfTestHost.Click(window.Manager);
            Assert.True(model.PeopleNavigation.ArchivedPeopleVisible);
            Assert.Equal(true, window.ShowArchivedPeople.IsChecked);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("arch22@example.com", window.Email.Text);
            Assert.True(model.GetRelationships("arch22@example.com")!.Person.Archived);
            Assert.Equal(Visibility.Visible, window.ArchivedPeoplePanel.Visibility);
            Assert.DoesNotContain(window.PeopleList.Items.OfType<ReportingNode>(),
                n => n.Person.Email.Equals("arch22@example.com", StringComparison.OrdinalIgnoreCase));
            var arch22Row = FindArchivedRow("arch22@example.com");
            Assert.True(arch22Row.IsSelected);
            var arch22Bounds = HeaderBoundsInViewport(arch22Row, archivedViewport);
            Assert.True(Math.Abs(arch22Bounds.Top - viewportHeight / 3.0) <= arch22Bounds.Height + 2,
                $"Expected Archived Manager arch22 in upper third ({viewportHeight / 3.0:F1}), got Top={arch22Bounds.Top:F1}.");
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));

            // Still checked after switching back to a current Person.
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "active15@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(true, window.ShowArchivedPeople.IsChecked);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Compact_layout_defers_reveal_for_favorites_manager_direct_reports_and_inherited_team_note_owner_until_people_opens_or_widens() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-compact-defer");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 50; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = i is 0 or 25
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l1-{i:00}@example.com",
                ["displayName"] = $"Level1 {i:00}",
                ["managerEmail"] = "root25@example.com"
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l2-{i:00}@example.com",
                ["displayName"] = $"Level2 {i:00}",
                ["managerEmail"] = "l1-05@example.com",
                ["isFavorite"] = i == 3
            });
        }
        for (var a = 0; a < 25; a++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"arch{a:00}@example.com",
                ["displayName"] = $"Archived {a:00}",
                ["managerEmail"] = null,
                ["archived"] = true,
                ["isFavorite"] = a == 15
            });
        }
        Guid root25TeamNoteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98100000-0000-4000-8000-000000000005",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed => root25TeamNoteId = seed.CreateTeamNote("root25@example.com", "Compact team note", "Body")!.Id);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);

            // Anchor at root00 (offset 0) before entering compact mode.
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "root00@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(0, scroll.VerticalOffset);

            // 1. Compact overlay Favorite selection dismisses overlay, focuses Email, and defers upper-third reveal until People reopens.
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.OpenPeopleButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);

            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "root25@example.com").DataContext;
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var compactViewportHeight = viewport.ActualHeight;
            var root25CompactHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(root25CompactHeader.Top - compactViewportHeight / 3.0) <= 30,
                $"Expected deferred compact Favorite reveal of root25 in upper third ({compactViewportHeight / 3.0:F1}), got Top={root25CompactHeader.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 2. Re-clicking already-selected Favorite in compact overlay after collapsing/scrolling dismisses overlay, focuses Email, and reveals on widen.
            var root25RowInOverlay = FindRealizedTreeRow(window, "root25@example.com");
            MainWindow.CollapseSubtreeCommand.Execute("root25@example.com", root25RowInOverlay);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 700, 500);

            var root25Fav = FindFavoriteRow(window, "root25@example.com");
            var root25Label = WpfTestHost.VisualDescendants(root25Fav).OfType<TextBlock>()
                .First(t => t.Text == "Root 25");
            var reclickArgs = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            root25Label.RaiseEvent(reclickArgs);
            Assert.True(reclickArgs.Handled);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(FindRealizedTreeRow(window, "root25@example.com").IsExpanded);
            var root25WideHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(root25WideHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected compact re-click reveal on widen in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={root25WideHeader.Top:F1}.");

            // 3. Compact Archived Favorite dismisses overlay, focuses Email, checks ShowArchivedPeople, and reveals in ArchivedPeopleList on widen.
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.NotEqual(true, window.ShowArchivedPeople.IsChecked);

            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "arch15@example.com").DataContext;
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("arch15@example.com", window.Email.Text);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Equal(true, window.ShowArchivedPeople.IsChecked);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.ArchivedPeoplePanel.Visibility);
            var archivedScroll = FindScrollViewer(window.ArchivedPeopleList);
            var archivedViewport = ViewportHostOf(window.ArchivedPeopleList, archivedScroll);
            var arch15Item = window.ArchivedPeopleList.Items.Cast<PersonProfile>().Single(p => p.Email == "arch15@example.com");
            var arch15Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch15Item));
            Assert.True(arch15Row.IsSelected);
            var arch15Bounds = HeaderBoundsInViewport(arch15Row, archivedViewport);
            Assert.True(Math.Abs(arch15Bounds.Top - archivedViewport.ActualHeight / 3.0) <= arch15Bounds.Height + 2,
                $"Expected compact deferred Archived Favorite reveal in upper third ({archivedViewport.ActualHeight / 3.0:F1}), got Top={arch15Bounds.Top:F1}.");

            // Reset archived panel closed so reporting-tree viewport has full height for remaining compact checks.
            window.ShowArchivedPeople.IsChecked = false;
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "l2-03@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            // 4. Compact Manager link (overlay closed) defers reveal until People opens.
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.Manager);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("l1-05@example.com", window.Email.Text);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var l1CompactHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "l1-05@example.com"), viewport);
            Assert.True(Math.Abs(l1CompactHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected compact deferred Manager reveal of l1-05 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={l1CompactHeader.Top:F1}.");

            // 5. Compact Direct reports list (overlay closed) defers reveal until widen.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.PeopleDismissSurface);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.ReportsSection.Visibility);
            window.ReportsList.SelectedItem = window.ReportsList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "l2-03@example.com");
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("l2-03@example.com", window.Email.Text);

            await LayoutAndSettleAsync(window, 1100, 900);
            var l2WideHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "l2-03@example.com"), viewport);
            Assert.True(Math.Abs(l2WideHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected compact deferred Direct reports reveal of l2-03 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={l2WideHeader.Top:F1}.");

            // 6. Compact inherited Team-note owner link (overlay closed) defers reveal until People opens.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            await LayoutAndSettleAsync(window, 700, 500);
            window.TeamNotes.CurrentTeamContext.IsExpanded = true;
            await LayoutAndSettleAsync(window, 700, 500);
            var reviewOwner = window.TeamNotes.ReviewOwners.Children.OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "ReviewTeamNote-" + root25TeamNoteId);
            WpfTestHost.Click(reviewOwner);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var ownerCompactHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(ownerCompactHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected compact deferred Team-note owner reveal of root25 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={ownerCompactHeader.Top:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Active_search_stays_open_and_defers_reveal_for_manager_direct_reports_and_inherited_team_note_owner_while_manual_clear_restores_prior_offset() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-search-defer");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 50; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l1-{i:00}@example.com",
                ["displayName"] = $"Level1 {i:00}",
                ["managerEmail"] = "root25@example.com"
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l2-{i:00}@example.com",
                ["displayName"] = $"Level2 {i:00}",
                ["managerEmail"] = "l1-05@example.com"
            });
        }
        Guid root25TeamNoteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98100000-0000-4000-8000-000000000006",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed => root25TeamNoteId = seed.CreateTeamNote("root25@example.com", "Search defer note", "Body")!.Id);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var expectedUpperThird = viewport.ActualHeight / 3.0;

            async Task OpenViaSearchAsync(string email)
            {
                window.SearchQuery.Text = email;
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == email));
                window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>().Single();
                WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
                await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == email && window.SearchQuery.Text == "");
                await LayoutAndSettleAsync(window, 1100, 900);
            }

            await OpenViaSearchAsync("l2-03@example.com");

            // Establish a known non-zero browsing offset near the top (well away from root25/l1-05).
            scroll.ScrollToVerticalOffset(112);
            await LayoutAndSettleAsync(window, 1100, 900);
            var priorOffset = scroll.VerticalOffset;
            Assert.True(priorOffset > 80 && priorOffset < 200);

            // 1. Manual search clear with highlight-only movement (no pending indirect navigation) restores priorOffset.
            window.SearchQuery.Text = "root0";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count >= 5);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("l2-03@example.com", window.Email.Text);

            WpfTestHost.Click(window.ClearSearchButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(priorOffset, scroll.VerticalOffset);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));

            // 2. Manager link while search is open keeps search open and defers reveal until search clears.
            window.SearchQuery.Text = "root0";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count >= 5);
            await LayoutAndSettleAsync(window, 1100, 900);

            WpfTestHost.Click(window.Manager);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("l1-05@example.com", window.Email.Text);
            Assert.Equal("root0", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.BrowsingPanel.Visibility);

            WpfTestHost.Click(window.ClearSearchButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.BrowsingPanel.Visibility);
            Assert.NotEqual(priorOffset, scroll.VerticalOffset);
            var l1Header = HeaderBoundsInViewport(FindRealizedTreeRow(window, "l1-05@example.com"), viewport);
            Assert.True(Math.Abs(l1Header.Top - expectedUpperThird) <= 30,
                $"Expected deferred Manager reveal after search clear in upper third ({expectedUpperThird:F1}), got Top={l1Header.Top:F1}.");
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));

            // 3. Direct reports list while search is open keeps search open and defers reveal until search clears.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.SearchQuery.Text = "root0";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count >= 5);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.ReportsSection.Visibility);

            window.ReportsList.SelectedItem = window.ReportsList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "l2-03@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("l2-03@example.com", window.Email.Text);
            Assert.Equal("root0", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);

            window.SearchQuery.Clear();
            await LayoutAndSettleAsync(window, 1100, 900);
            var l2Header = HeaderBoundsInViewport(FindRealizedTreeRow(window, "l2-03@example.com"), viewport);
            Assert.True(Math.Abs(l2Header.Top - expectedUpperThird) <= 30,
                $"Expected deferred Direct reports reveal after search clear in upper third ({expectedUpperThird:F1}), got Top={l2Header.Top:F1}.");

            // 4. Inherited Team-note owner link while search is open keeps search open and defers reveal until search clears.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.SearchQuery.Text = "root0";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count >= 5);
            await LayoutAndSettleAsync(window, 1100, 900);

            window.TeamNotes.CurrentTeamContext.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1100, 900);
            var ownerLink = window.TeamNotes.ReviewOwners.Children.OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "ReviewTeamNote-" + root25TeamNoteId);
            WpfTestHost.Click(ownerLink);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.Equal("root0", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);

            window.SearchQuery.Clear();
            await LayoutAndSettleAsync(window, 1100, 900);
            var root25Header = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(root25Header.Top - expectedUpperThird) <= 30,
                $"Expected deferred Team-note owner reveal after search clear in upper third ({expectedUpperThird:F1}), got Top={root25Header.Top:F1}.");

            // 5. Subsequent manual search clear without pending navigation restores the settled root25 offset.
            var settledOffset = scroll.VerticalOffset;
            window.SearchQuery.Text = "root0";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count >= 5);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
            await LayoutAndSettleAsync(window, 1100, 900);
            window.SearchQuery.Clear();
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(settledOffset, scroll.VerticalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    private class NavigationBlockProxy : DispatchProxy
    {
        public IApplicationWorkflow Inner { get; set; } = null!;
        public bool BlockNavigation { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == "get_CanNavigatePeople" && BlockNavigation)
                return false;
            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    [Fact]
    public Task Rejected_or_blocked_navigation_and_non_activating_search_highlight_leave_selection_query_overlay_drafts_and_scroll_untouched() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-rejected");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 50; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = i is 0 or 49
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l1-{i:00}@example.com",
                ["displayName"] = $"Level1 {i:00}",
                ["managerEmail"] = "root25@example.com",
                ["isFavorite"] = i == 5
            });
        }
        for (var i = 0; i < 8; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l2-{i:00}@example.com",
                ["displayName"] = $"Level2 {i:00}",
                ["managerEmail"] = "l1-05@example.com",
                ["isFavorite"] = i == 3
            });
        }
        Guid root25TeamNoteId = Guid.Empty;
        Guid l1NoteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98100000-0000-4000-8000-000000000007",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed =>
        {
            root25TeamNoteId = seed.CreateTeamNote("root25@example.com", "Blocked team note", "Body")!.Id;
            l1NoteId = seed.CreatePersonNote("l1-05@example.com", "L1 ongoing", "Saved body")!.Id;
        });

        var proxy = DispatchProxy.Create<IApplicationWorkflow, NavigationBlockProxy>();
        var gate = (NavigationBlockProxy)(object)proxy;
        gate.Inner = ApplicationWorkflow.CreateFileBacked();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: proxy,
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var model = WpfTestHost.ModelOf(window);
            var scroll = FindScrollViewer(window.PeopleList);

            // Open l1-05, create an unsaved Person note draft, and anchor PeopleList at a distinct non-zero offset (84).
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "l1-05@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("l1-05@example.com", window.Email.Text);

            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            window.PersonNotes.MarkdownEditor.Text = "Retained draft during blocked nav";
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.False(model.CanSafelyClose);

            scroll.ScrollToVerticalOffset(84);
            await LayoutAndSettleAsync(window, 1100, 900);
            var anchoredOffset = scroll.VerticalOffset;
            Assert.True(anchoredOffset > 50 && anchoredOffset < 150);

            void AssertDraftAndSelectionUntouched(string expectedQuery)
            {
                Assert.Equal("l1-05@example.com", window.Email.Text);
                Assert.Equal(expectedQuery, window.SearchQuery.Text);
                Assert.Equal(l1NoteId, model.PersonNotesView.SelectedNote?.Id);
                Assert.True(model.PersonNotesView.IsEditing);
                Assert.Equal("Retained draft during blocked nav", window.PersonNotes.MarkdownEditor.Text);
                Assert.False(model.CanSafelyClose);
            }

            // Block navigation through the workflow boundary.
            gate.BlockNavigation = true;

            // 1. Rejected Favorite selection in wide mode rolls back FavoritesList selection and keeps scroll/draft untouched.
            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "root49@example.com").DataContext;
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("");
            Assert.Equal(anchoredOffset, scroll.VerticalOffset);
            Assert.Equal(FindFavoriteRow(window, "l1-05@example.com").DataContext, window.FavoritesList.SelectedItem);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);

            // 2. Rejected Manager link keeps selection, draft, and scroll untouched.
            WpfTestHost.Click(window.Manager);
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("");
            Assert.Equal(anchoredOffset, scroll.VerticalOffset);

            // 3. Rejected Direct reports list, Search activation, and inherited Team-note owner while search is open keep query, selection, and draft untouched, and leave no pending reveal.
            window.SearchQuery.Text = "root49@example.com";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "root49@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal(Visibility.Visible, window.ReportsSection.Visibility);
            window.ReportsList.SelectedItem = window.ReportsList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "l2-03@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("root49@example.com");
            Assert.Null(window.ReportsList.SelectedItem);
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);

            window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>().Single();
            WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("root49@example.com");
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);

            window.TeamNotes.CurrentTeamContext.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1100, 900);
            var reviewOwner = window.TeamNotes.ReviewOwners.Children.OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "ReviewTeamNote-" + root25TeamNoteId);
            WpfTestHost.Click(reviewOwner);
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("root49@example.com");
            Assert.Equal(Visibility.Visible, window.SearchPanel.Visibility);

            // Clearing search after rejected navigations restores anchoredOffset (no stray pending reveal).
            window.SearchQuery.Clear();
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("");
            Assert.Equal(anchoredOffset, scroll.VerticalOffset);

            // 4. Rejected Favorite and rejected Search in compact overlay leave overlay open, query intact, draft intact, and scroll untouched.
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);

            window.FavoritesList.SelectedItem = FindFavoriteRow(window, "root49@example.com").DataContext;
            await LayoutAndSettleAsync(window, 700, 500);
            AssertDraftAndSelectionUntouched("");
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            Assert.Equal(anchoredOffset, scroll.VerticalOffset);
            Assert.Equal(FindFavoriteRow(window, "l1-05@example.com").DataContext, window.FavoritesList.SelectedItem);

            window.SearchQuery.Text = "root49@example.com";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "root49@example.com"));
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
            await LayoutAndSettleAsync(window, 700, 500);
            AssertDraftAndSelectionUntouched("root49@example.com");
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);

            // 5. Non-activating search highlighting (Up/Down and ListBox selection without Enter/click) leaves selection, drafts, and scroll untouched.
            gate.BlockNavigation = false;
            window.SearchQuery.Clear();
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(anchoredOffset, scroll.VerticalOffset);

            window.SearchQuery.Text = "root";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count >= 10);
            await LayoutAndSettleAsync(window, 1100, 900);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Up);
            window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>()
                .First(r => r.Person.Email == "root49@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("root");

            window.SearchQuery.Clear();
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("");
            Assert.Equal(anchoredOffset, scroll.VerticalOffset);

            // 6. Unavailable destination (Manager.Tag pointing to missing Person) shows notice and leaves everything untouched.
            window.Manager.Tag = "missing-manager@example.com";
            WpfTestHost.Click(window.Manager);
            await LayoutAndSettleAsync(window, 1100, 900);
            AssertDraftAndSelectionUntouched("");
            Assert.Equal(anchoredOffset, scroll.VerticalOffset);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
        }
        finally
        {
            gate.BlockNavigation = false;
            WpfTestHost.ModelOf(window).DiscardUnsavedChanges(l1NoteId);
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
