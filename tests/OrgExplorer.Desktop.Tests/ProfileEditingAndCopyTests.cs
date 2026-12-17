using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class ProfileEditingAndCopyTests(WpfStaFixture sta)
{
    [Fact]
    public Task Profile_copy_matrix_covers_all_nine_fields_five_gestures_two_second_expiry_missing_dashes_and_recovered_retry() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("profile-copy");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000104",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery Example","alias":"avery",
              "jobTitle":"Research\r\nengineer","department":"Research","officeBuilding":"Juniper",
              "officeNumber":"007B","officeState":"Ontario","officeCountry":"Canada",
              "linkedInProfileUrl":"https://example.com/avery","managerEmail":"morgan@example.com"},
             {"email":"morgan@example.com","displayName":"Morgan","managerEmail":"rowan@example.com"},
             {"email":"rowan@example.com","displayName":"Rowan","managerEmail":null},
             {"email":"unset@example.com","displayName":"Unset","managerEmail":null}]}
            """, seed =>
        {
            Assert.NotNull(seed.CreatePersonNote("avery@example.com", "Saved", "# Saved"));
            foreach (var owner in new[] { "morgan@example.com", "rowan@example.com" })
            {
                Assert.True(seed.BeginProfileEdit(owner));
                Assert.True(seed.StageProfileTeamName("Platform"));
                Assert.True(seed.SaveProfileEdit());
            }
        });

        var copied = "";
        var failClipboard = false;
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            chooseFolder: _ => choices.Dequeue(),
            writeClipboard: text =>
            {
                if (failClipboard) throw new ExternalException("Clipboard is held by another application.");
                copied = text;
            });
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Layout(window, 1100, 900);
            var beforeBytes = WorkspaceFixtures.Bytes(folder);

            async Task<bool> ExpireFeedbackAsync(bool checkExactThreshold)
            {
                if (window.ProfileCopyFeedback.Visibility != Visibility.Visible) return false;
                if (checkExactThreshold)
                {
                    host.CopyFeedbackClock.Advance(TimeSpan.FromMilliseconds(1999));
                    await WpfTestHost.SettleAsync(DispatcherPriority.Background);
                    Assert.Equal(Visibility.Visible, window.ProfileCopyFeedback.Visibility);
                    Assert.Equal(Visibility.Visible, window.ProfileCopyFeedbackChrome.Visibility);
                    host.CopyFeedbackClock.Advance(TimeSpan.FromMilliseconds(1));
                }
                else
                {
                    host.CopyFeedbackClock.Advance(TimeSpan.FromSeconds(2));
                }
                await WpfTestHost.WaitUntilAsync(window, () => window.ProfileCopyFeedback.Visibility == Visibility.Collapsed);
                Assert.Equal(Visibility.Collapsed, window.ProfileCopyFeedbackChrome.Visibility);
                return checkExactThreshold;
            }

            var fields = new (TextBlock Control, string Expected, string Label)[]
            {
                (window.Email, "avery@example.com", "Email"),
                (window.JobTitleValue, "Research\r\nengineer", "Job title"),
                (window.OfficeBuildingValue, "Juniper", "Office building"),
                (window.OfficeNumberValue, "007B", "Office number"),
                (window.DepartmentValue, "Research", "Department"),
                (window.OfficeStateValue, "Ontario", "Office state / province"),
                (window.OfficeCountryValue, "Canada", "Office country"),
                (window.DirectoryName, "Avery Example", "Directory name"),
                (window.AliasValue, "avery", "Alias")
            };

            var checkedThreshold = false;
            foreach (var (value, expected, label) in fields)
            {
                Assert.True(value.Focusable, $"{label} Copy field must be focusable.");
                Assert.True(KeyboardNavigation.GetIsTabStop(value), $"{label} Copy field must be a keyboard Tab stop.");
                var menu = value.ContextMenu!;
                var copyItem = menu.Items.OfType<MenuItem>().Single();
                BindingOperations.GetBindingExpression(copyItem, UIElement.IsEnabledProperty)!.UpdateTarget();
                Assert.True(copyItem.IsEnabled);
                Assert.Equal(Cursors.Hand, value.Cursor);
                Assert.Equal("Click to copy\n" + expected, value.ToolTip as string);
                Assert.Equal(expected, UIElementAutomationPeer.CreatePeerForElement(value)!.GetName());
                Assert.Equal("Click to copy", AutomationProperties.GetItemStatus(value));

                foreach (var gesture in new[] { "primary", "Enter", "Space", "menu", "invoke" })
                {
                    if (ReferenceEquals(value, window.Email) || ReferenceEquals(value, window.OfficeNumberValue))
                    {
                        if (await ExpireFeedbackAsync(!checkedThreshold))
                            checkedThreshold = true;
                    }
                    copied = "";
                    switch (gesture)
                    {
                        case "primary":
                            value.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                            {
                                RoutedEvent = UIElement.MouseLeftButtonUpEvent
                            });
                            break;
                        case "menu":
                            copyItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                            break;
                        case "invoke":
                            ((IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(value)!
                                .GetPattern(PatternInterface.Invoke)!).Invoke();
                            await WpfTestHost.WaitUntilAsync(window, () => copied == expected);
                            break;
                        case "Enter":
                            WpfTestHost.RaiseKey(window, value, Key.Enter, Keyboard.KeyDownEvent);
                            break;
                        case "Space":
                            WpfTestHost.RaiseKey(window, value, Key.Space, Keyboard.KeyDownEvent);
                            break;
                    }
                    Assert.Equal(expected, copied);
                    Assert.Equal(Visibility.Visible, window.ProfileCopyFeedback.Visibility);
                    Assert.Equal($"{label} copied.", window.ProfileCopyFeedback.Text);
                    Assert.False(window.ProfileCopyFeedback.IsHitTestVisible);
                    Assert.False(window.ProfileCopyFeedbackChrome.IsHitTestVisible);
                }
            }
            Assert.True(checkedThreshold);
            await ExpireFeedbackAsync(false);

            // Missing values on unset@example.com show neutral dash and are not copyable.
            WpfTestHost.SelectTreePerson(window, "unset@example.com");
            Assert.Equal("—", window.DepartmentValue.Text);
            Assert.NotEqual(Cursors.Hand, window.DepartmentValue.Cursor);
            copied = "unchanged";
            window.DepartmentValue.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });
            Assert.Equal("unchanged", copied);

            // Clipboard refusal & retry after SQLite recovery restores quiet reading without mutating bytes.
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "Retained recovery draft";
            using (WorkspaceFixtures.LockLocalStore(folder))
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.LocalSave.Phase == LocalSavePhase.Failed && window.NoticeRetryButton.IsEnabled);
            }
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && window.CancelProfileButton.IsEnabled);
            WpfTestHost.Click(window.CancelProfileButton);

            var invokeEmail = (IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(window.Email)!
                .GetPattern(PatternInterface.Invoke)!;
            failClipboard = true;
            copied = "";
            invokeEmail.Invoke();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.NoticeSummary.Text.Contains("Copy failed", StringComparison.Ordinal));
            Assert.Equal(Visibility.Visible, window.DismissNoticeButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.OperationalDetails.Visibility);

            failClipboard = false;
            invokeEmail.Invoke();
            await WpfTestHost.WaitUntilAsync(window, () =>
                copied == "avery@example.com" && window.ProfileCopyFeedback.Visibility == Visibility.Visible);
            await ExpireFeedbackAsync(false);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.True(model.CanSafelyClose);
            WpfTestHost.AssertWorkspaceBytesUnchanged(folder, beforeBytes);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task LinkedIn_profile_url_opens_in_browser_as_single_link_without_copy_or_separate_button_and_keeps_absent_dash_non_interactive() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("linkedin-link");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000105",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery Example",
              "linkedInProfileUrl":"https://example.com/in/avery","managerEmail":null},
             {"email":"morgan@example.com","displayName":"Morgan Example",
              "linkedInProfileUrl":"https://example.com/in/morgan","managerEmail":null},
             {"email":"unset@example.com","displayName":"Unset Person","managerEmail":null}]}
            """);

        var opened = new List<Uri>();
        Exception? openFailure = null;
        var opener = new RecordingProfileLinkOpener(uri =>
        {
            if (openFailure is not null) throw openFailure;
            opened.Add(uri);
        });
        var copied = "";
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(opener),
            chooseFolder: _ => choices.Dequeue(),
            writeClipboard: text => copied = text);
        try
        {
            var link = window.LinkedInProfileUrlValue;
            void PressLink() => link.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent
            });
            void ReleaseLink() => link.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });
            void ClickLink()
            {
                PressLink();
                ReleaseLink();
            }

            // Before any populated URL is ever loaded, the initial control state is neither focusable nor a Tab stop.
            Assert.False(link.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(link));
            Assert.Equal(AutomationControlType.Text, UIElementAutomationPeer.CreatePeerForElement(link)!.GetAutomationControlType());

            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);

            // First selecting a Person with no saved URL keeps the initial absent slot non-interactive.
            WpfTestHost.SelectTreePerson(window, "unset@example.com");
            WpfTestHost.Layout(window, 1100, 900);
            Assert.Equal("—", link.Text);
            Assert.False(link.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(link));
            Assert.Equal(AutomationControlType.Text, UIElementAutomationPeer.CreatePeerForElement(link)!.GetAutomationControlType());
            Assert.Null(UIElementAutomationPeer.CreatePeerForElement(link)!.GetPattern(PatternInterface.Invoke));

            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Layout(window, 1100, 900);

            // Never opens automatically on load or selection.
            Assert.Empty(opened);
            Assert.DoesNotContain(WpfTestHost.LogicalDescendants(window),
                e => AutomationProperties.GetAutomationId(e) == "OpenLinkedIn");

            // Populated read-mode link presentation and accessibility.
            Assert.Equal("https://example.com/in/avery", link.Text);
            Assert.Equal(TextWrapping.NoWrap, link.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, link.TextTrimming);
            Assert.Equal(Cursors.Hand, link.Cursor);
            Assert.Equal("https://example.com/in/avery", link.ToolTip as string);
            Assert.Null(link.ContextMenu);
            Assert.True(link.Focusable);
            Assert.True(KeyboardNavigation.GetIsTabStop(link));
            Assert.Equal(window.FindResource("AccentBrush"), link.Foreground);
            Assert.Equal(TextDecorations.Underline, link.TextDecorations);

            var populatedPeer = UIElementAutomationPeer.CreatePeerForElement(link)!;
            Assert.Equal(AutomationControlType.Hyperlink, populatedPeer.GetAutomationControlType());
            Assert.Equal("https://example.com/in/avery", populatedPeer.GetName());
            Assert.True(populatedPeer.IsEnabled());
            var invoke = Assert.IsAssignableFrom<IInvokeProvider>(populatedPeer.GetPattern(PatternInterface.Invoke));

            // Primary click, Enter, Space, and UIA Invoke all open the browser without copying.
            foreach (var gesture in new[] { "primary", "Enter", "Space", "invoke" })
            {
                opened.Clear();
                copied = "";
                switch (gesture)
                {
                    case "primary":
                        ClickLink();
                        break;
                    case "Enter":
                        WpfTestHost.RaiseKey(window, link, Key.Enter, Keyboard.KeyDownEvent);
                        break;
                    case "Space":
                        WpfTestHost.RaiseKey(window, link, Key.Space, Keyboard.KeyDownEvent);
                        break;
                    case "invoke":
                        invoke.Invoke();
                        await WpfTestHost.WaitUntilAsync(window, () => opened.Count == 1);
                        break;
                }
                Assert.Equal("https://example.com/in/avery", Assert.Single(opened).AbsoluteUri);
                Assert.Equal("", copied);
                Assert.Equal(Visibility.Collapsed, window.ProfileCopyFeedback.Visibility);
                Assert.Contains("Opened LinkedIn", window.StatusText.Text);
            }

            // Release without a matching press on this control, or a press cancelled by leaving, must not launch the browser.
            opened.Clear();
            ReleaseLink();
            Assert.Empty(opened);
            PressLink();
            link.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent });
            ReleaseLink();
            Assert.Empty(opened);

            // Queued UIA Invoke is discarded if selection changes to another Person's URL before the callback runs.
            opened.Clear();
            invoke.Invoke();
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            await WpfTestHost.SettleAsync(DispatcherPriority.Input);
            Assert.Empty(opened);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Layout(window, 1100, 900);

            // Entering edit mode cancels queued UIA Invoke and disables retained UIA Invoke providers.
            opened.Clear();
            invoke.Invoke();
            WpfTestHost.Click(window.EditProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Visible);
            await WpfTestHost.SettleAsync(DispatcherPriority.Input);
            Assert.Empty(opened);
            Assert.False(link.IsEnabled);
            Assert.False(populatedPeer.IsEnabled());
            Assert.Throws<ElementNotEnabledException>(() => invoke.Invoke());
            WpfTestHost.Click(window.CancelProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Collapsed);
            Assert.True(link.IsEnabled);
            Assert.True(populatedPeer.IsEnabled());

            // Browser launch failure is surfaced through workflow status without launching a bogus URL.
            opened.Clear();
            openFailure = new System.ComponentModel.Win32Exception("Browser process failed to start.");
            ClickLink();
            Assert.Empty(opened);
            Assert.Contains("LinkedIn could not be opened", window.StatusText.Text);
            openFailure = null;

            // Absent URL shows neutral dash and is not a link or Tab stop.
            WpfTestHost.SelectTreePerson(window, "unset@example.com");
            WpfTestHost.Layout(window, 1100, 900);
            Assert.Equal("—", link.Text);
            Assert.NotEqual(Cursors.Hand, link.Cursor);
            Assert.Null(link.ToolTip);
            Assert.Null(link.ContextMenu);
            Assert.False(link.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(link));
            Assert.NotEqual(window.FindResource("AccentBrush"), link.Foreground);
            Assert.Empty(link.TextDecorations);

            var absentPeer = UIElementAutomationPeer.CreatePeerForElement(link)!;
            Assert.Equal(AutomationControlType.Text, absentPeer.GetAutomationControlType());
            Assert.Equal("—", absentPeer.GetName());
            Assert.Null(absentPeer.GetPattern(PatternInterface.Invoke));

            opened.Clear();
            copied = "";
            ClickLink();
            WpfTestHost.RaiseKey(window, link, Key.Enter, Keyboard.KeyDownEvent);
            WpfTestHost.RaiseKey(window, link, Key.Space, Keyboard.KeyDownEvent);
            Assert.Empty(opened);
            Assert.Equal("", copied);

            // Edit mode has only the URL textbox (no OpenLinkedIn button), rejects non-HTTPS, and updates read mode on Save.
            WpfTestHost.Click(window.EditProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Visible);
            Assert.DoesNotContain(WpfTestHost.LogicalDescendants(window),
                e => AutomationProperties.GetAutomationId(e) == "OpenLinkedIn");

            window.LinkedInProfileUrl.Text = "http://invalid.example/unset";
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.StatusText.Text.Contains("https://", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(opened);
            Assert.Equal(Visibility.Visible, window.ProfileForm.Visibility);

            window.LinkedInProfileUrl.Text = "https://example.com/in/unset";
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Collapsed);
            Assert.Equal("https://example.com/in/unset", link.Text);
            Assert.Equal(Cursors.Hand, link.Cursor);
            Assert.True(link.Focusable);
            Assert.Equal(AutomationControlType.Hyperlink, UIElementAutomationPeer.CreatePeerForElement(link)!.GetAutomationControlType());

            ClickLink();
            Assert.Equal("https://example.com/in/unset", Assert.Single(opened).AbsoluteUri);

            // Clearing the URL and saving returns the slot to non-interactive neutral dash.
            WpfTestHost.Click(window.EditProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Visible);
            window.LinkedInProfileUrl.Text = "";
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ProfileForm.Visibility == Visibility.Collapsed);
            Assert.Equal("—", link.Text);
            Assert.False(link.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(link));
            Assert.Null(link.ToolTip);
            Assert.Equal(AutomationControlType.Text, UIElementAutomationPeer.CreatePeerForElement(link)!.GetAutomationControlType());
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        // Unavailable browser opener surfaces workflow status failure cleanly.
        var unavailableChoices = new Queue<string?>();
        var unavailableWindow = host.CreateWindow(chooseFolder: _ => unavailableChoices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(unavailableWindow, unavailableChoices, folder);
            WpfTestHost.SelectTreePerson(unavailableWindow, "avery@example.com");
            unavailableWindow.LinkedInProfileUrlValue.RaiseEvent(
                new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent
                });
            unavailableWindow.LinkedInProfileUrlValue.RaiseEvent(
                new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonUpEvent
                });
            Assert.Contains("Browser opening is unavailable", unavailableWindow.StatusText.Text);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(unavailableWindow);
        }
    });

    private sealed class RecordingProfileLinkOpener(Action<Uri> onOpen) : IProfileLinkOpener
    {
        public void Open(Uri profileUrl) => onOpen(profileUrl);
    }

    [Fact]
    public Task Manager_choices_populates_only_on_edit_demand_and_owned_team_segments_expose_distinct_attribution_and_copy() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("mgr-demand-team");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000087",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"rowan@example.com","displayName":"Rowan","managerEmail":null},
             {"email":"morgan@example.com","displayName":"Morgan","managerEmail":"rowan@example.com"},
             {"email":"avery@example.com","displayName":"Avery","managerEmail":"morgan@example.com"}]}
            """, seed =>
        {
            foreach (var owner in new[] { "morgan@example.com", "rowan@example.com" })
            {
                Assert.True(seed.BeginProfileEdit(owner));
                Assert.True(seed.StageProfileTeamName("Platform"));
                Assert.True(seed.SaveProfileEdit());
            }
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);

            // Ordinary reading must NEVER assign ManagerChoices.ItemsSource.
            var rebuilt = 0;
            var descriptor = DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(ComboBox))!;
            EventHandler onRebound = (_, _) => rebuilt++;
            descriptor.AddValueChanged(window.ManagerChoices, onRebound);
            try
            {
                WpfTestHost.SelectTreePerson(window, "morgan@example.com");
                WpfTestHost.SelectTreePerson(window, "rowan@example.com");
                WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            }
            finally { descriptor.RemoveValueChanged(window.ManagerChoices, onRebound); }
            Assert.Equal(0, rebuilt);
            Assert.Empty(window.ManagerChoices.Items);

            // Duplicate owned/inherited Team-name segments keep distinct owner attribution and bind only segment text to Copy.
            TextBlock[] TeamSegments() => WpfTestHost.VisualDescendants(window.TeamNames).OfType<TextBlock>()
                .Where(t => AutomationProperties.GetAutomationId(t) == "TeamNameSegment").ToArray();
            TextBlock[] VisibleTeamSeparators() => WpfTestHost.VisualDescendants(window.TeamNames).OfType<TextBlock>()
                .Where(t => AutomationProperties.GetAutomationId(t) == "TeamNameSeparator" && t.Visibility == Visibility.Visible)
                .ToArray();
            async Task AssertLiveTeamPeersAsync(params (string Name, string Help)[] expected)
            {
                await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                var namesPeer = UIElementAutomationPeer.CreatePeerForElement(window.TeamNames)!;
                namesPeer.ResetChildrenCache();
                var peers = WpfTestHost.AutomationPeerDescendants(namesPeer)
                    .OfType<UIElementAutomationPeer>()
                    .Where(p => p.GetAutomationId() == "TeamNameSegment")
                    .ToArray();
                Assert.Equal(expected, peers.Select(p => (p.GetName(), p.GetHelpText())).ToArray());
                Assert.All(peers, p => Assert.True(p.Owner.IsDescendantOf(window.TeamNames)));
            }

            WpfTestHost.Layout(window, 1100, 900);
            var segments = TeamSegments();
            Assert.Equal(
                [("Platform", "Owned by Morgan (morgan@example.com)"), ("Platform", "Owned by Rowan (rowan@example.com)")],
                segments.Select(s => (s.Text, AutomationProperties.GetHelpText(s))).ToArray());
            var separators = VisibleTeamSeparators();
            Assert.Single(separators);
            Assert.Equal(" > ", separators[0].Text);
            Assert.False(separators[0].Focusable);
            foreach (var segment in segments)
            {
                Assert.True(segment.Focusable && KeyboardNavigation.GetIsTabStop(segment));
                var menu = segment.ContextMenu!;
                var copyItem = Assert.Single(menu.Items.OfType<MenuItem>());
                Assert.Equal("Copy value", copyItem.Header);
                menu.PlacementTarget = segment;
                BindingOperations.GetBindingExpression(copyItem, FrameworkElement.TagProperty)!.UpdateTarget();
                Assert.Equal("Platform", copyItem.Tag);
                Assert.IsAssignableFrom<IInvokeProvider>(
                    UIElementAutomationPeer.CreatePeerForElement(segment)!.GetPattern(PatternInterface.Invoke));
            }
            await AssertLiveTeamPeersAsync(
                ("Platform", "Owned by Morgan (morgan@example.com)"),
                ("Platform", "Owned by Rowan (rowan@example.com)"));

            // Rename -> Save (reopen + live peer tree) -> Edit/Cancel (live peer tree) -> Clear (removes owned segment & separator, keeps inherited).
            WpfTestHost.Click(window.EditProfileButton);
            Assert.Equal(Visibility.Visible, window.TeamNameEditorRow.Visibility);
            Assert.Equal("Platform", window.TeamNameEditor.Text);
            Assert.True(window.TeamNameEditor.IsEnabled);
            window.TeamNameEditor.Text = "Renamed platform";
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.ProfileEdit is null && window.EditProfileButton.IsEnabled &&
                window.StatusText.Text.StartsWith("Profile saved locally.", StringComparison.Ordinal));
            using (var reopenedRename = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopenedRename.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), reopenedRename.Status);
                Assert.Equal("Renamed platform", reopenedRename.GetRelationships("morgan@example.com")!.Person.TeamName);
            }
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal(
                [("Renamed platform", "Owned by Morgan (morgan@example.com)"), ("Platform", "Owned by Rowan (rowan@example.com)")],
                TeamSegments().Select(s => (s.Text, AutomationProperties.GetHelpText(s))).ToArray());
            await AssertLiveTeamPeersAsync(
                ("Renamed platform", "Owned by Morgan (morgan@example.com)"),
                ("Platform", "Owned by Rowan (rowan@example.com)"));

            WpfTestHost.Click(window.EditProfileButton);
            WpfTestHost.Layout(window, 700, 500);
            window.TeamNameEditor.Text = "Cancelled team name";
            WpfTestHost.Click(window.CancelProfileButton);
            WpfTestHost.Layout(window, 1100, 900);
            Assert.Equal(
                [("Renamed platform", "Owned by Morgan (morgan@example.com)"), ("Platform", "Owned by Rowan (rowan@example.com)")],
                TeamSegments().Select(s => (s.Text, AutomationProperties.GetHelpText(s))).ToArray());
            await AssertLiveTeamPeersAsync(
                ("Renamed platform", "Owned by Morgan (morgan@example.com)"),
                ("Platform", "Owned by Rowan (rowan@example.com)"));

            WpfTestHost.Click(window.EditProfileButton);
            window.TeamNameEditor.Clear();
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.ProfileEdit is null && window.EditProfileButton.IsEnabled &&
                window.StatusText.Text.StartsWith("Profile saved locally.", StringComparison.Ordinal));
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal("Platform", Assert.Single(TeamSegments()).Text);
            Assert.Empty(VisibleTeamSeparators());
            await AssertLiveTeamPeersAsync(("Platform", "Owned by Rowan (rowan@example.com)"));
            using (var reopenedClear = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopenedClear.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), reopenedClear.Status);
                Assert.Null(reopenedClear.GetRelationships("morgan@example.com")!.Person.TeamName);
                Assert.Equal("Platform", reopenedClear.GetRelationships("rowan@example.com")!.Person.TeamName);
            }
            WpfTestHost.Layout(window, 1100, 900);

            // On-demand Edit populates ManagerChoices, stages explicit no-Manager across A-B-A, and Cancel does not mutate or rebind.
            WpfTestHost.Click(window.EditProfileButton);
            Assert.Equal(model.People.Count, window.ManagerChoices.Items.Count);
            Assert.Equal("rowan@example.com", model.ProfileEdit?.Basis.ManagerEmail);
            Assert.True(window.ManagerChoices.SelectedIndex > 0);
            window.ManagerChoices.SelectedIndex = 0;
            Assert.Null(model.ProfileEdit?.Draft.ManagerEmail);
            Assert.True(model.ProfileEdit?.IsDirty);
            var basis = model.ProfileEdit!.Basis;
            WpfTestHost.SelectTreePerson(window, "rowan@example.com");
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            Assert.Same(basis, model.ProfileEdit?.Basis);
            Assert.Equal(0, window.ManagerChoices.SelectedIndex);
            var sourceBeforeCancel = window.ManagerChoices.ItemsSource;
            WpfTestHost.Click(window.CancelProfileButton);
            Assert.Same(sourceBeforeCancel, window.ManagerChoices.ItemsSource);
            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("rowan@example.com", reopened.GetRelationships("morgan@example.com")!.Person.ManagerEmail);
            }

            // Re-entering Edit restores current Manager and full candidate list rather than reusing the staged no-Manager choice.
            WpfTestHost.Click(window.EditProfileButton);
            Assert.Equal(model.People.Count, window.ManagerChoices.Items.Count);
            Assert.True(window.ManagerChoices.SelectedIndex > 0);
            Assert.Equal("rowan@example.com", model.ProfileEdit?.Basis.ManagerEmail);
            Assert.Equal("rowan@example.com", model.ProfileEdit?.Draft.ManagerEmail);
            Assert.False(model.ProfileEdit?.IsDirty);
            WpfTestHost.Click(window.CancelProfileButton);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Explicit_profile_save_commits_beside_independent_invalid_note_and_rejected_save_pauses_edits_not_browsing() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("profile-explicit-save");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(folder);
        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue(), noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");

            // Rejected profile Save retains exact immutable base/draft, pauses edits while keeping browsing available.
            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "Retained legacy room";
            using (WorkspaceFixtures.LockLocalStore(folder))
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.LocalSave.Phase == LocalSavePhase.Failed && window.OpenWorkspaceButton.IsEnabled);
                await WpfTestHost.SettleAsync();
                Assert.Contains("NOT saved", window.StatusText.Text, StringComparison.Ordinal);
                Assert.Contains("browsing remains available", window.WorkflowActivity.Text, StringComparison.Ordinal);
                Assert.Equal("avery@example.com", model.ProfileEdit?.Basis.Email);
                Assert.Equal("Retained legacy room", model.ProfileEdit?.Draft.OfficeNumber);
                Assert.True(model.LocalSave.EditsPaused);
                Assert.False(model.CanEditLocalWorkspace);
                Assert.True(model.CanNavigatePeople);
                Assert.False(model.CanSafelyClose);
            }
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanEditLocalWorkspace && window.CancelProfileButton.IsEnabled);
            WpfTestHost.Click(window.CancelProfileButton);

            // Independent invalid Person note does NOT prevent explicit profile Save and survives intact.
            WpfTestHost.Click(window.PersonNotes.NewButton);
            var noteId = model.PersonNotesView.SelectedNote!.Id;
            window.PersonNotes.NoteTitle.Text = "Independent retained writing";
            window.PersonNotes.MarkdownEditor.Text = "Exact saved body";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, noteId) is null && model.CanSafelyClose);

            window.PersonNotes.NoteTitle.Text = " ";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, noteId) is { IsSaving: false, Error: not null });
            var retained = model.GetRetainedNoteDraft(NoteScope.Person, noteId)!;
            var independentError = model.LocalSaveError;

            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Research";
            Assert.True(window.SaveProfileButton.IsEnabled);
            WpfTestHost.Click(window.SaveProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.ProfileEdit is null && window.EditProfileButton.IsEnabled);

            Assert.Equal(retained, model.GetRetainedNoteDraft(NoteScope.Person, noteId));
            Assert.Equal(independentError, model.LocalSaveError);
            Assert.False(model.CanSafelyClose);
            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Research", reopened.GetRelationships("avery@example.com")!.Person.Department);
                Assert.Equal("Exact saved body", reopened.GetPersonNotes("avery@example.com", true).Single(n => n.Id == noteId).Markdown);
            }
            WpfTestHost.Click(window.PersonNotes.DiscardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Preferred_name_retention_handles_failed_default_retry_held_reconciliation_search_and_deferred_cancels() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("pref-retention");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000230",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery","managerEmail":"casey@example.com"}]}
            """, seed =>
        {
            Assert.NotNull(seed.CreatePersonNote("casey@example.com", "Recovery Person 0", "Recovery Person body 0"));
            Assert.NotNull(seed.CreateTeamNote("casey@example.com", "Recovery Team 0", "Recovery Team body 0"));
        });

        using var observer = new PhaseGateObserver();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: observer),
            chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);

            // 1. Fresh untouched Directory-name default is not retained; restoring original value stays clean.
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.EditPreferredNameButton);
            Assert.Equal("Avery", window.PreferredName.Text);
            Assert.Null(model.GetPersonTextDraft("avery@example.com", PersonTextField.PreferredName));
            window.PreferredName.Text = "Changed but not submitted";
            window.PreferredName.Text = "";
            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            Assert.True(model.CanSafelyClose);
            Assert.Equal(Visibility.Collapsed, window.PreferredNameEditorPanel.Visibility);

            // 2. Failed untouched-default Save retains exact text, original immutable base, and inline error across browsing & stale retry.
            var basis = model.GetRelationships("avery@example.com")!.Person;
            WpfTestHost.Click(window.EditPreferredNameButton);
            using (var external = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(external.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
                Assert.True(external.EditPreferredName("avery@example.com", "Delivered Preferred name"));
            }
            WpfTestHost.Click(window.SavePreferredNameButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetPersonTextDraft("avery@example.com", PersonTextField.PreferredName)?.Error is not null &&
                window.SavePreferredNameButton.IsEnabled);
            var failure = model.LocalSaveError!;
            Assert.Contains("changed externally", failure, StringComparison.Ordinal);

            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            var retained = model.GetPersonTextDraft("avery@example.com", PersonTextField.PreferredName)!;
            Assert.Equal(Visibility.Visible, window.PreferredNameEditorPanel.Visibility);
            Assert.Equal("Avery", window.PreferredName.Text);
            Assert.Equal(basis, retained.Basis);
            Assert.Equal(failure, retained.Error);
            Assert.Equal(Visibility.Visible, window.PreferredNameError.Visibility);
            Assert.Equal(failure, window.PreferredNameErrorDetails.Text);
            Assert.False(model.CanSafelyClose);

            // Retry Save BEFORE cancelling: draft must retain original immutable basis & error and not overwrite external name.
            WpfTestHost.Click(window.SavePreferredNameButton);
            Assert.False(window.SavePreferredNameButton.IsEnabled);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SavePreferredNameButton.IsEnabled &&
                model.LocalSave.OutstandingRequests == 0);
            var retried = model.GetPersonTextDraft("avery@example.com", PersonTextField.PreferredName)!;
            Assert.Equal(basis, retried.Basis);
            Assert.Equal("Avery", retried.Value);
            Assert.Equal(failure, retried.Error);
            Assert.Equal(Visibility.Visible, window.PreferredNameEditorPanel.Visibility);
            Assert.Equal(Visibility.Visible, window.PreferredNameError.Visibility);
            Assert.Contains(failure, window.PreferredNameErrorDetails.Text, StringComparison.Ordinal);
            Assert.False(model.CanSafelyClose);
            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Delivered Preferred name", reopened.GetRelationships("avery@example.com")!.Person.PreferredName);
            }

            WpfTestHost.Click(window.CancelPreferredNameButton);
            Assert.Null(model.GetPersonTextDraft("avery@example.com", PersonTextField.PreferredName));
            Assert.Equal(Visibility.Collapsed, window.PreferredNameEditorPanel.Visibility);

            // 3. Held reconciliation permits Search & inherited Team-note reading without submitting another owner's unsubmitted draft.
            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "B never submitted";
            var unsubmitted = model.ProfileEdit!;

            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "A explicitly submitted";
            var submitted = model.ProfileEdit!;
            using (WorkspaceFixtures.LockLocalStore(folder))
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.LocalSave.Phase == LocalSavePhase.Failed && window.RetryProfileButton.IsEnabled);
            }

            observer.Hold("local-sqlite-read-snapshot");
            try
            {
                WpfTestHost.Click(window.RetryProfileButton);
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);

                WpfTestHost.Layout(window, 1100, 900);
                window.TeamNotes.CurrentTeamContext.IsExpanded = true;
                var inheritedText = new TextRange(
                    window.TeamNotes.InheritedReading.Document.ContentStart,
                    window.TeamNotes.InheritedReading.Document.ContentEnd).Text;
                Assert.Contains("Recovery Team body 0", inheritedText, StringComparison.Ordinal);

                window.SearchQuery.Text = "casey@example.com";
                WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Enter);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.Email.Text == "casey@example.com" && window.SearchQuery.Text == "");
                Assert.False(window.OpenWorkspaceButton.IsEnabled);
                Assert.False(window.SaveProfileButton.IsEnabled);
            }
            finally { observer.Release(); }

            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && window.OpenWorkspaceButton.IsEnabled);
            Assert.Equal(unsubmitted, model.ProfileEdit);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            Assert.Equal(submitted, model.ProfileEdit);
            WpfTestHost.Click(window.RetryProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.ProfileEdit is null && window.EditProfileButton.IsEnabled);
            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal(submitted.Draft, reopened.GetRelationships("avery@example.com")!.Person);
                Assert.Equal(unsubmitted.Basis, reopened.GetRelationships("casey@example.com")!.Person);
            }
            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            WpfTestHost.Click(window.CancelProfileButton);

            // 4. Deferred Preferred-name Cancels during held commit retain restored newer generation & drop dismissed owner.
            foreach (var owner in new[] { "avery@example.com", "casey@example.com" })
            {
                WpfTestHost.SelectTreePerson(window, owner);
                WpfTestHost.Click(window.EditPreferredNameButton);
                window.PreferredName.Text = "Unsubmitted " + owner;
            }
            observer.Hold("local-sqlite-commit");
            try
            {
                WpfTestHost.Click(window.FavoriteButton);
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                WpfTestHost.SelectTreePerson(window, "avery@example.com");
                WpfTestHost.Click(window.CancelPreferredNameButton);
                WpfTestHost.SelectTreePerson(window, "casey@example.com");
                WpfTestHost.Click(window.CancelPreferredNameButton);
                WpfTestHost.SelectTreePerson(window, "avery@example.com");
            }
            finally { observer.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () => window.OpenWorkspaceButton.IsEnabled);
            Assert.Null(model.GetPersonTextDraft("casey@example.com", PersonTextField.PreferredName));
            Assert.Equal("Unsubmitted avery@example.com",
                model.GetPersonTextDraft("avery@example.com", PersonTextField.PreferredName)?.Value);
            WpfTestHost.Click(window.CancelPreferredNameButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
        }
        finally
        {
            observer.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Incoming_snapshot_archival_defers_behind_retained_preferred_name_draft_until_cancel_releases_adoption() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("pref-snap-defer");
        var folder = Path.Combine(host.Root, "workspace");
        var transport = Path.Combine(host.Root, "snapshots");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"88000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Directory name","preferredName":"Saved name","managerEmail":null}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        using var peer = ApplicationWorkflow.CreateFileBacked();
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            if (window.SettingsPanel.Visibility == Visibility.Visible)
                WpfTestHost.Click(window.OpenSettingsButton);
            var model = WpfTestHost.ModelOf(window);

            using (var source = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(source.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
                Assert.True(peer.OpenWorkspace(Path.Combine(host.Root, "peer")));
                WorkspaceFixtures.JoinSnapshot(source, peer, transport);
            }
            Assert.True(model.RefreshWorkspace());

            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            Assert.Equal("avery@example.com", window.Email.Text);

            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = "Retained local entry";

            Assert.True(peer.EditPreferredName("avery@example.com", "Changed externally"));
            Assert.True(peer.EditPersonArchived("avery@example.com", true));
            Assert.True(peer.SyncNow());

            model.SyncNow();
            Assert.Equal(Visibility.Visible, window.PreferredNameEditorPanel.Visibility);
            Assert.Equal("Retained local entry", window.PreferredName.Text);
            Assert.Equal("avery@example.com", window.Email.Text);
            Assert.Equal("Saved name", model.GetRelationships("avery@example.com")!.Person.PreferredName);
            Assert.False(model.GetRelationships("avery@example.com")!.Person.Archived);
            Assert.False(model.CanSafelyClose);

            WpfTestHost.Click(window.CancelPreferredNameButton);
            Assert.True(model.SyncNow());

            Assert.Equal(Visibility.Collapsed, window.PreferredNameEditorPanel.Visibility);
            using var durable = ApplicationWorkflow.CreateFileBacked();
            Assert.True(durable.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
            var adopted = durable.GetRelationships("avery@example.com")!.Person;
            Assert.True(adopted.Archived);
            Assert.Equal("Changed externally", adopted.PreferredName);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
