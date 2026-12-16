using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using OrgExplorer.Workflow;
using Xunit;
using static OrgExplorer.Desktop.Tests.SelectionRevealTestSupport;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class SelectionRevealDirectTreeTests(WpfStaFixture sta)
{
    private static void ClickTreeRow(MainWindow window, TreeViewItem row, bool simulateFocusBringIntoView = true)
    {
        row.ApplyTemplate();
        var target = row.Template?.FindName("Row", row) as UIElement ?? row;

        RoutedEventHandler? bringIntoViewOnSelected = null;
        RoutedPropertyChangedEventHandler<object>? bringIntoViewAfterSelection = null;
        if (simulateFocusBringIntoView)
        {
            bringIntoViewOnSelected = (_, _) => row.BringIntoView();
            bringIntoViewAfterSelection = (_, _) =>
            {
                // Reproduces FrameworkElement.OnGotFocus running right after TreeView.ChangeSelection
                // (after SelectPerson -> ExpandPersonPath has already expanded a clicked Manager).
                window.PeopleList.UpdateLayout();
                row.BringIntoView();
                if (row.ActualHeight > 0)
                    row.BringIntoView(new Rect(0, 0, Math.Max(1, row.ActualWidth), row.ActualHeight));
            };
            row.Selected += bringIntoViewOnSelected;
            window.PeopleList.SelectedItemChanged += bringIntoViewAfterSelection;
        }

        try
        {
            var previewDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            target.RaiseEvent(previewDown);
            if (previewDown.Handled) return;

            var previewLeftDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent
            };
            target.RaiseEvent(previewLeftDown);
            if (previewLeftDown.Handled) return;

            var mouseDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.MouseDownEvent
            };
            target.RaiseEvent(mouseDown);

            var leftDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent
            };
            target.RaiseEvent(leftDown);
        }
        finally
        {
            if (bringIntoViewOnSelected is not null)
                row.Selected -= bringIntoViewOnSelected;
            if (bringIntoViewAfterSelection is not null)
                window.PeopleList.SelectedItemChanged -= bringIntoViewAfterSelection;
        }
    }

    private static string BuildDirectTreeWorkspaceJson(int rootCount = 50, int managerIndex = 20, int directReportCount = 12)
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
        var managerEmail = $"root{managerIndex:00}@example.com";
        for (var r = 0; r < directReportCount; r++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"report{r:00}@example.com",
                ["displayName"] = $"Report {r:00}",
                ["managerEmail"] = managerEmail
            });
        }
        // Add a second collapsed manager further down so we can test clicking a collapsed manager near the bottom edge.
        for (var r = 0; r < directReportCount; r++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"lowrep{r:00}@example.com",
                ["displayName"] = $"Low Report {r:00}",
                ["managerEmail"] = "root35@example.com"
            });
        }
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000290",
            observedAt = "2026-11-01T17:00:00Z",
            people
        });
    }

    [Fact]
    public Task Direct_click_on_fully_visible_row_and_bottom_edge_collapsed_manager_keeps_row_stationary() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("direct-click-stationary");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildDirectTreeWorkspaceJson());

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
            Assert.True(viewportHeight >= 400, $"Expected tall viewport, got {viewportHeight:F1}.");
            Assert.True(scroll.ScrollableHeight > 0);

            // 1. Click a fully visible middle leaf row: zero scroll change.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);

            var middleRow = FindRealizedTreeRow(window, "root06@example.com");
            var middleBefore = HeaderBoundsInViewport(middleRow, viewport);
            Assert.True(middleBefore.Top >= 0 && middleBefore.Bottom <= viewportHeight,
                $"Precondition: root06 must be fully visible, got {middleBefore} in {viewportHeight:F1}.");

            var offsetBeforeMiddle = scroll.VerticalOffset;
            ClickTreeRow(window, middleRow);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root06@example.com", window.Email.Text);
            Assert.Equal(offsetBeforeMiddle, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
            var middleAfter = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root06@example.com"), viewport);
            Assert.True(Math.Abs(middleAfter.Top - middleBefore.Top) <= 0.5,
                $"Expected clicked middle row to stay stationary at Top={middleBefore.Top:F1}, got {middleAfter.Top:F1}.");

            // 2. Position collapsed manager root35 fully visible right near the bottom edge of the viewport.
            scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
            await LayoutAndSettleAsync(window, 1100, 900);
            var managerRow = FindRealizedTreeRow(window, "root35@example.com");
            Assert.False(managerRow.IsExpanded, "Precondition: root35 must start collapsed.");
            var managerBounds = HeaderBoundsInViewport(managerRow, viewport);
            var desiredBottom = viewportHeight - 4;
            var targetOffset = Math.Clamp(scroll.VerticalOffset + (managerBounds.Bottom - desiredBottom), 0, scroll.ScrollableHeight);
            scroll.ScrollToVerticalOffset(targetOffset);
            await LayoutAndSettleAsync(window, 1100, 900);

            managerRow = FindRealizedTreeRow(window, "root35@example.com");
            Assert.False(managerRow.IsExpanded, "Precondition: root35 must remain collapsed before direct click.");
            var managerBefore = HeaderBoundsInViewport(managerRow, viewport);
            Assert.True(managerBefore.Top >= 0 && managerBefore.Bottom <= viewportHeight &&
                        managerBefore.Bottom > viewportHeight - 56,
                $"Precondition: root35 must be fully visible inside bottom margin, got {managerBefore} in {viewportHeight:F1}.");

            // Click the bottom-edge collapsed Manager (simulating WPF's Focus->BringIntoView during pointer click).
            var offsetBeforeManager = scroll.VerticalOffset;
            ClickTreeRow(window, managerRow);
            await LayoutAndSettleAsync(window, 1100, 900);

            var managerAfterRow = FindRealizedTreeRow(window, "root35@example.com");
            Assert.Equal("root35@example.com", window.Email.Text);
            Assert.True(managerAfterRow.IsSelected);
            Assert.True(managerAfterRow.IsExpanded, "Clicking collapsed manager must expand its Direct reports.");
            Assert.Equal(offsetBeforeManager, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);

            var managerAfter = HeaderBoundsInViewport(managerAfterRow, viewport);
            Assert.True(Math.Abs(managerAfter.Top - managerBefore.Top) <= 0.5,
                $"Expected bottom-edge manager header to stay stationary at Top={managerBefore.Top:F1}, got {managerAfter.Top:F1} (offset {offsetBeforeManager:F1} -> {scroll.VerticalOffset:F1}).");
            Assert.True(managerAfterRow.ActualHeight > managerAfter.Height + 50,
                $"Expected expanded manager subtree to extend below header, got container height {managerAfterRow.ActualHeight:F1} vs header {managerAfter.Height:F1}.");

            // 3. Re-clicking an already-expanded Manager near the bottom edge (after selecting another visible row) also stays stationary.
            var neighborRow = FindRealizedTreeRow(window, "root33@example.com");
            ClickTreeRow(window, neighborRow);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(offsetBeforeManager, scroll.VerticalOffset);

            var expandedManagerRow = FindRealizedTreeRow(window, "root35@example.com");
            Assert.True(expandedManagerRow.IsExpanded);
            ClickTreeRow(window, expandedManagerRow);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root35@example.com", window.Email.Text);
            Assert.Equal(offsetBeforeManager, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            // 4. Clicking a visible row while focus is in Person workspace and previously selected row is off-screen stays stationary.
            FocusManager.SetFocusedElement(window, window.Email);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            var topVisibleRow = FindRealizedTreeRow(window, "root03@example.com");
            ClickTreeRow(window, topVisibleRow);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root03@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            // 5. Clicking a row's Expander chevron does not trigger DirectRowClicked or change selection/scroll.
            var root20Row = FindRealizedTreeRow(window, "root20@example.com");
            root20Row.ApplyTemplate();
            var expander = Assert.IsType<ToggleButton>(root20Row.Template.FindName("Expander", root20Row));
            var offsetBeforeExpander = scroll.VerticalOffset;
            expander.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent
            });
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root03@example.com", window.Email.Text);
            Assert.Equal(offsetBeforeExpander, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Direct_click_on_partially_clipped_header_scrolls_minimally_without_upper_third_jump() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("direct-click-clipped");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildDirectTreeWorkspaceJson());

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
            Assert.True(viewportHeight >= 400);

            // 1. Top-clipped leaf row (root10 at Top = -10): direct click scrolls minimally (~ -10 DIP) to Top == 0, NOT upper third.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            var root10 = FindRealizedTreeRow(window, "root10@example.com");
            var root10Initial = HeaderBoundsInViewport(root10, viewport);
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root10Initial.Top - (-10)), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1100, 900);

            root10 = FindRealizedTreeRow(window, "root10@example.com");
            var topClippedBefore = HeaderBoundsInViewport(root10, viewport);
            Assert.True(topClippedBefore.Top < -5 && topClippedBefore.Bottom > 5,
                $"Precondition: root10 must be top-clipped, got {topClippedBefore}.");
            var offsetBeforeTopClip = scroll.VerticalOffset;

            ClickTreeRow(window, root10);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root10@example.com", window.Email.Text);
            var topClippedAfter = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root10@example.com"), viewport);
            Assert.True(topClippedAfter.Top >= -0.5 && topClippedAfter.Top <= 1.0,
                $"Expected top-clipped header to scroll minimally flush to top edge, got {topClippedAfter}.");
            var topDelta = scroll.VerticalOffset - offsetBeforeTopClip;
            Assert.True(topDelta < 0 && Math.Abs(topDelta - topClippedBefore.Top) <= 1.5,
                $"Expected minimal scroll delta ~{topClippedBefore.Top:F1}, got {topDelta:F1} (upper third would have been much larger).");
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - scroll.VerticalOffset) <= 0.5);

            // 2. Bottom-clipped collapsed Manager (root35 at Bottom = viewportHeight + 12):
            // direct click expands its reports below viewport and scrolls ONLY minimally (~ +12 DIP) so header Bottom == viewportHeight.
            scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
            await LayoutAndSettleAsync(window, 1100, 900);
            var root35 = FindRealizedTreeRow(window, "root35@example.com");
            Assert.False(root35.IsExpanded);
            var root35Initial = HeaderBoundsInViewport(root35, viewport);
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root35Initial.Bottom - (viewportHeight + 12)), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1100, 900);

            root35 = FindRealizedTreeRow(window, "root35@example.com");
            Assert.False(root35.IsExpanded);
            var bottomClippedBefore = HeaderBoundsInViewport(root35, viewport);
            Assert.True(bottomClippedBefore.Top < viewportHeight - 5 && bottomClippedBefore.Bottom > viewportHeight + 5,
                $"Precondition: root35 must be bottom-clipped, got {bottomClippedBefore} in {viewportHeight:F1}.");
            var offsetBeforeBottomClip = scroll.VerticalOffset;

            ClickTreeRow(window, root35);
            await LayoutAndSettleAsync(window, 1100, 900);

            var root35AfterRow = FindRealizedTreeRow(window, "root35@example.com");
            Assert.Equal("root35@example.com", window.Email.Text);
            Assert.True(root35AfterRow.IsExpanded, "Clicked bottom-clipped Manager must still expand Direct reports.");
            var bottomClippedAfter = HeaderBoundsInViewport(root35AfterRow, viewport);
            Assert.True(bottomClippedAfter.Bottom >= viewportHeight - 1.0 && bottomClippedAfter.Bottom <= viewportHeight + 0.5,
                $"Expected bottom-clipped Manager header to scroll minimally flush to bottom edge ({viewportHeight:F1}), got {bottomClippedAfter}.");
            var expectedBottomDelta = bottomClippedBefore.Bottom - viewportHeight;
            var bottomDelta = scroll.VerticalOffset - offsetBeforeBottomClip;
            Assert.True(bottomDelta > 0 && Math.Abs(bottomDelta - expectedBottomDelta) <= 1.5,
                $"Expected minimal scroll delta ~{expectedBottomDelta:F1}, got {bottomDelta:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - scroll.VerticalOffset) <= 0.5);

            // 3. Re-clicking an already-selected row whose header was manually scrolled into a top clip scrolls minimally
            // without recording a duplicate Person navigation history visit.
            var historyBackBeforeReclick = model.CanNavigateBack;
            var root35BeforeReclick = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root35@example.com"), viewport);
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root35BeforeReclick.Top - (-9)), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1100, 900);

            var root35ReclickRow = FindRealizedTreeRow(window, "root35@example.com");
            var reclickClipBefore = HeaderBoundsInViewport(root35ReclickRow, viewport);
            Assert.True(reclickClipBefore.Top < -4 && reclickClipBefore.Bottom > 4,
                $"Precondition: already-selected root35 must be top-clipped, got {reclickClipBefore}.");
            var offsetBeforeReclick = scroll.VerticalOffset;

            ClickTreeRow(window, root35ReclickRow);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root35@example.com", window.Email.Text);
            Assert.Equal(historyBackBeforeReclick, model.CanNavigateBack);
            var reclickAfter = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root35@example.com"), viewport);
            Assert.True(reclickAfter.Top >= -0.5 && reclickAfter.Top <= 1.0,
                $"Expected re-clicked top-clipped row flush to top edge, got {reclickAfter}.");
            Assert.True(Math.Abs((scroll.VerticalOffset - offsetBeforeReclick) - reclickClipBefore.Top) <= 1.5);
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Keyboard_up_and_down_maintain_two_row_lookahead_scrolloff_smoothly_on_normal_viewport() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("kbd-scrolloff-normal");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildDirectTreeWorkspaceJson(rootCount: 45, managerIndex: 10, directReportCount: 6));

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
            Assert.True(viewportHeight >= 400, $"Expected normal viewport >= 400 DIP, got {viewportHeight:F1}.");
            Assert.True(scroll.ScrollableHeight > 200);

            // Start at root00 at the very top of the tree.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            var root00 = FindRealizedTreeRow(window, "root00@example.com");
            ClickTreeRow(window, root00);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root00@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);

            // Step Down across the tree all the way to the bottom row (root44).
            var downStationarySteps = 0;
            var downScrolloffSteps = 0;
            var reachedBottom = false;
            for (var step = 0; step < 90; step++)
            {
                var beforeEmail = window.Email.Text;
                var beforeOffset = scroll.VerticalOffset;
                var focused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var key = WpfTestHost.RaiseKey(window, focused, Key.Down);
                Assert.True(key.Handled, $"Expected Key.Down handled at step {step} from {beforeEmail}.");
                await LayoutAndSettleAsync(window, 1100, 900);

                var afterEmail = window.Email.Text;
                var afterFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var afterNode = Assert.IsType<ReportingNode>(afterFocused.DataContext);
                Assert.Equal(afterEmail, afterNode.Person.Email);
                Assert.True(afterFocused.IsSelected);
                Assert.Equal(0, scroll.HorizontalOffset);
                Assert.Equal(0, scroll.ScrollableWidth);
                Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - scroll.VerticalOffset) <= 0.5);

                var header = HeaderBoundsInViewport(afterFocused, viewport);
                Assert.True(header.Top >= -0.5 && header.Bottom <= viewportHeight + 0.5,
                    $"Step {step} ({afterEmail}): expected header fully visible, got {header} in {viewportHeight:F1}.");

                var delta = scroll.VerticalOffset - beforeOffset;
                if (afterEmail == beforeEmail)
                {
                    Assert.Equal("root44@example.com", afterEmail);
                    Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 0.5,
                        $"Expected Down at last row to clamp at ScrollableHeight ({scroll.ScrollableHeight:F1}), got {scroll.VerticalOffset:F1}.");
                    reachedBottom = true;
                    break;
                }

                if (scroll.VerticalOffset < scroll.ScrollableHeight - 0.5)
                {
                    var lookaheadBelow = viewportHeight - header.Bottom;
                    Assert.True(lookaheadBelow >= 55.0,
                        $"Step {step} ({afterEmail}): expected >= 56 DIP bottom lookahead while scroll extent remains, got {lookaheadBelow:F1} (header={header}, viewport={viewportHeight:F1}, offset={scroll.VerticalOffset:F1}/{scroll.ScrollableHeight:F1}).");
                }

                if (delta <= 0.5)
                {
                    downStationarySteps++;
                }
                else
                {
                    downScrolloffSteps++;
                    Assert.True(delta <= header.Height + 2.0,
                        $"Step {step} ({afterEmail}): expected smooth ~1-row Down scrolloff (<= {header.Height + 2:F1} DIP), got {delta:F1} DIP.");
                }
            }

            Assert.True(reachedBottom, "Expected Key.Down walk to reach the final reporting row root44.");
            Assert.True(downStationarySteps >= 5, $"Expected multiple stationary interior Down steps, got {downStationarySteps}.");
            Assert.True(downScrolloffSteps >= 10, $"Expected multiple smooth 1-row Down scrolloff steps, got {downScrolloffSteps}.");

            // Now reverse and step Up all the way back to root00.
            var upStationarySteps = 0;
            var upScrolloffSteps = 0;
            var reachedTop = false;
            for (var step = 0; step < 90; step++)
            {
                var beforeEmail = window.Email.Text;
                var beforeOffset = scroll.VerticalOffset;
                var focused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var key = WpfTestHost.RaiseKey(window, focused, Key.Up);
                Assert.True(key.Handled, $"Expected Key.Up handled at step {step} from {beforeEmail}.");
                await LayoutAndSettleAsync(window, 1100, 900);

                var afterEmail = window.Email.Text;
                var afterFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var afterNode = Assert.IsType<ReportingNode>(afterFocused.DataContext);
                Assert.Equal(afterEmail, afterNode.Person.Email);
                Assert.True(afterFocused.IsSelected);
                Assert.Equal(0, scroll.HorizontalOffset);
                Assert.Equal(0, scroll.ScrollableWidth);
                Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - scroll.VerticalOffset) <= 0.5);

                var header = HeaderBoundsInViewport(afterFocused, viewport);
                Assert.True(header.Top >= -0.5 && header.Bottom <= viewportHeight + 0.5,
                    $"Up step {step} ({afterEmail}): expected header fully visible, got {header} in {viewportHeight:F1}.");

                var delta = beforeOffset - scroll.VerticalOffset;
                if (afterEmail == beforeEmail)
                {
                    Assert.Equal("root00@example.com", afterEmail);
                    Assert.Equal(0, scroll.VerticalOffset);
                    reachedTop = true;
                    break;
                }

                if (scroll.VerticalOffset > 0.5)
                {
                    Assert.True(header.Top >= 55.0,
                        $"Up step {step} ({afterEmail}): expected >= 56 DIP top lookahead while scroll extent remains, got Top={header.Top:F1} (offset={scroll.VerticalOffset:F1}).");
                }

                if (delta <= 0.5)
                {
                    upStationarySteps++;
                }
                else
                {
                    upScrolloffSteps++;
                    Assert.True(delta <= header.Height + 2.0,
                        $"Up step {step} ({afterEmail}): expected smooth ~1-row Up scrolloff (<= {header.Height + 2:F1} DIP), got {delta:F1} DIP.");
                }
            }

            Assert.True(reachedTop, "Expected Key.Up walk to reach the top reporting row root00.");
            Assert.True(upStationarySteps >= 5, $"Expected multiple stationary interior Up steps, got {upStationarySteps}.");
            Assert.True(upScrolloffSteps >= 10, $"Expected multiple smooth 1-row Up scrolloff steps, got {upScrolloffSteps}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Keyboard_up_and_down_cap_lookahead_scrolloff_at_twenty_percent_on_short_viewport() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("kbd-scrolloff-short");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 35; i++)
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
            batchId = "98000000-0000-4000-8000-000000000291",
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
                $"Expected short reporting-tree viewport (<250 DIP), got {viewportHeight:F1}.");
            var cappedMargin = viewportHeight * 0.20;
            Assert.True(cappedMargin < 48, $"Expected 20%-capped margin well below 56 DIP, got {cappedMargin:F1}.");

            // Start at root00 at the very top.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1000, 620);
            ClickTreeRow(window, FindRealizedTreeRow(window, "root00@example.com"));
            await LayoutAndSettleAsync(window, 1000, 620);

            // 1. Explicitly verify stationary Down inside the 20%-capped band (uncapped 56 DIP would have scrolled!).
            // Position root05 so its header Bottom sits strictly between viewportHeight - 56 and viewportHeight - cappedMargin.
            var desiredDownBottom = viewportHeight - cappedMargin - 6.0;
            Assert.True(desiredDownBottom > viewportHeight - 56.0 && desiredDownBottom < viewportHeight - cappedMargin);
            var root05Bounds = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root05@example.com"), viewport);
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root05Bounds.Bottom - desiredDownBottom), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1000, 620);
            ClickTreeRow(window, FindRealizedTreeRow(window, "root04@example.com"));
            await LayoutAndSettleAsync(window, 1000, 620);

            var offsetBeforeCappedDown = scroll.VerticalOffset;
            Assert.True(WpfTestHost.RaiseKey(window, Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window)), Key.Down).Handled);
            await LayoutAndSettleAsync(window, 1000, 620);
            Assert.Equal("root05@example.com", window.Email.Text);
            Assert.Equal(offsetBeforeCappedDown, scroll.VerticalOffset);
            var root05After = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root05@example.com"), viewport);
            Assert.True(root05After.Bottom > viewportHeight - 56.0 && root05After.Bottom <= viewportHeight - cappedMargin + 0.5,
                $"Expected root05 stationary inside 20%-capped band, got Bottom={root05After.Bottom:F1} (viewport={viewportHeight:F1}, cappedMargin={cappedMargin:F1}).");

            // 2. Step Down across the tree: maintains 20%-capped lookahead (not uncapped 56 DIP) with smooth 1-row steps.
            var downScrolloffSteps = 0;
            var downSettledAtCappedMargin = 0;
            for (var step = 0; step < 32; step++)
            {
                var beforeEmail = window.Email.Text;
                var beforeOffset = scroll.VerticalOffset;
                var focused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                Assert.True(WpfTestHost.RaiseKey(window, focused, Key.Down).Handled);
                await LayoutAndSettleAsync(window, 1000, 620);

                var afterEmail = window.Email.Text;
                var afterFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var header = HeaderBoundsInViewport(afterFocused, viewport);
                Assert.Equal(0, scroll.HorizontalOffset);
                Assert.Equal(0, scroll.ScrollableWidth);
                if (afterEmail == beforeEmail) break;

                var delta = scroll.VerticalOffset - beforeOffset;
                if (scroll.VerticalOffset < scroll.ScrollableHeight - 0.5)
                {
                    var lookaheadBelow = viewportHeight - header.Bottom;
                    Assert.True(lookaheadBelow >= cappedMargin - 1.0,
                        $"Short viewport Down step {step} ({afterEmail}): expected >= {cappedMargin:F1} DIP lookahead, got {lookaheadBelow:F1}.");
                    if (delta > 0.5 && Math.Abs(lookaheadBelow - cappedMargin) <= 2.0)
                        downSettledAtCappedMargin++;
                }
                if (delta > 0.5)
                {
                    downScrolloffSteps++;
                    Assert.True(delta <= header.Height + 2.0,
                        $"Short viewport Down step {step} ({afterEmail}): expected smooth 1-row scrolloff, got {delta:F1} DIP.");
                }
            }

            Assert.True(downScrolloffSteps >= 10, $"Expected smooth Down scrolloff steps on short viewport, got {downScrolloffSteps}.");
            Assert.True(downSettledAtCappedMargin >= 8,
                $"Expected Down scrolloff to settle at 20%-capped margin ({cappedMargin:F1} DIP) rather than uncapped 56 DIP, observed {downSettledAtCappedMargin}.");

            // 3. Explicitly verify stationary Up inside the top 20%-capped band [cappedMargin, 56).
            var desiredUpTop = cappedMargin + 6.0;
            Assert.True(desiredUpTop > cappedMargin && desiredUpTop < 56.0);
            var root30ForUp = FindRealizedTreeRow(window, "root30@example.com");
            var root30UpBounds = HeaderBoundsInViewport(root30ForUp, viewport);
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (root30UpBounds.Top - desiredUpTop), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1000, 620);
            ClickTreeRow(window, FindRealizedTreeRow(window, "root31@example.com"));
            await LayoutAndSettleAsync(window, 1000, 620);

            var offsetBeforeCappedUp = scroll.VerticalOffset;
            Assert.True(WpfTestHost.RaiseKey(window, Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window)), Key.Up).Handled);
            await LayoutAndSettleAsync(window, 1000, 620);
            Assert.Equal("root30@example.com", window.Email.Text);
            Assert.Equal(offsetBeforeCappedUp, scroll.VerticalOffset);
            var root30AfterUp = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root30@example.com"), viewport);
            Assert.True(root30AfterUp.Top >= cappedMargin - 0.5 && root30AfterUp.Top < 56.0,
                $"Expected root30 stationary inside top 20%-capped band, got Top={root30AfterUp.Top:F1} (cappedMargin={cappedMargin:F1}).");

            // 4. Reverse and step Up back to root00, verifying top 20%-capped scrolloff.
            var upScrolloffSteps = 0;
            var upSettledAtCappedMargin = 0;
            for (var step = 0; step < 32; step++)
            {
                var beforeEmail = window.Email.Text;
                var beforeOffset = scroll.VerticalOffset;
                var focused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                Assert.True(WpfTestHost.RaiseKey(window, focused, Key.Up).Handled);
                await LayoutAndSettleAsync(window, 1000, 620);

                var afterEmail = window.Email.Text;
                var afterFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var header = HeaderBoundsInViewport(afterFocused, viewport);
                Assert.Equal(0, scroll.HorizontalOffset);
                Assert.Equal(0, scroll.ScrollableWidth);
                if (afterEmail == beforeEmail) break;

                var delta = beforeOffset - scroll.VerticalOffset;
                if (scroll.VerticalOffset > 0.5)
                {
                    Assert.True(header.Top >= cappedMargin - 1.0,
                        $"Short viewport Up step {step} ({afterEmail}): expected Top >= {cappedMargin:F1} DIP, got {header.Top:F1}.");
                    if (delta > 0.5 && Math.Abs(header.Top - cappedMargin) <= 2.0)
                        upSettledAtCappedMargin++;
                }
                if (delta > 0.5)
                {
                    upScrolloffSteps++;
                    Assert.True(delta <= header.Height + 2.0,
                        $"Short viewport Up step {step} ({afterEmail}): expected smooth 1-row Up scrolloff, got {delta:F1} DIP.");
                }
            }

            Assert.True(upScrolloffSteps >= 8, $"Expected smooth Up scrolloff steps on short viewport, got {upScrolloffSteps}.");
            Assert.True(upSettledAtCappedMargin >= 6,
                $"Expected Up scrolloff to settle at 20%-capped margin ({cappedMargin:F1} DIP) rather than uncapped 56 DIP, observed {upSettledAtCappedMargin}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Home_end_pageup_and_pagedown_clamp_cleanly_at_scroll_bounds_with_zero_horizontal_scroll() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("kbd-home-end-page");
        var tallFolder = Path.Combine(host.Root, "tall");
        var shortFolder = Path.Combine(host.Root, "short");

        // Include long names so any horizontal drift would surface if horizontal scrolling were allowed.
        var tallPeople = new JsonArray();
        for (var i = 0; i < 50; i++)
        {
            tallPeople.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00} — Long Organization Reporting Directory Name Example",
                ["managerEmail"] = null
            });
        }
        for (var r = 0; r < 10; r++)
        {
            tallPeople.Add(new JsonObject
            {
                ["email"] = $"rep{r:00}@example.com",
                ["displayName"] = $"Report {r:00} — Extended Direct Report Directory Heading",
                ["managerEmail"] = "root20@example.com"
            });
        }
        WpfTestHost.SeedWorkspace(tallFolder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000292",
            observedAt = "2026-11-01T17:00:00Z",
            people = tallPeople
        }));

        var shortPeople = new JsonArray();
        for (var i = 0; i < 5; i++)
        {
            shortPeople.Add(new JsonObject
            {
                ["email"] = $"small{i:00}@example.com",
                ["displayName"] = $"Small {i:00}",
                ["managerEmail"] = null
            });
        }
        WpfTestHost.SeedWorkspace(shortFolder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98000000-0000-4000-8000-000000000293",
            observedAt = "2026-11-01T17:00:00Z",
            people = shortPeople
        }));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 900);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, tallFolder);
            await LayoutAndSettleAsync(window, 1100, 900);

            var model = WpfTestHost.ModelOf(window);
            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var viewportHeight = viewport.ActualHeight;
            Assert.True(scroll.ScrollableHeight > viewportHeight,
                $"Expected multi-page tree, got ScrollableHeight={scroll.ScrollableHeight:F1}, Viewport={viewportHeight:F1}.");

            // Focus root00 at top.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            ClickTreeRow(window, FindRealizedTreeRow(window, "root00@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);

            // 1. End clamps cleanly to ScrollableHeight, and repeated End does not overscroll.
            var focused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
            Assert.True(WpfTestHost.RaiseKey(window, focused, Key.End).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root49@example.com", window.Email.Text);
            Assert.True(scroll.VerticalOffset >= 0 && scroll.VerticalOffset <= scroll.ScrollableHeight + 0.5);
            Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1.0,
                $"Expected End to clamp at ScrollableHeight ({scroll.ScrollableHeight:F1}), got {scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);
            var endFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
            Assert.True(endFocused.IsSelected);
            var endHeader = HeaderBoundsInViewport(endFocused, viewport);
            Assert.True(endHeader.Top >= -0.5 && endHeader.Bottom <= viewportHeight + 0.5,
                $"Expected End row header visible in viewport, got {endHeader} in {viewportHeight:F1}.");

            Assert.True(WpfTestHost.RaiseKey(window, endFocused, Key.End).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root49@example.com", window.Email.Text);
            Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1.0);
            Assert.Equal(0, scroll.HorizontalOffset);

            // 2. Home clamps cleanly to 0, and repeated Home stays at 0.
            Assert.True(WpfTestHost.RaiseKey(window, Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window)), Key.Home).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.Equal("root00@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
            Assert.Equal(0, scroll.ScrollableWidth);
            var homeFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
            Assert.True(homeFocused.IsSelected);
            var homeHeader = HeaderBoundsInViewport(homeFocused, viewport);
            Assert.True(homeHeader.Top >= -0.5 && homeHeader.Top <= 1.0,
                $"Expected Home row at top edge, got {homeHeader}.");

            Assert.True(WpfTestHost.RaiseKey(window, homeFocused, Key.Home).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root00@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            // 3. Repeated PageDown steps cleanly down to root49 and clamps at ScrollableHeight without overscroll.
            var pageDownSteps = 0;
            for (var step = 0; step < 15; step++)
            {
                var beforeEmail = window.Email.Text;
                var beforeOffset = scroll.VerticalOffset;
                var current = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                Assert.True(WpfTestHost.RaiseKey(window, current, Key.PageDown).Handled);
                await LayoutAndSettleAsync(window, 1100, 900);

                var afterFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var header = HeaderBoundsInViewport(afterFocused, viewport);
                Assert.True(scroll.VerticalOffset >= beforeOffset - 0.5,
                    $"PageDown step {step}: offset went backward ({beforeOffset:F1} -> {scroll.VerticalOffset:F1}).");
                Assert.True(scroll.VerticalOffset >= 0 && scroll.VerticalOffset <= scroll.ScrollableHeight + 0.5);
                Assert.Equal(0, scroll.HorizontalOffset);
                Assert.Equal(0, scroll.ScrollableWidth);
                Assert.True(header.Top >= -0.5 && header.Bottom <= viewportHeight + 0.5,
                    $"PageDown step {step} ({window.Email.Text}): header clipped {header} in {viewportHeight:F1}.");
                Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - scroll.VerticalOffset) <= 0.5);

                if (window.Email.Text == beforeEmail)
                {
                    Assert.Equal("root49@example.com", window.Email.Text);
                    Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1.0);
                    break;
                }
                pageDownSteps++;
            }
            Assert.True(pageDownSteps >= 2, $"Expected multiple PageDown steps across tall tree, got {pageDownSteps}.");
            Assert.Equal("root49@example.com", window.Email.Text);

            // 4. Repeated PageUp steps cleanly up to root00 and clamps at 0 without negative offset.
            var pageUpSteps = 0;
            for (var step = 0; step < 15; step++)
            {
                var beforeEmail = window.Email.Text;
                var beforeOffset = scroll.VerticalOffset;
                var current = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                Assert.True(WpfTestHost.RaiseKey(window, current, Key.PageUp).Handled);
                await LayoutAndSettleAsync(window, 1100, 900);

                var afterFocused = Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window));
                var header = HeaderBoundsInViewport(afterFocused, viewport);
                Assert.True(scroll.VerticalOffset <= beforeOffset + 0.5,
                    $"PageUp step {step}: offset went forward ({beforeOffset:F1} -> {scroll.VerticalOffset:F1}).");
                Assert.True(scroll.VerticalOffset >= 0 && scroll.VerticalOffset <= scroll.ScrollableHeight + 0.5);
                Assert.Equal(0, scroll.HorizontalOffset);
                Assert.Equal(0, scroll.ScrollableWidth);
                Assert.True(header.Top >= -0.5 && header.Bottom <= viewportHeight + 0.5,
                    $"PageUp step {step} ({window.Email.Text}): header clipped {header} in {viewportHeight:F1}.");
                Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - scroll.VerticalOffset) <= 0.5);

                if (window.Email.Text == beforeEmail)
                {
                    Assert.Equal("root00@example.com", window.Email.Text);
                    Assert.Equal(0, scroll.VerticalOffset);
                    break;
                }
                pageUpSteps++;
            }
            Assert.True(pageUpSteps >= 2, $"Expected multiple PageUp steps across tall tree, got {pageUpSteps}.");
            Assert.Equal("root00@example.com", window.Email.Text);

            // 5. Non-scrollable short tree (ScrollableHeight == 0): Home/End/PageUp/PageDown clamp cleanly at 0.
            await WpfTestHost.OpenWorkspaceAsync(window, choices, shortFolder);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(0, scroll.ScrollableHeight);

            ClickTreeRow(window, FindRealizedTreeRow(window, "small00@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);

            Assert.True(WpfTestHost.RaiseKey(window, Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window)), Key.End).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("small04@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            Assert.True(WpfTestHost.RaiseKey(window, Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window)), Key.Home).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("small00@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            Assert.True(WpfTestHost.RaiseKey(window, Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window)), Key.PageDown).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("small04@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);

            Assert.True(WpfTestHost.RaiseKey(window, Assert.IsAssignableFrom<TreeViewItem>(FocusManager.GetFocusedElement(window)), Key.PageUp).Handled);
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("small00@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Compact_overlay_direct_tree_click_and_keyboard_navigation_defer_reveal_without_scrolling_collapsed_panel() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("direct-tree-compact-overlay");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, BuildDirectTreeWorkspaceJson(rootCount: 50, managerIndex: 25, directReportCount: 10));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 700, 500);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 700, 500);

            var model = WpfTestHost.ModelOf(window);
            Assert.Equal(Visibility.Visible, window.OpenPeopleButton.Visibility);

            // Open compact People overlay and position a bottom-clipped reporting-tree row.
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);
            var viewportHeight = viewport.ActualHeight;
            Assert.True(scroll.ScrollableHeight > 0);

            // 1. Clicking a partially clipped row in compact overlay dismisses overlay, never scrolls collapsed PeoplePanel,
            //    and defers upper-third reveal until People reopens.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 700, 500);
            var bottomClipped = WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
                .Where(item => item.DataContext is ReportingNode node &&
                    !node.Person.Email.Equals(window.Email.Text, StringComparison.OrdinalIgnoreCase))
                .Select(item => (Row: item, Bounds: HeaderBoundsInViewport(item, viewport)))
                .OrderByDescending(entry => entry.Bounds.Bottom)
                .First(entry => entry.Bounds.Top < viewportHeight - 4 && entry.Bounds.Bottom > viewportHeight - 24);
            var clipShift = bottomClipped.Bounds.Bottom - (viewportHeight + 12);
            if (Math.Abs(clipShift) > 0.5)
            {
                scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + clipShift, 0, scroll.ScrollableHeight));
                await LayoutAndSettleAsync(window, 700, 500);
            }
            var clippedEmail = ((ReportingNode)bottomClipped.Row.DataContext).Person.Email;
            var clippedRow = FindRealizedTreeRow(window, clippedEmail);
            var clippedBefore = HeaderBoundsInViewport(clippedRow, viewport);
            Assert.True(clippedBefore.Top < viewportHeight && clippedBefore.Bottom > viewportHeight + 1,
                $"Precondition: {clippedEmail} must be partially clipped at bottom edge, got {clippedBefore} in {viewportHeight:F1}.");
            var offsetBeforeClippedClick = scroll.VerticalOffset;

            ClickTreeRow(window, clippedRow);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(clippedEmail, window.Email.Text);
            Assert.False(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));
            Assert.Equal(offsetBeforeClippedClick, scroll.VerticalOffset);

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var reopenedHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, clippedEmail), viewport);
            Assert.True(Math.Abs(reopenedHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected compact direct-click deferred reveal of {clippedEmail} in upper third ({viewport.ActualHeight / 3.0:F1}), got Top={reopenedHeader.Top:F1}.");
            Assert.True(reopenedHeader.Bottom <= viewport.ActualHeight + 0.5);

            // 2. Direct-tree click near bottom edge in compact overlay followed by compact-to-wide transition reveals comfortably.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 700, 500);
            var edgeCandidate = WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
                .Where(item => item.DataContext is ReportingNode node &&
                    !node.Person.Email.Equals(window.Email.Text, StringComparison.OrdinalIgnoreCase))
                .Select(item => (Row: item, Bounds: HeaderBoundsInViewport(item, viewport)))
                .Where(entry => entry.Bounds.Top >= 0 && entry.Bounds.Bottom <= viewportHeight)
                .OrderByDescending(entry => entry.Bounds.Bottom)
                .First();
            var edgeEmail = ((ReportingNode)edgeCandidate.Row.DataContext).Person.Email;
            ClickTreeRow(window, edgeCandidate.Row);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal(edgeEmail, window.Email.Text);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            var wideRow = FindRealizedTreeRow(window, edgeEmail);
            Assert.True(wideRow.IsSelected);
            var wideHeader = HeaderBoundsInViewport(wideRow, viewport);
            Assert.True(wideHeader.Top >= -0.5 && wideHeader.Bottom <= viewport.ActualHeight + 0.5);

            // 3. Keyboard End in compact overlay resolves offscreen root49, dismisses overlay, focuses Email,
            //    does NOT scroll collapsed PeoplePanel, and reveals root49 at bottom clamp when People reopens.
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            ClickTreeRow(window, FindRealizedTreeRow(window, "root00@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal("root00@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);

            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            var root00Row = FindRealizedTreeRow(window, "root00@example.com");
            FocusManager.SetFocusedElement(window, root00Row);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.True(WpfTestHost.RaiseKey(window, root00Row, Key.End).Handled);
            await LayoutAndSettleAsync(window, 700, 500);

            Assert.Equal("root49@example.com", window.Email.Text);
            Assert.False(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.VerticalOffset);

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var root49Row = FindRealizedTreeRow(window, "root49@example.com");
            Assert.True(root49Row.IsSelected);
            var root49Header = HeaderBoundsInViewport(root49Row, viewport);
            Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1.0,
                $"Expected deferred End reveal clamped to bottom ({scroll.ScrollableHeight:F1}), got {scroll.VerticalOffset:F1}.");
            Assert.True(root49Header.Top >= -0.5 && root49Header.Bottom <= viewport.ActualHeight + 0.5);

            // 4. Keyboard PageDown from root00 in compact overlay resolves offscreen target, dismisses overlay without
            //    scrolling collapsed PeoplePanel, and frames in upper third on reopen and compact-to-wide transition.
            await LayoutAndSettleAsync(window, 1100, 900);
            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            ClickTreeRow(window, FindRealizedTreeRow(window, "root00@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            var topRow = FindRealizedTreeRow(window, "root00@example.com");
            FocusManager.SetFocusedElement(window, topRow);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.True(WpfTestHost.RaiseKey(window, topRow, Key.PageDown).Handled);
            await LayoutAndSettleAsync(window, 700, 500);

            var pageTarget = window.Email.Text;
            Assert.NotEqual("root00@example.com", pageTarget);
            Assert.NotEqual("root49@example.com", pageTarget);
            Assert.False(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));
            Assert.Equal(0, scroll.VerticalOffset);

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var pageTargetCompactRow = FindRealizedTreeRow(window, pageTarget);
            Assert.True(pageTargetCompactRow.IsSelected);
            var pageTargetCompactHeader = HeaderBoundsInViewport(pageTargetCompactRow, viewport);
            Assert.True(Math.Abs(pageTargetCompactHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Expected deferred PageDown reveal of {pageTarget} in compact upper third ({viewport.ActualHeight / 3.0:F1}), got Top={pageTargetCompactHeader.Top:F1}, Offset={scroll.VerticalOffset:F1}.");

            // 5. Keyboard PageDown again in compact overlay followed by compact-to-wide transition reveals comfortably,
            //    and keyboard End from root00 followed by widen genuinely scrolls an offscreen target into view.
            FocusManager.SetFocusedElement(window, pageTargetCompactRow);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            var offsetBeforeSecondPageDown = scroll.VerticalOffset;
            Assert.True(WpfTestHost.RaiseKey(window, pageTargetCompactRow, Key.PageDown).Handled);
            await LayoutAndSettleAsync(window, 700, 500);

            var secondPageTarget = window.Email.Text;
            Assert.NotEqual(pageTarget, secondPageTarget);
            Assert.False(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));
            Assert.Equal(offsetBeforeSecondPageDown, scroll.VerticalOffset);

            await LayoutAndSettleAsync(window, 1100, 900);
            var secondPageWideRow = FindRealizedTreeRow(window, secondPageTarget);
            Assert.True(secondPageWideRow.IsSelected);
            var secondPageWideHeader = HeaderBoundsInViewport(secondPageWideRow, viewport);
            var wideMargin = Math.Min(56.0, viewport.ActualHeight * 0.20);
            Assert.True(secondPageWideHeader.Top >= wideMargin - 0.5 &&
                        secondPageWideHeader.Bottom <= viewport.ActualHeight - wideMargin + 0.5,
                $"Expected deferred PageDown reveal of {secondPageTarget} comfortably inside wide comfort band [{wideMargin:F1}, {viewport.ActualHeight - wideMargin:F1}], got {secondPageWideHeader}, Offset={scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            scroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 1100, 900);
            ClickTreeRow(window, FindRealizedTreeRow(window, "root00@example.com"));
            await LayoutAndSettleAsync(window, 1100, 900);
            await LayoutAndSettleAsync(window, 700, 500);
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var root00BeforeWidenEnd = FindRealizedTreeRow(window, "root00@example.com");
            FocusManager.SetFocusedElement(window, root00BeforeWidenEnd);
            Assert.True(WpfTestHost.RaiseKey(window, root00BeforeWidenEnd, Key.End).Handled);
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("root49@example.com", window.Email.Text);
            Assert.Equal(0, scroll.VerticalOffset);

            await LayoutAndSettleAsync(window, 1100, 900);
            var root49WideRow = FindRealizedTreeRow(window, "root49@example.com");
            Assert.True(root49WideRow.IsSelected);
            Assert.True(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1.0,
                $"Expected deferred End reveal on widen clamped to bottom ({scroll.ScrollableHeight:F1}), got {scroll.VerticalOffset:F1}.");
            var root49WideHeader = HeaderBoundsInViewport(root49WideRow, viewport);
            Assert.True(root49WideHeader.Top >= -0.5 && root49WideHeader.Bottom <= viewport.ActualHeight + 0.5);
            Assert.Equal(0, scroll.HorizontalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Compact_overlay_archived_list_selection_defers_reveal_on_reopen_and_widen() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("direct-archived-compact-overlay");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray
        {
            new JsonObject { ["email"] = "active@example.com", ["displayName"] = "Active Root", ["managerEmail"] = null }
        };
        for (var i = 0; i < 30; i++)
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
            batchId = "98200000-0000-4000-8000-000000000009",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed =>
        {
            for (var i = 0; i < 30; i++)
                Assert.True(seed.EditPersonArchived($"arch{i:00}@example.com", true));
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 700, 500);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 700, 500);

            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            window.ArchivedPeopleDisclosure.IsExpanded = true;
            await LayoutAndSettleAsync(window, 700, 500);

            var archivedScroll = FindScrollViewer(window.ArchivedPeopleList);
            var archivedViewport = ViewportHostOf(window.ArchivedPeopleList, archivedScroll);
            Assert.True(archivedScroll.ScrollableHeight > 0);

            // 1. Selecting an Archived person at the bottom edge of ArchivedPeopleList in compact overlay
            //    dismisses overlay, focuses Email, and defers upper-third reveal until People reopens.
            var arch15 = window.ArchivedPeopleList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "arch15@example.com");
            archivedScroll.ScrollToVerticalOffset(0);
            await LayoutAndSettleAsync(window, 700, 500);
            window.ArchivedPeopleList.ScrollIntoView(arch15);
            await LayoutAndSettleAsync(window, 700, 500);

            window.ArchivedPeopleList.SelectedItem = arch15;
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("arch15@example.com", window.Email.Text);
            Assert.False(model.PeopleNavigation.OverlayOpen);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            WpfTestHost.Click(window.OpenPeopleButton);
            await LayoutAndSettleAsync(window, 700, 500);
            var arch15Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch15));
            Assert.True(arch15Row.IsSelected);
            var arch15Bounds = HeaderBoundsInViewport(arch15Row, archivedViewport);
            Assert.True(Math.Abs(arch15Bounds.Top - archivedViewport.ActualHeight / 3.0) <= arch15Bounds.Height + 2,
                $"Expected reopened compact Archived reveal of arch15 in upper third ({archivedViewport.ActualHeight / 3.0:F1}), got Top={arch15Bounds.Top:F1}.");

            // 2. Selecting another Archived person near the bottom edge in compact overlay followed by
            //    widening to wide mode reveals comfortably in upper third.
            var arch22 = window.ArchivedPeopleList.Items.Cast<PersonProfile>()
                .Single(p => p.Email == "arch22@example.com");
            window.ArchivedPeopleList.ScrollIntoView(arch22);
            await LayoutAndSettleAsync(window, 700, 500);

            window.ArchivedPeopleList.SelectedItem = arch22;
            await LayoutAndSettleAsync(window, 700, 500);
            Assert.Equal("arch22@example.com", window.Email.Text);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Same(window.Email, FocusManager.GetFocusedElement(window));

            await LayoutAndSettleAsync(window, 1100, 900);
            Assert.Equal(Visibility.Visible, window.ArchivedPeopleSection.Visibility);
            Assert.True(window.ArchivedPeopleDisclosure.IsExpanded);
            var arch22Row = Assert.IsType<ListBoxItem>(window.ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(arch22));
            Assert.True(arch22Row.IsSelected);
            var arch22Bounds = HeaderBoundsInViewport(arch22Row, archivedViewport);
            Assert.True(Math.Abs(arch22Bounds.Top - archivedViewport.ActualHeight / 3.0) <= arch22Bounds.Height + 2,
                $"Expected widened Archived reveal of arch22 in upper third ({archivedViewport.ActualHeight / 3.0:F1}), got Top={arch22Bounds.Top:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Direct_click_on_already_selected_visible_header_cancels_queued_indirect_reveal() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("direct-click-cancels-queued-reveal");
        var folder = Path.Combine(host.Root, "workspace");
        var people = new JsonArray();
        for (var i = 0; i < 50; i++)
        {
            people.Add(new JsonObject
            {
                ["email"] = $"root{i:00}@example.com",
                ["displayName"] = $"Root {i:00}",
                ["managerEmail"] = null,
                ["isFavorite"] = i == 25
            });
        }
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = "98200000-0000-4000-8000-000000000010",
            observedAt = "2026-11-01T17:00:00Z",
            people
        }));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await LayoutAndSettleAsync(window, 1100, 720);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            await LayoutAndSettleAsync(window, 1100, 720);

            var scroll = FindScrollViewer(window.PeopleList);
            var viewport = ViewportHostOf(window.PeopleList, scroll);

            // Select Favorite root25 first so it is the already-selected Person.
            await ActivateSearchAsync(window, "root25@example.com", "root25@example.com");
            await LayoutAndSettleAsync(window, 1100, 720);
            Assert.Equal("root25@example.com", window.Email.Text);

            // Manually scroll so root25 is fully visible inside the bottom edge comfort margin (where an indirect
            // reveal would jump it upward to the upper third).
            var root25Row = FindRealizedTreeRow(window, "root25@example.com");
            var headerNow = HeaderBoundsInViewport(root25Row, viewport);
            var desiredTop = viewport.ActualHeight - headerNow.Height - 4.0;
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + (headerNow.Top - desiredTop), 0, scroll.ScrollableHeight));
            await LayoutAndSettleAsync(window, 1100, 720);

            root25Row = FindRealizedTreeRow(window, "root25@example.com");
            var headerBefore = HeaderBoundsInViewport(root25Row, viewport);
            var margin = Math.Min(56.0, viewport.ActualHeight * 0.20);
            Assert.True(headerBefore.Top >= 0 && headerBefore.Bottom <= viewport.ActualHeight + 0.5 &&
                        headerBefore.Bottom > viewport.ActualHeight - margin,
                $"Precondition: expected root25 fully visible in bottom comfort margin, got {headerBefore} in {viewport.ActualHeight:F1}.");
            var offsetBeforeClick = scroll.VerticalOffset;

            // Queue an indirect re-reveal by clicking the already-selected Favorite row (outside drag handle),
            // then immediately click root25's reporting-tree header BEFORE ContextIdle runs.
            var favContainer = Assert.IsType<ListBoxItem>(window.FavoritesList.ItemContainerGenerator.ContainerFromIndex(0));
            window.FavoritesList.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
                Source = favContainer
            });
            ClickTreeRow(window, root25Row);

            // Drain all queued Loaded and ContextIdle callbacks: the older indirect reveal must stay cancelled.
            await LayoutAndSettleAsync(window, 1100, 720);
            Assert.Equal("root25@example.com", window.Email.Text);
            Assert.True(Math.Abs(scroll.VerticalOffset - offsetBeforeClick) <= 0.5,
                $"Expected direct click on already-selected visible header to cancel queued indirect reveal and stay at {offsetBeforeClick:F1}, got {scroll.VerticalOffset:F1}.");
            Assert.Equal(0, scroll.HorizontalOffset);

            // Positive control: the exact same Favorite click without a superseding direct tree click frames root25 in the upper third.
            window.FavoritesList.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
                Source = favContainer
            });
            await LayoutAndSettleAsync(window, 1100, 720);
            var framedHeader = HeaderBoundsInViewport(FindRealizedTreeRow(window, "root25@example.com"), viewport);
            Assert.True(Math.Abs(framedHeader.Top - viewport.ActualHeight / 3.0) <= 30,
                $"Positive control failed: expected Favorite re-click without direct tree click to frame root25 near upper third ({viewport.ActualHeight / 3.0:F1}), got Top={framedHeader.Top:F1}.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
