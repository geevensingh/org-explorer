using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OrgExplorer.Workflow;
using Xunit;
using static OrgExplorer.Desktop.Tests.SelectionRevealTestSupport;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class SelectionRevealTests(WpfStaFixture sta)
{
    private static string BuildTallReportingWorkspaceJson(int rootCount = 50, int expandedManagerIndex = 25, int directReportCount = 12)
    {
        var people = new JsonArray();
        for (var i = 0; i < rootCount; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null
            });
        }
        var managerEmail = $"root{expandedManagerIndex:00}@example.com";
        for (var r = 0; r < directReportCount; r++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"report{r:00}@example.com",
                ["displayName"] = $"Report {r:00}",
                ["managerEmail"] = managerEmail
            });
        }
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000001",
            observedAt = "2026-11-01T17:00:00Z",
            people
        });
    }

    [Fact]
    public Task Search_reveal_frames_offscreen_and_margin_headers_in_upper_third_and_keeps_comfort_band_stationary() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-upper-third");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildTallReportingWorkspaceJson());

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
            Assert.True(viewportHeight >= 400, $"Expected tall viewport for upper-third test, got {viewportHeight}.");
            Assert.True(scroll.ScrollableHeight > 0);

            // Start at top so root25 (a manager with 12 direct reports) is completely off-screen.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            await ActivateSearchAsync(window, "root25@example.com", "root25@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            var managerRow = FindRealizedTreeRow(window, "root25@example.com");
            Assert.True(managerRow.IsExpanded);
            Assert.True(managerRow.IsSelected);
            Assert.Same(managerRow, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);

            var managerHeader = HeaderBoundsInViewport(managerRow, viewport);
            var expectedUpperThird = viewportHeight / 3.0;
            Assert.True(managerHeader.Height <= 34, $"Expected header-only height, got {managerHeader.Height}.");
            Assert.True(
                Math.Abs(managerHeader.Top - expectedUpperThird) <= 30,
                $"Expected off-screen manager header near upper third ({expectedUpperThird:F1} DIP), got Top={managerHeader.Top:F1}, Bottom={managerHeader.Bottom:F1}, Viewport={viewportHeight:F1}, ScrollViewport={scroll.ViewportHeight:F1}, Extent={scroll.ExtentHeight:F1}, Offset={scroll.VerticalOffset:F1}.");

            // A row already completely inside the comfort band [56, viewportHeight - 56] stays stationary.
            var offsetBeforeComfortReveal = scroll.VerticalOffset;
            var comfortableReport = FindRealizedTreeRow(window, "report02@example.com");
            var comfortableHeaderBefore = HeaderBoundsInViewport(comfortableReport, viewport);
            Assert.True(comfortableHeaderBefore.Top >= 56 && comfortableHeaderBefore.Bottom <= viewportHeight - 56,
                $"Precondition: report02 should start in comfort band, got {comfortableHeaderBefore} in viewport {viewportHeight}.");

            await ActivateSearchAsync(window, "report02@example.com", "report02@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(offsetBeforeComfortReveal, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            // Find a realized row currently sitting inside the top comfort margin (0 <= Top < 56) and activate it.
            var topMarginRow = WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
                .Select(item => (Item: item, Email: (item.DataContext as ReportingNode)?.Person.Email, Bounds: HeaderBoundsInViewport(item, viewport)))
                .First(entry => entry.Email is not null && entry.Bounds.Top >= 0 && entry.Bounds.Top < 56);
            await ActivateSearchAsync(window, topMarginRow.Email!, topMarginRow.Email!);
            await LayoutAndSettleAsync(window, 1100, 900);

            var topMarginAfter = HeaderBoundsInViewport(FindRealizedTreeRow(window, topMarginRow.Email!), viewport);
            Assert.True(
                Math.Abs(topMarginAfter.Top - expectedUpperThird) <= 30,
                $"Expected top-margin row '{topMarginRow.Email}' to re-frame in upper third ({expectedUpperThird:F1}), got Top={topMarginAfter.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // Find a realized row currently sitting inside the bottom comfort margin (Bottom > viewportHeight - 56 && Bottom <= viewportHeight) and activate it.
            var bottomMarginRow = WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
                .Select(item => (Item: item, Email: (item.DataContext as ReportingNode)?.Person.Email, Bounds: HeaderBoundsInViewport(item, viewport)))
                .First(entry => entry.Email is not null && entry.Bounds.Bottom > viewportHeight - 56 && entry.Bounds.Bottom <= viewportHeight + 1);
            await ActivateSearchAsync(window, bottomMarginRow.Email!, bottomMarginRow.Email!);
            await LayoutAndSettleAsync(window, 1100, 900);

            var bottomMarginAfter = HeaderBoundsInViewport(FindRealizedTreeRow(window, bottomMarginRow.Email!), viewport);
            Assert.True(
                Math.Abs(bottomMarginAfter.Top - expectedUpperThird) <= 30,
                $"Expected bottom-margin row '{bottomMarginRow.Email}' to re-frame in upper third ({expectedUpperThird:F1}), got Top={bottomMarginAfter.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Short_viewport_caps_comfort_margin_at_twenty_percent_and_clamps_top_bottom_and_clipped_headers() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-short-clamp");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 40; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = i < 4
            });
        }
        for (var a = 0; a < 4; a++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"arch{a:00}@example.com",
                ["displayName"] = $"Archived {a:00}",
                ["managerEmail"] = null,
                ["archived"] = true
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000002",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1000, 620);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            window.ArchivedPeopleDisclosure.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1000, 620);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var viewportHeight = viewport.ActualHeight;
            Assert.True(viewportHeight > 80 && viewportHeight < 250,
                $"Expected short reporting-tree viewport (<250 DIP) with Favorites and Archived open, got {viewportHeight:F1}.");
            var cappedMargin = viewportHeight * 0.20;
            Assert.True(cappedMargin < 50, $"Expected 20% capped margin well below 56 DIP, got {cappedMargin:F1}.");

            // Position root20 so its header Top sits strictly between cappedMargin (20%) and 56 DIP.
            // First reveal root20 so it's realized, then scroll precisely so root20 sits at cappedMargin + 6 DIP.
            await ActivateSearchAsync(window, "root20@example.com", "root20@example.com");
            await LayoutAndSettleAsync(window, 1000, 620);
            var root20Header = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root20@example.com"), viewport);
            var desiredInsideCappedBand = cappedMargin + 6;
            Assert.True(desiredInsideCappedBand < 54 && desiredInsideCappedBand + root20Header.Height <= viewportHeight - cappedMargin,
                $"Precondition failed: desiredTop={desiredInsideCappedBand:F1}, h={root20Header.Height:F1}, vp={viewportHeight:F1}.");
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root20Header.Top - desiredInsideCappedBand), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1000, 620);

            var beforeShortBandOffset = scroll.VerticalOffset;
            var root20Before = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root20@example.com"), viewport);
            Assert.True(root20Before.Top >= cappedMargin && root20Before.Top < 56 && root20Before.Bottom <= viewportHeight - cappedMargin,
                $"Precondition: root20 must sit inside 20%-capped comfort band but inside uncapped 56-DIP zone; got {root20Before}, margin={cappedMargin:F1}.");

            // Re-activating root20 via Search must leave scroll stationary because it is inside the 20%-capped comfort band.
            await ActivateSearchAsync(window, "root20@example.com", "root20@example.com");
            await LayoutAndSettleAsync(window, 1000, 620);
            Assert.Equal(beforeShortBandOffset, scroll.VerticalOffset);

            // Now position root20 partially clipped at the top edge (Top = -12) and activate -> must scroll to upper third.
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root20Before.Top - (-12)), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1000, 620);
            var clippedBefore = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root20@example.com"), viewport);
            Assert.True(clippedBefore.Top < 0 && clippedBefore.Bottom > 0, $"Precondition: expected top-clipped row, got {clippedBefore}.");

            await ActivateSearchAsync(window, "root20@example.com", "root20@example.com");
            await LayoutAndSettleAsync(window, 1000, 620);
            var clippedAfter = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root20@example.com"), viewport);
            Assert.True(Math.Abs(clippedAfter.Top - viewportHeight / 3.0) <= 2,
                $"Expected clipped header framed at upper third ({viewportHeight / 3.0:F1}), got Top={clippedAfter.Top:F1}.");

            // Top boundary clamp: root00 clamps cleanly to 0 without negative offset.
            await ActivateSearchAsync(window, "root00@example.com", "root00@example.com");
            await LayoutAndSettleAsync(window, 1000, 620);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
            var firstHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root00@example.com"), viewport);
            Assert.True(firstHeader.Top >= -0.5 && firstHeader.Top <= 2, $"Expected root00 at top edge, got {firstHeader}.");

            // Bottom boundary clamp: root39 clamps cleanly to ScrollableHeight without overscroll.
            await ActivateSearchAsync(window, "root39@example.com", "root39@example.com");
            await LayoutAndSettleAsync(window, 1000, 620);
            Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1,
                $"Expected root39 clamped to ScrollableHeight ({scroll.ScrollableHeight:F1}), got {scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            var lastHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root39@example.com"), viewport);
            Assert.True(lastHeader.Top >= 0 && lastHeader.Bottom <= viewportHeight + 1,
                $"Expected root39 visible at bottom bound, got {lastHeader} in {viewportHeight:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Deep_virtualized_tree_reveal_handles_nested_realization_and_superseding_search_without_stale_offset() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-deep-race");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 30; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"branch{i:00}@example.com",
                ["displayName"] = $"Branch {i:00}",
                ["managerEmail"] = null
            });
        }
        // Build a 4-level deep collapsed chain under branch18 with siblings at each level.
        for (var l1 = 0; l1 < 8; l1++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l1-{l1:00}@example.com",
                ["displayName"] = $"Level1 {l1:00}",
                ["managerEmail"] = "branch18@example.com"
            });
        }
        for (var l2 = 0; l2 < 8; l2++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l2-{l2:00}@example.com",
                ["displayName"] = $"Level2 {l2:00}",
                ["managerEmail"] = "l1-05@example.com"
            });
        }
        for (var l3 = 0; l3 < 8; l3++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"l3-{l3:00}@example.com",
                ["displayName"] = $"Level3 {l3:00}",
                ["managerEmail"] = "l2-05@example.com"
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000003",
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
            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var viewportHeight = viewport.ActualHeight;

            // Rapidly activate branch02 then immediately supersede with deep leaf l3-04 before branch02's reveal settles.
            await ActivateSearchAsync(window, "branch02@example.com", "branch02@example.com");
            await ActivateSearchAsync(window, "l3-04@example.com", "l3-04@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            var leafRow = FindRealizedTreeRow(window, "l3-04@example.com");
            Assert.True(leafRow.IsSelected);
            Assert.Same(leafRow, FocusManager.GetFocusedElement(window));
            var leafHeader = HeaderBoundsInViewport(leafRow, viewport);
            Assert.True(Math.Abs(leafHeader.Top - viewportHeight / 3.0) <= 30,
                $"Expected deep virtualized leaf header in upper third ({viewportHeight / 3.0:F1}), got Top={leafHeader.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);
            Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - scroll.VerticalOffset) < 1,
                $"Expected settled BrowseOffset ({model.PeopleNavigation.BrowseOffset:F1}) to match scroll ({scroll.VerticalOffset:F1}).");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Archived_people_reveal_frames_upper_third_keeps_comfort_band_stationary_and_clamps_bounds() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-archived");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray
        {
            new JsonObject { ["email"] = "active00@example.com", ["displayName"] = "Active 00", ["managerEmail"] = null },
            new JsonObject { ["email"] = "active01@example.com", ["displayName"] = "Active 01", ["managerEmail"] = null }
        };
        for (var i = 0; i < 30; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"arch{i:00}@example.com",
                ["displayName"] = $"Archived {i:00}",
                ["managerEmail"] = null,
                ["archived"] = true
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000004",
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

            Assert.False(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Equal(Visibility.Visible, window.ArchivedPeopleSection.Visibility);

            // Search-activate an off-screen archived person (arch15 of 30) while Archived disclosure was collapsed.
            await ActivateSearchAsync(window, "arch15@example.com", "arch15@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
            Assert.Equal(Visibility.Visible, window.ArchivedPeopleSection.Visibility);
            Assert.DoesNotContain(window.PeopleList.Items.OfType<ReportingNode>(),
                n => n.Person.Email.Equals("arch15@example.com", StringComparison.OrdinalIgnoreCase));

            var archivedScroll = FindScrollViewer(window.ArchivedPeopleList);
            var archivedViewport = ViewportHostOf(window.ArchivedPeopleList, archivedScroll);
            var viewportHeight = archivedViewport.ActualHeight;
            Assert.True(viewportHeight > 120 && archivedScroll.ScrollableHeight > 0,
                $"Expected scrollable ArchivedPeopleList, got viewport={viewportHeight:F1}, scrollable={archivedScroll.ScrollableHeight:F1}.");

            var arch15Item = window.ArchivedPeopleList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "arch15@example.com");
            var arch15Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch15Item));
            Assert.True(arch15Row.IsSelected);
            Assert.Same(arch15Row, FocusManager.GetFocusedElement(window));

            var arch15Bounds = HeaderBoundsInViewport(arch15Row, archivedViewport);
            var expectedUpperThird = viewportHeight / 3.0;
            Assert.True(Math.Abs(arch15Bounds.Top - expectedUpperThird) <= arch15Bounds.Height + 2,
                $"Expected arch15 in upper third ({expectedUpperThird:F1}), got Top={arch15Bounds.Top:F1}, Height={arch15Bounds.Height:F1}, Viewport={viewportHeight:F1}, Offset={archivedScroll.VerticalOffset:F1}.");
            Assert.Equal(0, archivedScroll.HorizontalOffset);

            // An archived person already completely inside the comfort band stays stationary.
            var margin = Math.Min(56.0, viewportHeight * 0.20);
            var offsetBeforeComfort = archivedScroll.VerticalOffset;
            var arch16Item = window.ArchivedPeopleList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "arch16@example.com");
            var arch16Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch16Item));
            var arch16Before = HeaderBoundsInViewport(arch16Row, archivedViewport);
            Assert.True(arch16Before.Top >= margin && arch16Before.Bottom <= viewportHeight - margin,
                $"Precondition: arch16 should start in comfort band [{margin:F1}, {viewportHeight - margin:F1}], got {arch16Before}.");

            await ActivateSearchAsync(window, "arch16@example.com", "arch16@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(offsetBeforeComfort, archivedScroll.VerticalOffset);

            // Top clamp (arch00 -> 0) and bottom clamp (arch29 -> ScrollableHeight).
            await ActivateSearchAsync(window, "arch00@example.com", "arch00@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(0, archivedScroll.VerticalOffset);
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);

            await ActivateSearchAsync(window, "arch29@example.com", "arch29@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(Math.Abs(archivedScroll.VerticalOffset - archivedScroll.ScrollableHeight) <= 1,
                $"Expected arch29 clamped to ScrollableHeight ({archivedScroll.ScrollableHeight:F1}), got {archivedScroll.VerticalOffset:F1}.");
            var arch29Item = window.ArchivedPeopleList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "arch29@example.com");
            var arch29Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch29Item));
            var arch29Bounds = HeaderBoundsInViewport(arch29Row, archivedViewport);
            Assert.True(arch29Bounds.Top >= 0 && arch29Bounds.Bottom <= viewportHeight + 1,
                $"Expected arch29 visible at bottom bound, got {arch29Bounds} in {viewportHeight:F1}.");
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Startup_remembered_view_hierarchy_fallback_import_autoselection_and_compact_search_preserve_focus_and_frame_upper_third() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-startup-import");
        var rememberedFolder = Path.Combine(host.Root, "remembered");
        var fallbackFolder = Path.Combine(host.Root, "fallback");
        var importFolder = Path.Combine(host.Root, "empty-import");
        var batchFile = Path.Combine(host.Root, "batch.json");
        var tallJson = BuildTallReportingWorkspaceJson(rootCount: 50, expandedManagerIndex: 25, directReportCount: 12);
        File.WriteAllText(batchFile, tallJson);

        WpfTestHost.SeedWorkspace(rememberedFolder, tallJson, seed =>
        {
            var prefs = new WorkspaceSettings(Path.Combine(host.SettingsDirectory, "workspace-settings.json"));
            Assert.True(prefs.OpenWorkspace(seed, rememberedFolder));
            Assert.True(prefs.SetLastView(rememberedFolder, new RememberedView("root25@example.com", null, null, null)));
        });
        WpfTestHost.SeedWorkspace(fallbackFolder, tallJson);
        using (var empty = ApplicationWorkflow.CreateFileBacked())
            Assert.True(empty.OpenWorkspace(importFolder));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);

            // 1. Startup remembered view: frames root25 in upper third without stealing EndOpeningView focus from SearchQuery.
            await WpfTestHost.OpenWorkspaceAsync(window, choices, rememberedFolder);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var rememberedHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(rememberedHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected remembered view root25 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={rememberedHeader.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 2. Hierarchy fallback (root25 is the sole manager with >= 2 direct reports): frames root25 in upper third.
            await WpfTestHost.OpenWorkspaceAsync(window, choices, fallbackFolder);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            var fallbackHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(fallbackHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected hierarchy fallback root25 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={fallbackHeader.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 3. Accepted Import auto-selection on an initially empty Workspace: deferred while Import open, then upper-third on Back to people.
            await WpfTestHost.OpenWorkspaceAsync(window, choices, importFolder);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("", window.Email.Text);

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = batchFile;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "root25@example.com" && window.PreviewButton.IsEnabled);

            // Return from Import to People browsing via BackToPeople button.
            var backToPeople = WpfTestHost.LogicalDescendants(window.ImportPanel).OfType<Button>()
                .Single(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "BackToPeople");
            WpfTestHost.Click(backToPeople);
            await LayoutAndSettleAsync(window, 1100, 900);

            var importHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(importHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Import auto-selected root25 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={importHeader.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 4. Compact Search activation dismisses overlay to OpenPeopleButton and defers upper-third reveal until People opens.
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.OpenPeopleButton.Visibility);
            await ActivateSearchAsync(window, "root12@example.com", "root12@example.com");
            await LayoutAndSettleAsync(window, 700, 500);

            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.OpenPeopleButton, FocusManager.GetFocusedElement(window));

            // Widen to wide mode -> deferred reveal frames root12 in upper third.
            await LayoutAndSettleAsync(window, 1100, 900);
            var compactDeferredHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root12@example.com"), viewport);
            Assert.True(Math.Abs(compactDeferredHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected deferred compact reveal of root12 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={compactDeferredHeader.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task History_back_and_forward_preserve_wide_focus_fallback_when_hidden_or_disabled_and_frame_upper_third() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-history-focus");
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
        for (var r = 0; r < 6; r++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"report{r:00}@example.com",
                ["displayName"] = $"Report {r:00}",
                ["managerEmail"] = "root25@example.com"
            });
        }
        for (var a = 0; a < 25; a++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"arch{a:00}@example.com",
                ["displayName"] = $"Archived {a:00}",
                ["managerEmail"] = null,
                ["archived"] = true
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000005",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed =>
        {
            Assert.NotNull(seed.CreatePersonNote("root10@example.com", "Note 10", "Reading body 10"));
            Assert.NotNull(seed.CreatePersonNote("root30@example.com", "Note 30", "Reading body 30"));
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            // History visits: [0]=root25 -> [1]=root10 -> [2]=root30 -> [3]=arch15
            Assert.Equal("root25@example.com", window.Email.Text);
            await ActivateSearchAsync(window, "root10@example.com", "root10@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            await ActivateSearchAsync(window, "root30@example.com", "root30@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            await ActivateSearchAsync(window, "arch15@example.com", "arch15@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);

            // Scroll PeopleList away to the top so root30 is off-screen before Back.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            // 1. Toolbar Back button preserves focus on PersonBackButton when it remains enabled (arch15 -> root30).
            FocusManager.SetFocusedElement(window, window.PersonBackButton);
            WpfTestHost.Click(window.PersonBackButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root30@example.com", window.Email.Text);
            Assert.True(window.PersonBackButton.IsEnabled);
            Assert.Same(window.PersonBackButton, FocusManager.GetFocusedElement(window));
            var root30Header = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root30@example.com"), viewport);
            Assert.True(Math.Abs(root30Header.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Back to root30 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={root30Header.Top:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // 2. Alt+Left / Alt+Right preserves focus in Person workspace (ProfileHeading) while framing revisited row.
            FocusManager.SetFocusedElement(window, window.ProfileHeading);
            MainWindow.NavigatePersonBackCommand.Execute(null, window.ProfileHeading);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root10@example.com", window.Email.Text);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));
            var root10Header = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root10@example.com"), viewport);
            Assert.True(Math.Abs(root10Header.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected Alt+Left to root10 in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={root10Header.Top:F1}.");

            MainWindow.NavigatePersonForwardCommand.Execute(null, window.ProfileHeading);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root30@example.com", window.Email.Text);
            Assert.Same(window.ProfileHeading, FocusManager.GetFocusedElement(window));

            // 3. Mouse XButton1 / XButton2 preserves focus on PersonNotes.NoteReading.
            FocusManager.SetFocusedElement(window, window.PersonNotes.NoteReading);
            WpfTestHost.RaiseHistoryMouse(window.PersonNotes.NoteReading, forward: false);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root10@example.com", window.Email.Text);
            Assert.Same(window.PersonNotes.NoteReading, FocusManager.GetFocusedElement(window));

            // 4. Disabled endpoint fallback on Back: root10 -> root25 disables PersonBackButton -> falls back cleanly to Email.
            FocusManager.SetFocusedElement(window, window.PersonBackButton);
            WpfTestHost.Click(window.PersonBackButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.False(window.PersonBackButton.IsEnabled);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            // 5. Disabled endpoint fallback on Forward: advance to root30, then Forward to arch15 disables PersonForwardButton -> falls back to Email.
            MainWindow.NavigatePersonForwardCommand.Execute(null, window.Email);
            await LayoutAndSettleAsync(window, 1100, 900);
            MainWindow.NavigatePersonForwardCommand.Execute(null, window.Email);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root30@example.com", window.Email.Text);

            FocusManager.SetFocusedElement(window, window.PersonForwardButton);
            WpfTestHost.Click(window.PersonForwardButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("arch15@example.com", window.Email.Text);
            Assert.False(window.PersonForwardButton.IsEnabled);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));
            var archivedScroll = FindScrollViewer(window.ArchivedPeopleList);
            var archivedViewport = ViewportHostOf(window.ArchivedPeopleList, archivedScroll);
            var arch15Item = window.ArchivedPeopleList.Items.Cast<PersonProfile>().Single(p => p.Email == "arch15@example.com");
            var arch15Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch15Item));
            var arch15Bounds = HeaderBoundsInViewport(arch15Row, archivedViewport);
            Assert.True(Math.Abs(arch15Bounds.Top - archivedViewport.ActualHeight / 3.0) <= arch15Bounds.Height + 2,
                $"Expected Forward to archived arch15 in upper third ({archivedViewport.ActualHeight / 3.0:F1}), got Top={arch15Bounds.Top:F1}.");

            // 6. Hidden control fallback: focus inside SearchResults, then Back clears search (collapsing SearchPanel) -> falls back to Email.
            window.SearchQuery.Text = "root10@example.com";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "root10@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);
            var searchItem = Assert.IsType<ListBoxItem>(window.SearchResults.ItemContainerGenerator.ContainerFromIndex(0));
            FocusManager.SetFocusedElement(window, searchItem);

            MainWindow.NavigatePersonBackCommand.Execute(null, searchItem);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root30@example.com", window.Email.Text);
            Assert.Equal("", window.SearchQuery.Text);
            Assert.Equal(Visibility.Collapsed, window.SearchPanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            // 7. Hidden control fallback: focus on ClearSearchButton, then Back clears search (hiding ClearSearchButton) -> falls back to Email.
            window.SearchQuery.Text = "root25@example.com";
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.ClearSearchButton.Visibility);
            FocusManager.SetFocusedElement(window, window.ClearSearchButton);

            MainWindow.NavigatePersonBackCommand.Execute(null, window.ClearSearchButton);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root10@example.com", window.Email.Text);
            Assert.Equal(Visibility.Hidden, window.ClearSearchButton.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            // 8. Visible toolbar SearchQuery stays focused when Forward clears search.
            window.SearchQuery.Text = "root25@example.com";
            await LayoutAndSettleAsync(window, 1100, 900);
            FocusManager.SetFocusedElement(window, window.SearchQuery);

            MainWindow.NavigatePersonForwardCommand.Execute(null, window.SearchQuery);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root30@example.com", window.Email.Text);
            Assert.Equal("", window.SearchQuery.Text);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));

            // 9. Focused Manager button on a report (report00 -> Manager=root25) becomes disabled when Back goes to a root (root30) -> falls back to Email.
            await ActivateSearchAsync(window, "report00@example.com", "report00@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.True(window.Manager.IsEnabled);
            FocusManager.SetFocusedElement(window, window.Manager);

            MainWindow.NavigatePersonBackCommand.Execute(null, window.Manager);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root30@example.com", window.Email.Text);
            Assert.False(window.Manager.IsEnabled);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            // 10. Focused reporting-tree row that gets recycled/detached when Back scrolls far away falls back cleanly to revealed row.
            await ActivateSearchAsync(window, "root00@example.com", "root00@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            var root00Row = FindRealizedTreeRow(window, "root00@example.com");
            Assert.Same(root00Row, FocusManager.GetFocusedElement(window));

            MainWindow.NavigatePersonBackCommand.Execute(null, root00Row);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root30@example.com", window.Email.Text);
            var focusedAfterScroll = FocusManager.GetFocusedElement(window);
            Assert.NotNull(focusedAfterScroll);
            var root30RowAfterRecycle = FindRealizedTreeRow(window, "root30@example.com");
            Assert.True(
                ReferenceEquals(focusedAfterScroll, root30RowAfterRecycle) ||
                ReferenceEquals(focusedAfterScroll, window.Email) ||
                (ReferenceEquals(focusedAfterScroll, root00Row) &&
                 root00Row.IsDescendantOf(window.PeopleList) &&
                 root00Row.DataContext is ReportingNode stillRoot00 &&
                 stillRoot00.Person.Email == "root00@example.com"),
                $"Unexpected focus after virtualized Back scroll: {focusedAfterScroll}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Vertical_reporting_tree_height_shrinks_from_window_favorites_and_infobar_never_jump_scroll_offset() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-no-shrink-jump");
        var folder = Path.Combine(host.Root, "workspace");
        var json = BuildTallReportingWorkspaceJson(rootCount: 40, expandedManagerIndex: 25, directReportCount: 4);
        WpfTestHost.SeedWorkspace(folder, json, seed =>
        {
            var prefs = new WorkspaceSettings(Path.Combine(host.SettingsDirectory, "workspace-settings.json"));
            Assert.True(prefs.OpenWorkspace(seed, folder));
            // Restore the very last root so its header sits near the bottom border where shrink pushes it below viewport.
            Assert.True(prefs.SetLastView(folder, new RememberedView("root39@example.com", null, null, null)));
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root39@example.com", window.Email.Text);
            var scroll = FindScrollViewer(window.PeopleList);
            Assert.True(scroll.VerticalOffset > 0);

            // 1. Shortening the window height shrinks PeopleList vertically -> zero scroll jump.
            var heightBeforeWindowShrink = window.PeopleList.ActualHeight;
            var offsetBeforeWindowShrink = scroll.VerticalOffset;
            await LayoutAndSettleAsync(window, 1100, 720);
            Assert.True(window.PeopleList.ActualHeight < heightBeforeWindowShrink - 100,
                $"Precondition: expected PeopleList to shrink on window shorten ({heightBeforeWindowShrink:F1} -> {window.PeopleList.ActualHeight:F1}).");
            Assert.Equal(offsetBeforeWindowShrink, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            // Re-reveal root39 at 1100x720 so it is again right at the bottom edge before Favorites growth.
            await ActivateSearchAsync(window, "root39@example.com", "root39@example.com");
            await LayoutAndSettleAsync(window, 1100, 720);

            // 2. Adding a Favorite grows FavoritesList and shrinks PeopleList vertically -> zero scroll jump.
            var heightBeforeFavorite = window.PeopleList.ActualHeight;
            var offsetBeforeFavorite = scroll.VerticalOffset;
            WpfTestHost.Click(window.FavoriteButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.FavoritesList.Items.Count == 1);
            await LayoutAndSettleAsync(window, 1100, 720);
            Assert.True(window.PeopleList.ActualHeight < heightBeforeFavorite - 10,
                $"Precondition: expected PeopleList to shrink when Favorites grows ({heightBeforeFavorite:F1} -> {window.PeopleList.ActualHeight:F1}).");
            Assert.Equal(offsetBeforeFavorite, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            // Re-reveal root39 so it is again right at the bottom edge before showing OperationalNotice infobar.
            await ActivateSearchAsync(window, "root39@example.com", "root39@example.com");
            await LayoutAndSettleAsync(window, 1100, 720);

            // 3. Showing an OperationalNotice infobar shrinks PeopleList vertically -> zero scroll jump.
            var heightBeforeNotice = window.PeopleList.ActualHeight;
            var offsetBeforeNotice = scroll.VerticalOffset;
            Assert.True(MainWindow.ExpandSubtreeCommand.CanExecute("root25@example.com", window.PeopleList));
            MainWindow.ExpandSubtreeCommand.Execute("root25@example.com", window.PeopleList);
            await WpfTestHost.WaitUntilAsync(window, () => window.OperationalNotice.Visibility == Visibility.Visible);
            await LayoutAndSettleAsync(window, 1100, 720);
            Assert.True(window.PeopleList.ActualHeight < heightBeforeNotice - 10,
                $"Precondition: expected PeopleList to shrink when OperationalNotice appears ({heightBeforeNotice:F1} -> {window.PeopleList.ActualHeight:F1}).");
            Assert.Equal(offsetBeforeNotice, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Virtualized_recycling_into_unrealized_expanded_sibling_subtrees_during_upper_third_pass_recovers_and_frames_target() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-virtualized-sibling-recycle");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 120; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:000}@example.com",
                ["displayName"] = $"Root {i:000}",
                ["managerEmail"] = null
            });
        }
        // Multiple large sibling branches directly above root030 so realizing them during upward framing grows extent by >4,500 DIP
        // and forces real container recycling of root030 during pass 0.
        for (var sibling = 25; sibling <= 29; sibling++)
        {
            for (var r = 0; r < 35; r++)
            {
                people.Add(new JsonObject
                {
                    ["email"] = $"sib{sibling:000}-rep{r:00}@example.com",
                    ["displayName"] = $"Sib {sibling:000} Report {r:00}",
                    ["managerEmail"] = $"root{sibling:000}@example.com"
                });
            }
        }
        for (var r = 0; r < 12; r++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"target-mid{r:00}@example.com",
                ["displayName"] = $"Target Mid {r:00}",
                ["managerEmail"] = "root030@example.com"
            });
            if (r is >= 6 and <= 9)
            {
                for (var leaf = 0; leaf < 25; leaf++)
                {
                    people.Add(new JsonObject
                    {
                        ["email"] = $"target-mid{r:00}-leaf{leaf:00}@example.com",
                        ["displayName"] = $"Target Mid {r:00} Leaf {leaf:00}",
                        ["managerEmail"] = $"target-mid{r:00}@example.com"
                    });
                }
            }
        }
        for (var leaf = 0; leaf < 6; leaf++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"target-mid10-leaf{leaf:00}@example.com",
                ["displayName"] = $"Target Mid 10 Leaf {leaf:00}",
                ["managerEmail"] = "target-mid10@example.com"
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000099",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        var importPath = Path.Combine(host.Root, "refresh-items-source.json");
        File.WriteAllText(importPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000100",
            observedAt = "2026-11-02T17:00:00Z",
            people = new[]
            {
                new { email = "root119-extra@example.com", displayName = "Root 119 Extra", managerEmail = (string?)null }
            }
        }));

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

            // Mark sibling branches root025..root029 expanded, then navigate to root119 at the bottom and replace
            // PeopleList.ItemsSource via a real accepted Import so root025..root029 are expanded in logical state
            // while completely unrealized with no cached container heights in ReportingTreePanel.
            for (var sibling = 25; sibling <= 29; sibling++)
            {
                await ActivateSearchAsync(window, $"root{sibling:000}@example.com", $"root{sibling:000}@example.com");
                await LayoutAndSettleAsync(window, 1100, 900);
            }
            for (var mid = 6; mid <= 9; mid++)
            {
                await ActivateSearchAsync(window, $"target-mid{mid:00}@example.com", $"target-mid{mid:00}@example.com");
                await LayoutAndSettleAsync(window, 1100, 900);
            }
            await ActivateSearchAsync(window, "root119@example.com", "root119@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            var preview = model.PreviewImportFile(importPath);
            Assert.True(preview.CanApply, model.Status);
            Assert.True(model.ApplyImport(preview.Id), model.Status);
            await LayoutAndSettleAsync(window, 1100, 900);

            // Scroll to the very bottom so root025..root030 and nested mid06..mid10 are completely offscreen above and unrealized.
            scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Null(TryFindRealizedTreeRow(window, "root028@example.com"));
            Assert.Null(TryFindRealizedTreeRow(window, "root029@example.com"));
            Assert.Null(TryFindRealizedTreeRow(window, "root030@example.com"));
            Assert.Null(TryFindRealizedTreeRow(window, "target-mid10@example.com"));
            var extentBeforeReveal = scroll.ExtentHeight;

            // 1. Reveal nested target-mid10 from below: realizing unrealized expanded nested siblings mid06..mid09
            //    above target-mid10 grows extent substantially; bounded re-realization must recover and frame in upper third.
            await ActivateSearchAsync(window, "target-mid10@example.com", "target-mid10@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(Math.Abs(scroll.ExtentHeight - extentBeforeReveal) > 300,
                $"Expected unrealized expanded sibling subtrees above target-mid10 to shift virtualized scroll extent significantly ({extentBeforeReveal:F1} -> {scroll.ExtentHeight:F1}).");
            var mid10Row = FindRealizedTreeRow(window, "target-mid10@example.com");
            Assert.True(mid10Row.IsSelected);
            Assert.True(mid10Row.IsExpanded);
            Assert.Same(mid10Row, FocusManager.GetFocusedElement(window));
            var mid10Header = HeaderBoundsInViewport(mid10Row, viewport);
            var expectedUpperThird = viewport.ActualHeight / 3.0;
            Assert.True(Math.Abs(mid10Header.Top - expectedUpperThird) <= 30,
                $"Expected target-mid10 recovered and framed in upper third ({expectedUpperThird:F1}) after sibling recycling, got Top={mid10Header.Top:F1}, Viewport={viewport.ActualHeight:F1}, Offset={scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);

            // 2. Reveal root030 from below after unrealized expanded root siblings root025..root029 sit above it.
            var extentBeforeRoot30 = scroll.ExtentHeight;
            await ActivateSearchAsync(window, "root030@example.com", "root030@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(Math.Abs(scroll.ExtentHeight - extentBeforeRoot30) > 300,
                $"Expected unrealized expanded root sibling subtrees above root030 to shift virtualized scroll extent significantly ({extentBeforeRoot30:F1} -> {scroll.ExtentHeight:F1}).");
            var root30Row = FindRealizedTreeRow(window, "root030@example.com");
            Assert.True(root30Row.IsSelected);
            Assert.True(root30Row.IsExpanded);
            Assert.Same(root30Row, FocusManager.GetFocusedElement(window));
            var header = HeaderBoundsInViewport(root30Row, viewport);
            Assert.True(Math.Abs(header.Top - expectedUpperThird) <= 30,
                $"Expected root030 recovered and framed in upper third ({expectedUpperThird:F1}) after sibling recycling, got Top={header.Top:F1}, Viewport={viewport.ActualHeight:F1}, Offset={scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Upper_third_reveal_clamps_target_top_on_very_short_viewport_so_fitting_header_is_not_clipped() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-very-short-viewport-clamp");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 40; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = i < 10
            });
        }
        for (var i = 0; i < 10; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"arch{i:00}@example.com",
                ["displayName"] = $"Archived {i:00}",
                ["managerEmail"] = null
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000111",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed =>
        {
            for (var i = 0; i < 10; i++)
                Assert.True(seed.EditPersonArchived($"arch{i:00}@example.com", true));
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            window.ArchivedPeopleDisclosure.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1100, 900);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            // Converge to a window height where PeopleList viewport is ~35 DIP (> 28 DIP header height,
            // < 1.5 * 28 = 42 DIP where raw viewport/3 would clip the bottom), accounting for ArchivedPeopleList's responsive height cap.
            var targetWindowHeight = 900.0;
            for (var attempt = 0; attempt < 6 && (viewport.ActualHeight < 30 || viewport.ActualHeight > 40); attempt++)
            {
                targetWindowHeight = Math.Ceiling(targetWindowHeight - (viewport.ActualHeight - 35.0));
                await LayoutAndSettleAsync(window, 1100, targetWindowHeight);
            }

            var shortViewportHeight = viewport.ActualHeight;
            Assert.True(shortViewportHeight >= 30 && shortViewportHeight <= 40,
                $"Precondition: expected very short tree viewport in [30, 40] DIP, got {shortViewportHeight:F1}.");

            await ActivateSearchAsync(window, "root25@example.com", "root25@example.com");
            await LayoutAndSettleAsync(window, 1100, targetWindowHeight);

            var row = FindRealizedTreeRow(window, "root25@example.com");
            var header = HeaderBoundsInViewport(row, viewport);
            Assert.True(header.Height <= shortViewportHeight + 0.5,
                $"Precondition: header height {header.Height:F1} should fit in viewport {shortViewportHeight:F1}.");
            Assert.True(header.Top >= -0.5 && header.Bottom <= shortViewportHeight + 0.5,
                $"Expected fitting header clamped inside very short viewport [0, {shortViewportHeight:F1}], got Top={header.Top:F1}, Bottom={header.Bottom:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task User_wheel_or_scrollbar_input_cancels_queued_scroll_restoration_and_final_reveal_settlement() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-user-scroll-cancels-queued");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildTallReportingWorkspaceJson(rootCount: 60, expandedManagerIndex: 25, directReportCount: 6));

        var importPath = Path.Combine(host.Root, "unrelated-import.json");
        File.WriteAllText(importPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000112",
            observedAt = "2026-11-02T17:00:00Z",
            people = new[]
            {
                new { email = "root59-extra@example.com", displayName = "Root 59 Extra", managerEmail = (string?)null }
            }
        }));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 720);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 720);

            var model = WpfTestHost.ModelOf(window);
            var scroll = FindScrollViewer(window.PeopleList);
            Assert.True(scroll.ScrollableHeight > 600);

            // 1. PreserveReportingScrollOffset: user wheel input between Loaded restoration and ContextIdle
            //    must cancel the ContextIdle restoration instead of snapping back.
            var offsetBeforeImport = 420.0;
            scroll.ScrollToVerticalOffset(offsetBeforeImport);
            await LayoutAndSettleAsync(window, 1100, 720);

            var preview = model.PreviewImportFile(importPath);
            Assert.True(preview.CanApply, model.Status);
            Assert.True(model.ApplyImport(preview.Id), model.Status);

            // Wait for the Loaded restoration pass (which queues ContextIdle), then simulate user wheel scroll before ContextIdle runs.
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var userWheelOffset = 140.0;
            window.PeopleList.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
            {
                RoutedEvent = UIElement.PreviewMouseWheelEvent,
                Source = window.PeopleList
            });
            scroll.ScrollToVerticalOffset(userWheelOffset);
            window.PeopleList.UpdateLayout();

            await WpfTestHost.SettleAsync();
            Assert.True(Math.Abs(scroll.VerticalOffset - userWheelOffset) <= 1.0,
                $"Expected queued PreserveReportingScrollOffset ContextIdle callback to respect user wheel offset {userWheelOffset:F1}, got {scroll.VerticalOffset:F1}.");

            // 2. RevealSelectedPerson final ContextIdle settlement: user scrollbar input after pass-1 ContextIdle
            //    must cancel the final ContextIdle re-framing instead of forcing the row back to upper third.
            //    Mark root35 as Favorite so selection triggers RevealSelectedPerson() synchronously without Task.Run timing.
            Assert.True(model.EditFavorite("root35@example.com", true), model.Status);
            await LayoutAndSettleAsync(window, 1100, 720);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 720);

            var root35Fav = window.FavoritesList.Items.Cast<object>().Single(item =>
                item.ToString()!.Contains("root35@example.com", StringComparison.OrdinalIgnoreCase));
            window.FavoritesList.SelectedItem = root35Fav;
            Assert.Equal("root35@example.com", window.Email.Text);

            // Wait for Loaded pass (queues pass-1 ContextIdle), then enqueue user scrollbar interaction right behind pass-1
            // so FIFO ContextIdle runs: [pass-1 ContextIdle -> user scrollbar input -> final ContextIdle settlement].
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var userScrollbarOffset = 60.0;
            var interceptedAfterPass1 = false;
            var pass1Offset = 0.0;
            _ = window.Dispatcher.BeginInvoke(() =>
            {
                pass1Offset = scroll.VerticalOffset;
                interceptedAfterPass1 = true;
                window.PeopleList.RaiseEvent(new ScrollEventArgs(ScrollEventType.ThumbPosition, userScrollbarOffset)
                {
                    RoutedEvent = ScrollBar.ScrollEvent,
                    Source = window.PeopleList
                });
                scroll.ScrollToVerticalOffset(userScrollbarOffset);
                window.PeopleList.UpdateLayout();
            }, DispatcherPriority.ContextIdle);

            await WpfTestHost.SettleAsync();
            Assert.True(interceptedAfterPass1);
            Assert.True(pass1Offset > 300,
                $"Precondition: expected pass-1 ContextIdle to have framed root35 near upper third, got {pass1Offset:F1}.");
            Assert.True(Math.Abs(scroll.VerticalOffset - userScrollbarOffset) <= 1.0,
                $"Expected final ContextIdle reveal settlement to skip after user scrollbar input ({userScrollbarOffset:F1}), got {scroll.VerticalOffset:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Archived_list_user_wheel_and_scrollbar_input_between_loaded_and_context_idle_cancels_reveal_framing() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-archived-user-scroll-cancels");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray
        {
            new JsonObject { ["email"] = "active@example.com", ["displayName"] = "Active Root", ["managerEmail"] = null }
        };
        for (var i = 0; i < 40; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"arch{i:00}@example.com",
                ["displayName"] = $"Archived {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = i is 20 or 25 or 30
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000113",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed =>
        {
            for (var i = 0; i < 40; i++)
                Assert.True(seed.EditPersonArchived($"arch{i:00}@example.com", true));
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 900);

            window.ArchivedPeopleDisclosure.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1100, 900);

            var archivedScroll = FindScrollViewer(window.ArchivedPeopleList);
            var archivedViewport = ViewportHostOf(window.ArchivedPeopleList, archivedScroll);
            Assert.True(archivedScroll.ScrollableHeight >= 25,
                $"Precondition: expected scrollable ArchivedPeopleList, got ScrollableHeight={archivedScroll.ScrollableHeight:F1}.");

            object FindFav(string email) => window.FavoritesList.Items.Cast<object>().Single(item =>
                item.ToString()!.Contains(email, StringComparison.OrdinalIgnoreCase));

            // 1. User wheel input on ArchivedPeopleList between Loaded realization and ContextIdle framing
            //    must cancel the ContextIdle framing instead of overwriting the user's new offset.
            archivedScroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            window.FavoritesList.SelectedItem = FindFav("arch25@example.com");
            Assert.Equal("arch25@example.com", window.Email.Text);

            // Drain all Loaded work while pausing strictly before ContextIdle framing.
            await WpfTestHost.SettleAsync(DispatcherPriority.Background);
            var arch25 = window.ArchivedPeopleList.Items.Cast<PersonProfile>().Single(p => p.Email == "arch25@example.com");
            Assert.NotNull(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch25));

            var userWheelOffset = 2.0;
            window.ArchivedPeopleList.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
            {
                RoutedEvent = UIElement.PreviewMouseWheelEvent,
                Source = window.ArchivedPeopleList
            });
            archivedScroll.ScrollToVerticalOffset(userWheelOffset);
            window.ArchivedPeopleList.UpdateLayout();

            await WpfTestHost.SettleAsync();
            Assert.Equal("arch25@example.com", window.Email.Text);
            Assert.True(Math.Abs(archivedScroll.VerticalOffset - userWheelOffset) <= 0.5,
                $"Expected archived reveal ContextIdle framing to skip after user wheel input ({userWheelOffset:F1}), got {archivedScroll.VerticalOffset:F1}.");

            // 2. User scrollbar input on ArchivedPeopleList between Loaded realization and ContextIdle framing
            //    must also cancel the ContextIdle framing.
            window.FavoritesList.SelectedItem = FindFav("arch30@example.com");
            Assert.Equal("arch30@example.com", window.Email.Text);

            await WpfTestHost.SettleAsync(DispatcherPriority.Background);
            var arch30 = window.ArchivedPeopleList.Items.Cast<PersonProfile>().Single(p => p.Email == "arch30@example.com");
            Assert.NotNull(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch30));

            var userScrollbarOffset = 4.0;
            window.ArchivedPeopleList.RaiseEvent(new ScrollEventArgs(ScrollEventType.ThumbPosition, userScrollbarOffset)
            {
                RoutedEvent = ScrollBar.ScrollEvent,
                Source = window.ArchivedPeopleList
            });
            archivedScroll.ScrollToVerticalOffset(userScrollbarOffset);
            window.ArchivedPeopleList.UpdateLayout();

            await WpfTestHost.SettleAsync();
            Assert.Equal("arch30@example.com", window.Email.Text);
            Assert.True(Math.Abs(archivedScroll.VerticalOffset - userScrollbarOffset) <= 0.5,
                $"Expected archived reveal ContextIdle framing to skip after user scrollbar input ({userScrollbarOffset:F1}), got {archivedScroll.VerticalOffset:F1}.");

            // 3. Positive control: revealing an off-screen Archived person without user scroll input frames them in upper third.
            window.FavoritesList.SelectedItem = FindFav("arch20@example.com");
            await LayoutAndSettleAsync(window, 1100, 900);
            var arch20 = window.ArchivedPeopleList.Items.Cast<PersonProfile>().Single(p => p.Email == "arch20@example.com");
            var arch20Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch20));
            var arch20Bounds = HeaderBoundsInViewport(arch20Row, archivedViewport);
            Assert.True(Math.Abs(arch20Bounds.Top - archivedViewport.ActualHeight / 3.0) <= arch20Bounds.Height + 2,
                $"Positive control failed: expected arch20 framed in upper third ({archivedViewport.ActualHeight / 3.0:F1}), got Top={arch20Bounds.Top:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task History_back_disabling_focused_button_and_wheel_cancelling_reveal_does_not_retrigger_on_later_status_update() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-history-disable-wheel-cancel");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildTallReportingWorkspaceJson(rootCount: 60, expandedManagerIndex: 25, directReportCount: 4));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 720);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 720);

            var scroll = FindScrollViewer(window.PeopleList);
            Assert.True(scroll.ScrollableHeight > 600);
            var startEmail = window.Email.Text;

            // Navigate to root45 so history is [startEmail, root45] and Back will disable PersonBackButton.
            await ActivateSearchAsync(window, "root45@example.com", "root45@example.com");
            await LayoutAndSettleAsync(window, 1100, 720);
            Assert.True(window.PersonBackButton.IsEnabled);

            // Focus PersonBackButton and invoke Back: PersonBackButton disables, falling back focus to Email before reveal schedules.
            FocusManager.SetFocusedElement(window, window.PersonBackButton);
            WpfTestHost.Click(window.PersonBackButton);
            Assert.Equal(startEmail, window.Email.Text);
            Assert.False(window.PersonBackButton.IsEnabled);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            // Immediately wheel-scroll PeopleList before Loaded/ContextIdle runs, cancelling the queued reveal.
            var userWheelOffset = 520.0;
            window.PeopleList.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
            {
                RoutedEvent = UIElement.PreviewMouseWheelEvent,
                Source = window.PeopleList
            });
            scroll.ScrollToVerticalOffset(userWheelOffset);
            window.PeopleList.UpdateLayout();

            await WpfTestHost.SettleAsync();
            Assert.True(Math.Abs(scroll.VerticalOffset - userWheelOffset) <= 1.0,
                $"Expected wheel input to cancel history reveal and keep offset {userWheelOffset:F1}, got {scroll.VerticalOffset:F1}.");

            // Trigger a subsequent UpdatePeopleNavigation/ShowStatus cycle: the cancelled reveal must NOT remain pending and re-run.
            window.ArchivedPeopleDisclosure.IsExpanded = true;
            await LayoutAndSettleAsync(window, 1100, 720);
            WpfTestHost.Click(window.FavoriteButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.FavoritesList.Items.Count == 1);
            await LayoutAndSettleAsync(window, 1100, 720);

            Assert.True(Math.Abs(scroll.VerticalOffset - userWheelOffset) <= 1.0,
                $"Expected cancelled history reveal not to re-run on later status updates ({userWheelOffset:F1}), got {scroll.VerticalOffset:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Final_reveal_settlement_stays_geometry_only_when_user_moves_focus_after_pass1() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-final-settlement-preserves-user-focus");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildTallReportingWorkspaceJson(rootCount: 60, expandedManagerIndex: 25, directReportCount: 4));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 720);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 720);

            var scroll = FindScrollViewer(window.PeopleList);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 720);

            window.SearchQuery.Text = "root35@example.com";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "root35@example.com"));
            window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>()
                .Single(r => r.Person.Email == "root35@example.com");
            WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);

            // Wait for accepted destination + cleared query (and Loaded pass), stopping strictly before pass-1 ContextIdle.
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "root35@example.com" && window.SearchQuery.Text == "");
            await WpfTestHost.SettleAsync(DispatcherPriority.Background);

            // Enqueue user focus move right behind pass-1 ContextIdle so FIFO ContextIdle runs:
            // [pass-1 ContextIdle (focuses root35 row) -> user moves focus to Email -> final ContextIdle settlement].
            var sawPass1RowFocus = false;
            _ = window.Dispatcher.BeginInvoke(() =>
            {
                var focused = FocusManager.GetFocusedElement(window) as TreeViewItem;
                sawPass1RowFocus = focused?.DataContext is ReportingNode node &&
                    node.Person.Email.Equals("root35@example.com", StringComparison.OrdinalIgnoreCase);
                FocusManager.SetFocusedElement(window, window.Email);
            }, DispatcherPriority.ContextIdle);

            await WpfTestHost.SettleAsync();
            Assert.True(sawPass1RowFocus, "Precondition: expected pass-1 ContextIdle to focus the Search destination tree row.");
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
