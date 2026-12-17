using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class ResponsiveLayoutAndSearchTests(WpfStaFixture sta)
{
    private static readonly (string Email, string DirectoryName, string? PreferredName, bool Archived, bool ArchivedManager, string? ExpectedBadge, string ExpectedHeading)[] CompactIdentityStateCases =
    [
        ("header-directory@example.com", "Avery\r\nExample", null, false, false, null, "Avery\r\nExample"),
        ("header-preferred@example.com", "Preferred Directory", "Preferred\r\nPerson", false, false, null, "Preferred\r\nPerson (Preferred Directory)"),
        ("header-archived@example.com", "Archived Example", null, true, false, null, "Archived Example"),
        ("header-archived-name@example.com", "Archived Directory", "Archived\r\nPreferred", true, true, null, "Archived\r\nPreferred (Archived Directory)"),
        ("V-header@example.com", "Vendor\r\nExample", null, false, false, "Vendor", "Vendor\r\nExample"),
        ("v-header-archived@example.com", "Archived Vendor", null, true, true, "Vendor", "Archived Vendor")
    ];

    private static JsonArray BuildCompactIdentityPeople()
    {
        var people = new JsonArray(
            new JsonObject { ["email"] = "header-manager@example.com", ["displayName"] = "ZZZ Header Manager", ["managerEmail"] = null },
            new JsonObject { ["email"] = "header-archived-manager@example.com", ["displayName"] = "ZZZ Archived Header Manager", ["managerEmail"] = null, ["archived"] = true });
        foreach (var state in CompactIdentityStateCases)
        {
            people.Add(new JsonObject
            {
                ["email"] = state.Email,
                ["displayName"] = state.DirectoryName,
                ["preferredName"] = state.PreferredName,
                ["archived"] = state.Archived,
                ["managerEmail"] = state.ArchivedManager ? "header-archived-manager@example.com" : "header-manager@example.com",
                ["jobTitle"] = "Engineer",
                ["department"] = "Research",
                ["officeBuilding"] = "Juniper",
                ["officeNumber"] = "009C",
                ["officeState"] = "Ontario",
                ["officeCountry"] = "Canada"
            });
        }
        return people;
    }

    private static void DragPeopleDivider(MainWindow window, double delta, double width = 1920, double height = 1040)
    {
        window.PeopleDivider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        window.PeopleDivider.RaiseEvent(new DragDeltaEventArgs(delta, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        WpfTestHost.Layout(window, width, height);
        window.PeopleDivider.RaiseEvent(new DragCompletedEventArgs(delta, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
        WpfTestHost.Layout(window, width, height);
    }

    private static void AssertCategoryBadgeAndGeometry(MainWindow window, string? expectedBadge, string context)
    {
        var root = (FrameworkElement)window.Content;
        var identity = window.PersonIdentity;
        var heading = window.ProfileHeading;
        var preferred = window.PreferredNameContext;
        var badgeContainer = window.PersonCategoryBadge;
        var category = window.PersonCategoryLabel;
        var peer = new TextBlockAutomationPeer(category);

        var headingTabStops = WpfTestHost.LogicalDescendants(window.ProfileHeadingRow).OfType<UIElement>()
            .Where(e => e.Visibility == Visibility.Visible && e.IsEnabled && e.Focusable && KeyboardNavigation.GetIsTabStop(e))
            .OrderBy(KeyboardNavigation.GetTabIndex)
            .ToArray();
        UIElement[] expectedStops = expectedBadge is null
            ? [heading, window.EditPreferredNameButton]
            : [heading, category, window.EditPreferredNameButton];
        Assert.Equal(expectedStops, headingTabStops);

        if (expectedBadge is null)
        {
            Assert.Equal(Visibility.Collapsed, badgeContainer.Visibility);
            Assert.Equal(Visibility.Collapsed, category.Visibility);
            Assert.Equal("", category.Text);
            Assert.Equal("", peer.GetName());
            Assert.False(category.Focusable);
            Assert.Equal(0, badgeContainer.ActualWidth);
            Assert.True(WpfTestHost.BoundsIn(root, preferred).Left - WpfTestHost.BoundsIn(root, heading).Right <= 1, context);
            Assert.True(identity.ActualHeight <= window.Photo.ActualHeight + 1, context);
            Assert.Equal(0, window.PersonScroll.ScrollableWidth);
            return;
        }

        Assert.Equal(Visibility.Visible, badgeContainer.Visibility);
        Assert.Equal(Visibility.Visible, category.Visibility);
        Assert.Equal(expectedBadge, category.Text);
        Assert.Equal($"Person category: {expectedBadge}", peer.GetName());
        Assert.True(category.Focusable && KeyboardNavigation.GetIsTabStop(category));
        Assert.Contains("classification", peer.GetHelpText(), StringComparison.Ordinal);
        Assert.Contains("not verified", peer.GetHelpText(), StringComparison.Ordinal);

        var badgeBounds = WpfTestHost.BoundsIn(root, category);
        var nameBounds = WpfTestHost.BoundsIn(root, heading);
        Assert.True(badgeBounds.Width > 0, context);
        Assert.True(badgeBounds.Left >= nameBounds.Right - 1, context);
        Assert.True(badgeBounds.Right <= WpfTestHost.BoundsIn(root, identity).Right + 1, context);
        Assert.True(identity.ActualHeight <= window.Photo.ActualHeight + 1, context);
        Assert.Equal(0, window.PersonScroll.ScrollableWidth);
    }

    [Fact]
    public Task Six_compact_identity_states_preserve_category_badge_header_height_narrow_archived_pane_and_all_ten_editors_across_seven_sizes() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("compact-identity-6x7");
        var folder = Path.Combine(host.Root, "workspace");
        var syncFolder = Path.Combine(host.Root, "sync");
        Directory.CreateDirectory(syncFolder);
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.NewGuid(),
            observedAt = "2026-11-01T17:00:00Z",
            people = BuildCompactIdentityPeople()
        }), seed =>
        {
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var root = (FrameworkElement)window.Content;
            var sevenSizes = new[]
            {
                (684d, 461d), (700d, 500d), (959d, 900d), (960d, 900d),
                (961d, 900d), (1100d, 900d), (1920d, 1040d)
            };

            foreach (var state in CompactIdentityStateCases)
            {
                window.SearchQuery.Text = state.Email;
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == state.Email));
                window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>()
                    .Single(r => r.Person.Email == state.Email);
                WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
                await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == state.Email);
                WpfTestHost.Layout(window, 684, 461);

                var managerEmail = state.ArchivedManager ? "header-archived-manager@example.com" : "header-manager@example.com";
                var relation = Assert.IsType<string>(window.Manager.Content);
                if (state.Archived) Assert.StartsWith("Last stored: ", relation, StringComparison.Ordinal);
                if (state.ArchivedManager) Assert.Contains("\u2014 Archived", relation, StringComparison.Ordinal);
                Assert.Equal($"{relation} ({managerEmail})", window.Manager.ToolTip as string);

                Assert.Equal(state.ExpectedHeading, window.ProfileHeading.Text);
                Assert.Equal(state.ExpectedHeading, window.ProfileHeading.ToolTip as string);
                Assert.True(window.ProfileHeading.ActualHeight <=
                    window.ProfileHeading.FontSize * window.ProfileHeading.FontFamily.LineSpacing + 1);

                foreach (var (w, h) in sevenSizes)
                {
                    WpfTestHost.Layout(window, w, h);
                    AssertCategoryBadgeAndGeometry(window, state.ExpectedBadge, $"{state.Email} at {w}x{h}");
                }

                WpfTestHost.Layout(window, 684, 461);
                Assert.Equal(state.Archived, window.PersonArchivalStatus.Visibility == Visibility.Visible);
                if (state.Archived)
                {
                    Assert.Equal("Archived Person", window.PersonArchivalStatus.Text);
                    WpfTestHost.Layout(window, 1920, 1040);
                    var originalPeopleWidth = window.PeoplePanel.ActualWidth;
                    DragPeopleDivider(window, window.ExplorerPanel.ActualWidth - originalPeopleWidth);
                    Assert.True(Math.Abs(window.PersonScroll.ActualWidth - 408) <= 2);
                    Assert.True(window.PersonIdentity.ActualHeight <= window.Photo.ActualHeight + 1);
                    Assert.True(window.PersonArchivalStatus.ActualWidth > 0);
                    AssertCategoryBadgeAndGeometry(window, state.ExpectedBadge, $"{state.Email} narrow archived");
                    DragPeopleDivider(window, originalPeopleWidth - window.PeoplePanel.ActualWidth);
                    WpfTestHost.Layout(window, 684, 461);
                }

                // Dirty compact inline editing keeps all 10 editors reachable inside PersonScroll without expanding PersonIdentity.
                WpfTestHost.Click(window.EditProfileButton);
                await WpfTestHost.WaitUntilAsync(window, () => window.ProfileSessionActions.Visibility == Visibility.Visible);
                try
                {
                    window.OfficeNumber.Text = "Unsaved compact-state office";
                    WpfTestHost.Layout(window, 684, 461);
                    Assert.True(window.PersonIdentity.ActualHeight <= window.Photo.ActualHeight + 1);
                    AssertCategoryBadgeAndGeometry(window, state.ExpectedBadge, $"{state.Email} inline edit");
                    foreach (var editor in new Control[]
                    {
                        window.DirectoryNameEditor, window.Alias, window.JobTitle, window.Department,
                        window.OfficeBuilding, window.OfficeNumber, window.OfficeState, window.OfficeCountry,
                        window.LinkedInProfileUrl, window.ManagerChoices
                    })
                    {
                        editor.BringIntoView();
                        WpfTestHost.Layout(window, 684, 461);
                        var bounds = WpfTestHost.BoundsIn(root, editor);
                        var viewport = WpfTestHost.BoundsIn(root, window.PersonScroll);
                        Assert.True(bounds.Top >= viewport.Top - 1 && bounds.Bottom <= viewport.Bottom + 1,
                            $"Editor '{editor.Name}' clipped for {state.Email}: editor={bounds}, viewport={viewport}.");
                    }
                }
                finally { WpfTestHost.Click(window.CancelProfileButton); }
            }
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Team_name_editor_bounds_fit_cleanly_across_all_seven_responsive_sizes_and_hidden_on_non_manager() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("team-editor-7sizes");
        var folder = Path.Combine(host.Root, "workspace");
        const string longTeamName = "Platform engineering and developer experience across the current reporting subtree";
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000301",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"alex@example.com","displayName":"Alex Example","managerEmail":null},
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":"alex@example.com"},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"}]}
            """, seed =>
        {
            foreach (var owner in new[] { "alex@example.com", "morgan@example.com" })
            {
                Assert.True(seed.BeginProfileEdit(owner));
                Assert.True(seed.StageProfileTeamName(longTeamName));
                Assert.True(seed.SaveProfileEdit());
            }
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var root = (FrameworkElement)window.Content;
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");

            void AssertEditorAt(double width, double height, string label)
            {
                WpfTestHost.Layout(window, width, height);
                var segments = WpfTestHost.VisualDescendants(window.TeamNames).OfType<TextBlock>()
                    .Where(t => AutomationProperties.GetAutomationId(t) == "TeamNameSegment").ToArray();
                Assert.Equal([longTeamName, longTeamName], segments.Select(s => s.Text).ToArray());

                WpfTestHost.Click(window.EditProfileButton);
                try
                {
                    window.TeamNameEditor.BringIntoView();
                    WpfTestHost.Layout(window, width, height);
                    Assert.True(window.TeamNameEditor.IsEnabled, label);
                    Assert.Equal(longTeamName, window.TeamNameEditor.Text);
                    var bounds = WpfTestHost.BoundsIn(root, window.TeamNameEditor);
                    var viewport = WpfTestHost.BoundsIn(root, window.PersonScroll);
                    Assert.True(bounds.Width >= 180, $"{label}: TeamNameEditor width {bounds.Width} < 180.");
                    Assert.True(bounds.Left >= viewport.Left - 1 && bounds.Right <= viewport.Right + 1 &&
                                bounds.Top >= viewport.Top - 1 && bounds.Bottom <= viewport.Bottom + 1,
                        $"{label}: TeamNameEditor clipped ({bounds} vs viewport {viewport}).");
                    Assert.Equal(Visibility.Visible, window.SaveProfileButton.Visibility);
                    Assert.Equal(Visibility.Visible, window.CancelProfileButton.Visibility);
                }
                finally { WpfTestHost.Click(window.CancelProfileButton); }
            }

            // All 6 explicit window sizes + 7th narrow-Person (408 DIP) divider state.
            AssertEditorAt(700, 500, "minimum-700x500");
            AssertEditorAt(1100, 900, "ordinary-1100x900");
            AssertEditorAt(959, 900, "boundary-959");
            AssertEditorAt(960, 900, "boundary-960");
            AssertEditorAt(961, 900, "boundary-961");
            AssertEditorAt(1920, 1040, "maximized-1920x1040");

            WpfTestHost.Layout(window, 1920, 1040);
            var originalWidth = window.PeoplePanel.ActualWidth;
            DragPeopleDivider(window, window.ExplorerPanel.ActualWidth - originalWidth);
            Assert.True(Math.Abs(window.PersonScroll.ActualWidth - 408) <= 2);
            AssertEditorAt(1920, 1040, "narrow-person-408");
            DragPeopleDivider(window, originalWidth - window.PeoplePanel.ActualWidth);

            // Non-manager direct report hides owned TeamNameEditor.
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            Assert.Equal(Visibility.Collapsed, window.TeamNameEditorRow.Visibility);
            WpfTestHost.Click(window.CancelProfileButton);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Missing_and_long_facts_keep_stable_slot_alignment_600_dip_prose_cap_anchored_identity_and_divider_nudge() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("missing-fact-slots");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000302",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery Directory","alias":"avhandle",
              "jobTitle":"Scientist","department":"Research","officeBuilding":"Juniper",
              "officeNumber":"007B","officeState":"Ontario","officeCountry":"Canada",
              "linkedInProfileUrl":"https://www.linkedin.com/in/fictitious-avery","managerEmail":null},
             {"email":"v-longread@example.com",
              "displayName":"Alexandra Reference with a deliberately long Directory name for accessible Person reading",
              "jobTitle":"Lead researcher",
              "officeBuilding":"South campus research and collaboration building with a deliberately long descriptive location",
              "officeState":"A long state or province description that must wrap without shrinking the ordinary reading type",
              "managerEmail":null}]}
            """, seed => Assert.NotNull(seed.CreatePersonNote("avery@example.com", "Long note",
            string.Join("\n\n", Enumerable.Range(1, 35).Select(i => $"Paragraph {i}: anchored identity stays visible while scrolling.")))));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);

            // Stable labelled slot alignment across responsive widths (populated vs missing facts).
            foreach (var (width, height) in new[] { (700d, 500d), (959d, 900d), (960d, 900d), (1100d, 900d), (1920d, 1040d) })
            {
                WpfTestHost.SelectTreePerson(window, "avery@example.com");
                WpfTestHost.Layout(window, width, height);
                var slots = window.FactsGrid.Children.Cast<FrameworkElement>().ToArray();
                Assert.Equal(7, slots.Length);
                var populatedLefts = slots.Select(s => s.TransformToAncestor(window.FactsGrid).Transform(new Point()).X).ToArray();

                WpfTestHost.SelectTreePerson(window, "v-longread@example.com");
                WpfTestHost.Layout(window, width, height);
                var missingLefts = slots.Select(s => s.TransformToAncestor(window.FactsGrid).Transform(new Point()).X).ToArray();
                for (var i = 0; i < slots.Length; i++)
                {
                    Assert.Equal(Visibility.Visible, slots[i].Visibility);
                    Assert.True(Math.Abs(populatedLefts[i] - missingLefts[i]) <= 1,
                        $"Slot {i} repacked at {width}x{height}: {populatedLefts[i]} -> {missingLefts[i]}.");
                }
                Assert.Equal("—", window.DepartmentValue.Text);
                Assert.Equal("—", window.OfficeCountryValue.Text);
                Assert.Equal("—", window.LinkedInProfileUrlValue.Text);
                Assert.Equal("AR", window.Photo.Placeholder.Text);
                Assert.Equal(0, window.PersonScroll.ScrollableWidth);
            }

            // Long LinkedIn URL stays single-line ellipsized without inflating facts-row height or adding horizontal scroll.
            const string longUrl = "https://www.linkedin.com/in/alexandra-reference-deliberately-long-profile-identifier-for-single-line-truncation-check";
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Visible);
            window.LinkedInProfileUrl.Text = longUrl;
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Collapsed);
            foreach (var (width, height) in new[] { (700d, 500d), (960d, 900d), (1100d, 900d), (1920d, 1040d) })
            {
                WpfTestHost.Layout(window, width, height);
                Assert.Equal(longUrl, window.LinkedInProfileUrlValue.Text);
                Assert.Equal(longUrl, window.LinkedInProfileUrlValue.ToolTip as string);
                Assert.Equal(longUrl, UIElementAutomationPeer.CreatePeerForElement(window.LinkedInProfileUrlValue)!.GetName());
                Assert.Equal(TextWrapping.NoWrap, window.LinkedInProfileUrlValue.TextWrapping);
                Assert.Equal(TextTrimming.CharacterEllipsis, window.LinkedInProfileUrlValue.TextTrimming);
                Assert.True(window.LinkedInProfileUrlValue.ActualHeight <= window.AliasValue.ActualHeight + 2,
                    $"Long LinkedIn URL wrapped at {width}x{height}: {window.LinkedInProfileUrlValue.ActualHeight} vs {window.AliasValue.ActualHeight}.");
                Assert.True(window.LinkedInProfileUrlValueRow.ActualHeight <= window.AliasValueRow.ActualHeight + 2,
                    $"Long LinkedIn slot inflated facts row at {width}x{height}: {window.LinkedInProfileUrlValueRow.ActualHeight} vs {window.AliasValueRow.ActualHeight}.");
                Assert.True(window.LinkedInProfileUrlValue.ActualWidth <= window.LinkedInProfileUrlValueRow.ActualWidth + 1);
                Assert.Equal(0, window.PersonScroll.ScrollableWidth);
            }

            // Profile search matching the long LinkedIn URL navigates back to Avery and displays the full link.
            WpfTestHost.SelectTreePerson(window, "v-longread@example.com");
            window.SearchQuery.Text = "single-line-truncation-check";
            await WpfTestHost.WaitUntilAsync(window, () => window.SearchResults.Items.Count == 1);
            window.SearchResults.SelectedIndex = 0;
            WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "avery@example.com" && window.SearchQuery.Text == "");
            Assert.Equal(longUrl, window.LinkedInProfileUrlValue.Text);

            // 600-DIP prose cap, anchored identity during scroll, headerless opaque #FAFBFC PeoplePanel, and 10-DIP keyboard divider nudge.
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Layout(window, 1920, 1040);
            Assert.True(window.PersonNotes.Reading.ActualWidth <= 600);
            Assert.True(window.PersonScroll.ScrollableHeight > 0);
            var identityBefore = WpfTestHost.BoundsIn(window.ExplorerPanel, window.PersonIdentity);
            var factsBefore = WpfTestHost.BoundsIn(window.ExplorerPanel, window.ProfileSummary);
            window.PersonScroll.ScrollToVerticalOffset(240);
            WpfTestHost.Layout(window, 1920, 1040);
            Assert.Equal(identityBefore, WpfTestHost.BoundsIn(window.ExplorerPanel, window.PersonIdentity));
            Assert.True(Math.Abs(factsBefore.Top - WpfTestHost.BoundsIn(window.ExplorerPanel, window.ProfileSummary).Top - 240) <= 1);
            Assert.Contains(WpfTestHost.VisualDescendants(window.PeoplePanel).OfType<Border>(),
                b => (b.Background as SolidColorBrush)?.Color == Color.FromRgb(0xFA, 0xFB, 0xFC));

            var peopleBefore = window.PeoplePanel.ActualWidth;
            WpfTestHost.RaiseKey(window, window.PeopleDivider, Key.Right);
            WpfTestHost.Layout(window, 1920, 1040);
            Assert.True(Math.Abs(window.PeoplePanel.ActualWidth - (peopleBefore + 10)) <= 1);
            WpfTestHost.RaiseKey(window, window.PeopleDivider, Key.Left);
            WpfTestHost.Layout(window, 1920, 1040);
            Assert.True(Math.Abs(window.PeoplePanel.ActualWidth - peopleBefore) <= 1);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(1100, 900, false)]
    [InlineData(700, 500, true)]
    public Task Forty_item_search_arrow_boundary_clamps_highlights_without_mutating_reading_and_activates_on_enter(
        double width, double height, bool compact) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("search-40-arrows");
        var folder = Path.Combine(host.Root, "workspace");
        var people = Enumerable.Range(1, 40).Select(i => new
        {
            email = $"browse{i:00}@example.com",
            displayName = $"Browse Person {i:00}",
            managerEmail = (string?)null
        }).Append(new { email = "owner@example.com", displayName = "Owner Anchor", managerEmail = (string?)null });
        Guid ownerNoteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(folder, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.NewGuid(),
            observedAt = "2026-11-01T17:00:00Z",
            people
        }), seed => ownerNoteId = seed.CreatePersonNote("owner@example.com", "Anchor reading note", "# Anchor note body")!.Id);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        // Root window.Content in a headless PresentationSource (no native HWND) so WPF's real
        // VirtualizingStackPanel.MakeVisible / ListBox.ScrollIntoView executes during arrow-key scrolling.
        using var presentation = new HeadlessPresentationSource((Visual)window.Content);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "owner@example.com");
            WpfTestHost.Layout(window, width, height);
            Assert.Equal(ownerNoteId, model.PersonNotesView.SelectedNote?.Id);
            Assert.False(model.PersonNotesView.IsEditing);
            Assert.Same(window.PersonNotes.ReadTab, window.PersonNotes.Views.SelectedItem);
            Assert.Equal(ownerNoteId.ToString(), AutomationProperties.GetHelpText(window.PersonNotes.NoteHeading));

            async Task<ScrollViewer> AssertHighlightVisibleAsync(string expectedEmail)
            {
                var highlighted = model.PeopleNavigation.HighlightedResult;
                Assert.NotNull(highlighted);
                Assert.Equal(expectedEmail, highlighted!.Person.Email);
                Assert.Same(highlighted, window.SearchResults.SelectedItem);

                var content = (FrameworkElement)window.Content;
                WpfTestHost.Layout(window, width, height);
                await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                content.UpdateLayout();

                var item = Assert.IsType<ListBoxItem>(
                    window.SearchResults.ItemContainerGenerator.ContainerFromItem(highlighted));
                Assert.True(item.IsSelected);
                Assert.Equal(Visibility.Visible, item.Visibility);

                var scrollViewer = WpfTestHost.VisualDescendants(window.SearchResults).OfType<ScrollViewer>().First();
                var viewport = (FrameworkElement)(scrollViewer.Template.FindName("PART_ScrollContentPresenter", scrollViewer) ?? scrollViewer);
                var viewportBounds = WpfTestHost.BoundsIn(content, viewport);
                var listBounds = WpfTestHost.BoundsIn(content, window.SearchResults);
                var itemBounds = WpfTestHost.BoundsIn(content, item);

                Assert.True(itemBounds.Width > 0 && itemBounds.Height > 0,
                    $"Selected search row '{expectedEmail}' had empty bounds {itemBounds} at {width}x{height}.");
                Assert.True(viewportBounds.Width > 0 && viewportBounds.Height > 0,
                    $"Search viewport had empty bounds {viewportBounds} at {width}x{height}.");
                Assert.True(
                    itemBounds.Top >= viewportBounds.Top - 0.5 && itemBounds.Bottom <= viewportBounds.Bottom + 0.5 &&
                    itemBounds.Left >= viewportBounds.Left - 0.5 && itemBounds.Right <= viewportBounds.Right + 0.5,
                    $"Selected search row '{expectedEmail}' fell outside SearchResults viewport at {width}x{height}: item={itemBounds}; viewport={viewportBounds}; offset={scrollViewer.VerticalOffset}.");
                Assert.True(
                    itemBounds.Top >= listBounds.Top - 0.5 && itemBounds.Bottom <= listBounds.Bottom + 0.5,
                    $"Selected search row '{expectedEmail}' fell outside SearchResults list bounds at {width}x{height}: item={itemBounds}; list={listBounds}.");
                return scrollViewer;
            }

            window.SearchQuery.Text = "browse";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchCount.Text == "People found: 40 — local profiles and notes");
            await AssertHighlightVisibleAsync("browse01@example.com");

            // Up at top clamps at browse01; Down advances to browse02.
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Up);
            await AssertHighlightVisibleAsync("browse01@example.com");
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
            await AssertHighlightVisibleAsync("browse02@example.com");

            // Narrowing resets highlight to browse01 across 9 matches.
            window.SearchQuery.Text = "browse0";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchCount.Text == "People found: 9 — local profiles and notes");
            await AssertHighlightVisibleAsync("browse01@example.com");

            // Full 40-item Down walk clamps at browse40, keeping every selected ListBoxItem inside the visible viewport,
            // then Up returns to browse39 without changing the open profile.
            window.SearchQuery.Text = "browse";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchCount.Text == "People found: 40 — local profiles and notes");
            await AssertHighlightVisibleAsync("browse01@example.com");
            ScrollViewer? lastScroll = null;
            for (var i = 2; i <= 40; i++)
            {
                WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
                lastScroll = await AssertHighlightVisibleAsync($"browse{i:00}@example.com");
            }
            Assert.NotNull(lastScroll);
            Assert.True(lastScroll!.ScrollableHeight > 0 && lastScroll.VerticalOffset > 0,
                $"40-result list did not scroll to keep browse40 in viewport at {width}x{height}: scrollable={lastScroll.ScrollableHeight}; offset={lastScroll.VerticalOffset}.");
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Down);
            await AssertHighlightVisibleAsync("browse40@example.com");
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Up);
            await AssertHighlightVisibleAsync("browse39@example.com");
            Assert.Equal("owner@example.com", window.Email.Text);
            Assert.Equal(ownerNoteId, model.PersonNotesView.SelectedNote?.Id);
            Assert.False(model.PersonNotesView.IsEditing);
            Assert.Same(window.PersonNotes.ReadTab, window.PersonNotes.Views.SelectedItem);
            Assert.Equal(ownerNoteId.ToString(), AutomationProperties.GetHelpText(window.PersonNotes.NoteHeading));
            Assert.Contains("Anchor note body", new TextRange(
                window.PersonNotes.Reading.Document.ContentStart,
                window.PersonNotes.Reading.Document.ContentEnd).Text, StringComparison.Ordinal);

            // Enter activates browse39, clears query, and dismisses compact overlay.
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "browse39@example.com" && window.SearchQuery.Text == "");
            WpfTestHost.Layout(window, width, height);
            if (compact) Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);

            // Empty-result Enter retains query and current Person.
            window.SearchQuery.Text = "no-person-matches-this-query";
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchCount.Text == "People found: 0 — local profiles and notes" &&
                window.SearchResults.Items.Count == 0);
            WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
            Assert.Equal("no-person-matches-this-query", window.SearchQuery.Text);
            Assert.Equal("browse39@example.com", window.Email.Text);
        }
        finally
        {
            presentation.Dispose();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Single_enter_grouped_search_and_mouse_history_work_during_held_profile_save_without_rebasing_newer_edits() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("search-during-save");
        var path = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(path);

        using var commitGate = new PhaseGateObserver();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: commitGate),
            chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window, 1100, 900);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");

            WpfTestHost.Click(window.EditProfileButton);
            var basis = model.ProfileEdit!.Basis;
            window.OfficeNumber.Text = "Submitted owner writing";
            commitGate.Hold("local-sqlite-commit");
            try
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await commitGate.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                window.OfficeNumber.Text = "Newer retained owner writing";

                window.SearchQuery.Text = "morgan@example.com";
                WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.Email.Text == "morgan@example.com" && window.SearchQuery.Text == "");

                window.SearchQuery.Text = "avery@example.com";
                WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.Email.Text == "avery@example.com" && window.SearchQuery.Text == "");

                WpfTestHost.RaiseHistoryMouse(window.OfficeNumber, forward: false);
                await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "morgan@example.com");
                WpfTestHost.RaiseHistoryMouse(window.OfficeNumber, forward: true);
                await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "avery@example.com");

                Assert.True(model.LocalSave.OutstandingRequests > 0);
                Assert.Same(basis, model.ProfileEdit?.Basis);
                Assert.Equal("Newer retained owner writing", window.OfficeNumber.Text);
            }
            finally { commitGate.Release(); }

            await WpfTestHost.WaitUntilAsync(window, () =>
                model.LocalSave.OutstandingRequests == 0 && window.CancelProfileButton.IsEnabled);
            Assert.Equal("Newer retained owner writing", window.OfficeNumber.Text);
            Assert.False(model.CanSafelyClose);
            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Submitted owner writing", reopened.GetRelationships("avery@example.com")!.Person.OfficeNumber);
            }
            WpfTestHost.Click(window.CancelProfileButton);
        }
        finally
        {
            commitGate.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public Task Grouped_search_and_mouse_history_preserve_failed_secondary_note_selection_edit_mode_error_and_basis(
        NoteScope scope) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("search-note-" + scope);
        var path = Path.Combine(host.Root, "workspace");
        Guid ongoingId = Guid.Empty;
        Guid secondaryId = Guid.Empty;
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000111",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":"manager@example.com","officeNumber":"001A"},
             {"email":"manager@example.com","displayName":"Manager","managerEmail":null}]}
            """, seed =>
        {
            ongoingId = scope == NoteScope.Person
                ? seed.CreatePersonNote("owner@example.com", "Continuing", "Ordinary saved writing")!.Id
                : seed.CreateTeamNote("owner@example.com", "Continuing", "Ordinary saved writing")!.Id;
            secondaryId = scope == NoteScope.Person
                ? seed.CreatePersonNote("owner@example.com", "Secondary", "Original secondary writing")!.Id
                : seed.CreateTeamNote("owner@example.com", "Secondary", "Original secondary writing")!.Id;
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue(), noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Layout(window, 1100, 900);
            WpfTestHost.SelectTreePerson(window, "owner@example.com");

            UserControl surface = scope == NoteScope.Person ? window.PersonNotes : window.TeamNotes;
            var otherNotes = (Expander)surface.FindName("OtherNotes");
            var notesList = (ListBox)surface.FindName("NotesList");
            var views = (TabControl)surface.FindName("Views");
            var editTab = (TabItem)surface.FindName("EditTab");
            var noteTitle = (TextBox)surface.FindName("NoteTitle");
            var markdownEditor = (TextBox)surface.FindName("MarkdownEditor");
            var noteStatus = (TextBlock)surface.FindName("NoteStatus");
            var discardButton = (Button)surface.FindName("DiscardButton");

            Assert.True(model.DesignateOngoingNote(scope, ongoingId));
            otherNotes.IsExpanded = true;
            notesList.SelectedItem = notesList.Items.Cast<OwnedNote>().Single(item => item.Id == secondaryId);
            views.SelectedItem = editTab;
            noteTitle.Text = "";
            markdownEditor.Text = $"Exact retained {scope} writing";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(scope, secondaryId)?.Error is not null);
            var retained = model.GetRetainedNoteDraft(scope, secondaryId)!;
            Assert.False(string.IsNullOrWhiteSpace(retained.Error));

            // Leave and return via grouped Search (including same-owner re-activation).
            foreach (var destination in new[] { "manager@example.com", "owner@example.com", "owner@example.com" })
            {
                window.SearchQuery.Text = destination;
                WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.Email.Text == destination && window.SearchQuery.Text == "");
            }

            // Leave and return via mouse history Back and Forward.
            WpfTestHost.RaiseHistoryMouse(markdownEditor, forward: false);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "manager@example.com");
            WpfTestHost.RaiseHistoryMouse(markdownEditor, forward: true);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "owner@example.com");

            var currentRetained = model.GetRetainedNoteDraft(scope, secondaryId);
            Assert.Equal(secondaryId, model.GetOwnedNotesView(scope).SelectedNote?.Id);
            Assert.True(model.GetOwnedNotesView(scope).IsEditing);
            Assert.Same(editTab, views.SelectedItem);
            Assert.Equal("", noteTitle.Text);
            Assert.Equal(retained.Markdown, markdownEditor.Text);
            Assert.NotNull(currentRetained);
            Assert.Same(retained.Basis, currentRetained!.Basis);
            Assert.Equal(retained.Error, currentRetained.Error);
            Assert.Equal(Visibility.Visible, noteStatus.Visibility);
            Assert.False(string.IsNullOrWhiteSpace(noteStatus.Text));
            Assert.Equal(retained.Error, AutomationProperties.GetItemStatus(surface));

            using (var independent = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(independent.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Original secondary writing",
                    independent.BeginNoteDraft(scope, "owner@example.com", secondaryId)?.Markdown);
            }

            WpfTestHost.Click(discardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    private static CompactGestureCompletion RaiseCompactSearchEnter(MainWindow window, ListBox results)
    {
        var previous = SynchronizationContext.Current ??
            throw new InvalidOperationException("Actual Enter activation requires its dispatcher synchronization context.");
        var gesture = new CompactGestureCompletion(previous);
        SynchronizationContext.SetSynchronizationContext(gesture);
        try
        {
            WpfTestHost.RaiseKey(window, results, Key.Enter);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Assert.Equal(1, gesture.Starts);
        return gesture;
    }

    private sealed class CompactGestureCompletion(SynchronizationContext dispatcher) : SynchronizationContext
    {
        // Observe the actual async-void routed handler ending on the STA dispatcher.
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int pending;
        internal int Starts { get; private set; }
        internal Task Completion => completion.Task;
        public override void Post(SendOrPostCallback callback, object? state) => dispatcher.Post(callback, state);
        public override void Send(SendOrPostCallback callback, object? state) => dispatcher.Send(callback, state);
        public override void OperationStarted()
        {
            Starts++;
            Interlocked.Increment(ref pending);
            dispatcher.OperationStarted();
        }
        public override void OperationCompleted()
        {
            dispatcher.OperationCompleted();
            if (Interlocked.Decrement(ref pending) == 0) completion.TrySetResult();
        }
    }

    public class SearchFenceProxy : DispatchProxy
    {
        private readonly object gateLock = new();
        private bool gatesClosed;
        private int activeGates;
        private TaskCompletionSource? gatesDrained;
        private int searchEntryTarget;
        private TaskCompletionSource? searchEntrySignal;
        public IApplicationWorkflow Inner = null!;
        public volatile bool HoldProfile;
        public volatile bool HoldSearch;
        public string? Query;
        public int SearchEntries;
        public TaskCompletionSource ProfileReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseProfile { get; } = new(false);
        public ManualResetEventSlim ReleaseSearch { get; } = new(false);

        public Task WaitForSearchEntriesAsync(int expectedCount)
        {
            lock (gateLock)
            {
                if (SearchEntries >= expectedCount) return Task.CompletedTask;
                searchEntryTarget = expectedCount;
                searchEntrySignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return searchEntrySignal.Task;
            }
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? result;
            try { result = targetMethod!.Invoke(Inner, args); }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            ManualResetEventSlim? release = null;
            TaskCompletionSource? entrySignal = null;
            lock (gateLock)
            {
                if (!gatesClosed && HoldProfile && targetMethod.Name == nameof(IApplicationWorkflow.SaveProfileEdit) && result is true)
                {
                    HoldProfile = false;
                    ProfileReturned.TrySetResult();
                    release = ReleaseProfile;
                }
                else if (!gatesClosed && HoldSearch && targetMethod.Name == nameof(IApplicationWorkflow.SearchPeople) && args?[0] as string == Query)
                {
                    var count = ++SearchEntries;
                    if (searchEntrySignal is not null && count >= searchEntryTarget)
                    {
                        entrySignal = searchEntrySignal;
                        searchEntrySignal = null;
                    }
                    release = ReleaseSearch;
                }
                if (release is not null) activeGates++;
            }
            entrySignal?.TrySetResult();
            if (release is not null)
            {
                try
                {
                    if (!release.Wait(TimeSpan.FromSeconds(15)))
                        throw new TimeoutException("SearchFenceProxy was not released.");
                }
                finally
                {
                    TaskCompletionSource? drained = null;
                    lock (gateLock)
                    {
                        if (--activeGates == 0 && gatesClosed) drained = gatesDrained;
                    }
                    drained?.TrySetResult();
                }
            }
            return result;
        }

        public async Task DisposeGatesAsync()
        {
            Task? drain = null;
            lock (gateLock)
            {
                gatesClosed = true;
                HoldProfile = false;
                HoldSearch = false;
                if (activeGates > 0)
                {
                    gatesDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    drain = gatesDrained.Task;
                }
            }
            ReleaseProfile.Set();
            ReleaseSearch.Set();
            if (drain is not null) await drain.WaitAsync(WpfTestHost.DefaultTimeout);
            ReleaseProfile.Dispose();
            ReleaseSearch.Dispose();
        }
    }

    [Fact]
    public Task Compact_single_enter_activates_selected_person_across_overlapping_profile_save_and_same_query_refresh() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("search-overlap");
        var path = Path.Combine(host.Root, "overlap");
        var target = CompactIdentityStateCases[0].Email;
        var batch = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.NewGuid(),
            observedAt = "2026-11-01T17:00:00Z",
            people = BuildCompactIdentityPeople()
        });
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"96000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"}]}
            """, seed =>
        {
            var preview = seed.PreviewImport(batch);
            Assert.True(preview.CanApply && seed.ApplyImport(preview.Id));
        });

        var proxy = DispatchProxy.Create<IApplicationWorkflow, SearchFenceProxy>();
        var boundary = (SearchFenceProxy)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(application: proxy, chooseFolder: _ => choices.Dequeue());
        var descriptor = DependencyPropertyDescriptor.FromProperty(UIElement.IsEnabledProperty, typeof(Button))!;
        var armEnter = false;
        var enterRequests = 0;
        var enterRaised = new TaskCompletionSource<CompactGestureCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        CompactGestureCompletion? gesture = null;
        EventHandler ready = (_, _) =>
        {
            if (!armEnter || !window.OpenWorkspaceButton.IsEnabled) return;
            armEnter = false;
            _ = window.Dispatcher.BeginInvoke(() =>
            {
                window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>()
                    .Single(result => result.Person.Email == target);
                enterRequests++;
                gesture = RaiseCompactSearchEnter(window, window.SearchResults);
                enterRaised.TrySetResult(gesture);
            }, DispatcherPriority.Send);
        };
        descriptor.AddValueChanged(window.OpenWorkspaceButton, ready);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "Committed before compact navigation";
            window.SearchQuery.Text = target;
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SearchResults.Items.Cast<PersonSearchResult>().Any(result => result.Person.Email == target));

            boundary.HoldProfile = true;
            WpfTestHost.Click(window.SaveProfileButton);
            await boundary.ProfileReturned.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

            boundary.Query = target;
            boundary.HoldSearch = true;
            armEnter = true;
            boundary.ReleaseProfile.Set();

            var completedGesture = await enterRaised.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            await boundary.WaitForSearchEntriesAsync(2).WaitAsync(WpfTestHost.DefaultTimeout);
            boundary.ReleaseSearch.Set();
            await completedGesture.Completion.WaitAsync(WpfTestHost.DefaultTimeout);

            Assert.Equal(target, window.Email.Text);
            Assert.Equal(1, enterRequests);
            using var independent = ApplicationWorkflow.CreateFileBacked();
            Assert.True(independent.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
            Assert.Equal("Committed before compact navigation",
                independent.GetRelationships("avery@example.com")!.Person.OfficeNumber);
        }
        finally
        {
            descriptor.RemoveValueChanged(window.OpenWorkspaceButton, ready);
            boundary.ReleaseProfile.Set();
            boundary.ReleaseSearch.Set();
            if (gesture is not null) await gesture.Completion.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.WaitUntilAsync(window, () => window.OpenWorkspaceButton.IsEnabled);
            await boundary.DisposeGatesAsync();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData("PendingSelection")]
    [InlineData("QueryAwayAndBack")]
    [InlineData("WorkspaceReplacement")]
    [InlineData("BrowsingAwayAndBack")]
    public Task Compact_search_activation_fences_prevent_stale_enter_from_overriding_intervening_navigation(string scenario) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("search-fence-" + scenario);
        var path = Path.Combine(host.Root, "workspace");
        var replacement = Path.Combine(host.Root, "replacement");
        var target = CompactIdentityStateCases[0].Email;
        var batchJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.NewGuid(),
            observedAt = "2026-11-01T17:00:00Z",
            people = new JsonArray(
                new JsonObject { ["email"] = "morgan@example.com", ["displayName"] = "Morgan", ["managerEmail"] = null },
                new JsonObject { ["email"] = "avery@example.com", ["displayName"] = "Avery", ["managerEmail"] = "morgan@example.com" },
                new JsonObject { ["email"] = target, ["displayName"] = "Target Person", ["managerEmail"] = null })
        });
        WpfTestHost.SeedWorkspace(path, batchJson);
        if (scenario == "WorkspaceReplacement") WpfTestHost.SeedWorkspace(replacement, batchJson);

        var proxy = DispatchProxy.Create<IApplicationWorkflow, SearchFenceProxy>();
        var boundary = (SearchFenceProxy)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(application: proxy, chooseFolder: _ => choices.Dequeue());
        CompactGestureCompletion? gesture = null;
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");

            if (scenario != "PendingSelection")
            {
                window.SearchQuery.Text = target;
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.SearchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == target));
                window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>()
                    .Single(r => r.Person.Email == target);
            }

            var originalIdentity = model.Synchronization.WorkspaceId;
            boundary.Query = target;
            boundary.HoldSearch = true;
            if (scenario == "PendingSelection")
            {
                window.SearchQuery.Text = target;
                await boundary.WaitForSearchEntriesAsync(1).WaitAsync(WpfTestHost.DefaultTimeout);
                Assert.Null(window.SearchResults.SelectedItem);
            }

            gesture = RaiseCompactSearchEnter(window, window.SearchResults);
            await boundary.WaitForSearchEntriesAsync(1).WaitAsync(WpfTestHost.DefaultTimeout);

            if (scenario == "PendingSelection")
            {
                Assert.False(gesture.Completion.IsCompleted);
            }
            else if (scenario == "QueryAwayAndBack")
            {
                window.SearchQuery.Text = "morgan@example.com";
                window.SearchQuery.Text = target;
            }
            else if (scenario == "WorkspaceReplacement")
            {
                await WpfTestHost.OpenWorkspaceAsync(window, choices, replacement);
                Assert.NotEqual(originalIdentity, model.Synchronization.WorkspaceId);
            }
            else if (scenario == "BrowsingAwayAndBack")
            {
                Assert.True(window.Manager.IsEnabled);
                WpfTestHost.Click(window.Manager);
                Assert.Equal("morgan@example.com", window.Email.Text);
                window.ReportsList.SelectedItem = window.ReportsList.Items.Cast<PersonProfile>()
                    .Single(p => p.Email == "avery@example.com");
                Assert.Equal("avery@example.com", window.Email.Text);
                Assert.Equal(target, window.SearchQuery.Text);
            }

            var expectedEmail = scenario == "PendingSelection" ? target : window.Email.Text;
            boundary.HoldSearch = false;
            boundary.ReleaseSearch.Set();
            await gesture.Completion.WaitAsync(WpfTestHost.DefaultTimeout);
            Assert.Equal(expectedEmail, window.Email.Text);
            Assert.Equal(scenario == "WorkspaceReplacement" ? replacement : path, model.Compatibility.WorkspacePath);
        }
        finally
        {
            boundary.HoldSearch = false;
            boundary.ReleaseProfile.Set();
            boundary.ReleaseSearch.Set();
            if (gesture is not null) await gesture.Completion.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.WaitUntilAsync(window, () => window.OpenWorkspaceButton.IsEnabled);
            await boundary.DisposeGatesAsync();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
