using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class UnifiedInfobarNoticesTests(WpfStaFixture sta)
{
    private static void AssertUnifiedNotice(MainWindow window, Color bg, Color border,
        bool expectDismiss, bool expectDetails, string expectedSubstring)
    {
        Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
        Assert.Equal(bg, (window.OperationalNotice.Background as SolidColorBrush)?.Color);
        Assert.Equal(border, (window.OperationalNotice.BorderBrush as SolidColorBrush)?.Color);
        Assert.Equal(expectDismiss, window.DismissNoticeButton.Visibility == Visibility.Visible);
        Assert.Equal(expectDetails, window.OperationalDetails.Visibility == Visibility.Visible);
        Assert.Contains(expectedSubstring, window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task Row_zero_legacy_strips_are_gone_and_remembered_archived_view_recovery_preserves_bytes_and_autoclears() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("unified-row0-remembered");
        var workspace = Path.Combine(host.Root, "workspace");
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """, seed =>
        {
            var note = seed.CreatePersonNote("avery@example.com", "Archived exact note", "Retained archived text")!;
            Assert.True(seed.ArchivePersonNote(note.Id));
            var prefs = new WorkspaceSettings(prefsPath);
            Assert.True(prefs.OpenWorkspace(seed, workspace, WorkspaceOpenMode.ExistingOnly));
            Assert.True(prefs.SetLastView(workspace, new RememberedView("avery@example.com", SearchSource.PersonNote, note.Id, "avery@example.com")));
        });

        var expectedPrefBytes = File.ReadAllBytes(prefsPath);
        var expectedWorkspaceBytes = OrgExplorer.TestFixtures.WorkspaceFixtures.Bytes(workspace);

        var window = host.CreateWindow(chooseFolder: _ => workspace);
        try
        {
            var model = WpfTestHost.ModelOf(window);

            // Row 0 contains only the compact toolbar DockPanel; OpeningPanel & Settings WorkspaceStartupPanel intact.
            var row0 = window.ExplorerChrome.Children.OfType<UIElement>().Where(c => Grid.GetRow(c) == 0).ToArray();
            Assert.Single(row0);
            Assert.IsType<DockPanel>(row0[0]);
            Assert.True(WpfTestHost.ContainsLogical(window.SettingsPanel, window.WorkspaceStartupPanel));

            // Remembered archived note recovery shows soft-blue dismissible notice without mutating bytes.
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.WorkflowActivity.Text == "Ready");
            Assert.Equal(Visibility.Collapsed, window.WorkspaceStartupPanel.Visibility);
            AssertUnifiedNotice(window, WpfTestHost.BlueBackground, WpfTestHost.BlueBorder,
                expectDismiss: true, expectDetails: false, "no replacement was opened");
            Assert.Equal(expectedPrefBytes, File.ReadAllBytes(prefsPath));
            WpfTestHost.AssertWorkspaceBytesUnchanged(workspace, expectedWorkspaceBytes);

            WpfTestHost.Click(window.DismissNoticeButton);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(expectedPrefBytes, File.ReadAllBytes(prefsPath));

            // Reopen re-surfaces; deliberate Person navigation auto-clears.
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.WorkflowActivity.Text == "Ready");
            AssertUnifiedNotice(window, WpfTestHost.BlueBackground, WpfTestHost.BlueBorder,
                expectDismiss: true, expectDetails: false, "unavailable or archived");

            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => model.PeopleNavigation.SelectedEmail == "casey@example.com");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Null(model.ViewRecoveryFeedback);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        // Archived remembered Person preserves LastValidView as null and auto-clears on deliberate navigation.
        var archivedWorkspace = Path.Combine(host.Root, "archived-person-workspace");
        var archivedSettings = Path.Combine(host.Root, "archived-person-settings");
        host.UseSettingsDirectory(archivedSettings);
        var archivedPrefsPath = Path.Combine(archivedSettings, "workspace-settings.json");
        WpfTestHost.SeedWorkspace(archivedWorkspace, """
            {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000004",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":"casey@example.com"},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com","archived":true}]}
            """, seed =>
        {
            var prefs = new WorkspaceSettings(archivedPrefsPath);
            Assert.True(prefs.OpenWorkspace(seed, archivedWorkspace, WorkspaceOpenMode.ExistingOnly));
            Assert.True(prefs.SetLastView(archivedWorkspace, new RememberedView("avery@example.com")));
        });
        var archivedPrefBytes = File.ReadAllBytes(archivedPrefsPath);
        var archivedWindow = host.CreateWindow(chooseFolder: _ => archivedWorkspace);
        try
        {
            var archivedModel = WpfTestHost.ModelOf(archivedWindow);
            archivedWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(archivedWindow, () =>
                archivedModel.IsWorkspaceCurrent && archivedWindow.OpeningPanel.Visibility == Visibility.Collapsed &&
                archivedWindow.WorkflowActivity.Text == "Ready");
            Assert.Null(archivedModel.PeopleNavigation.LastValidView);
            AssertUnifiedNotice(archivedWindow, WpfTestHost.BlueBackground, WpfTestHost.BlueBorder,
                expectDismiss: true, expectDetails: false, "unavailable or archived");
            Assert.Equal(archivedPrefBytes, File.ReadAllBytes(archivedPrefsPath));

            WpfTestHost.SelectTreePerson(archivedWindow, "morgan@example.com");
            await WpfTestHost.WaitUntilAsync(archivedWindow, () => archivedModel.PeopleNavigation.SelectedEmail == "morgan@example.com");
            Assert.Equal(Visibility.Collapsed, archivedWindow.OperationalNotice.Visibility);
            Assert.Null(archivedModel.ViewRecoveryFeedback);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(archivedWindow);
        }
    });

    [Fact]
    public Task Preference_read_and_write_failures_route_through_unified_infobar_with_cross_write_reconciliation() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("unified-preferences", disableStartupUpdates: false);
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000002",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """);

        var workspacePrefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        var updatePrefsPath = Path.Combine(host.SettingsDirectory, "update-settings.json");
        File.WriteAllText(workspacePrefsPath, "{corrupt-workspace-prefs");
        File.WriteAllText(updatePrefsPath, """{"schemaVersion":1,"checkOnStartup":false}""");

        var window = host.CreateWindow(chooseFolder: _ => workspace);
        try
        {
            var model = WpfTestHost.ModelOf(window);
            Assert.Equal(Visibility.Collapsed, window.WorkspaceStartupPanel.Visibility);
            AssertUnifiedNotice(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                expectDismiss: true, expectDetails: false, "Workspace preferences could not be read");
            WpfTestHost.Click(window.DismissNoticeButton);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.WorkflowActivity.Text == "Ready");
            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            AssertUnifiedNotice(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                expectDismiss: true, expectDetails: false, "startup preference was NOT saved");

            File.Delete(workspacePrefsPath);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => model.PeopleNavigation.SelectedEmail == "avery@example.com");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // Locked view preference -> single deduplicated line, re-surfaces on fresh failure, cleared by pane save!
            using (File.Open(workspacePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                WpfTestHost.SelectTreePerson(window, "casey@example.com");
                await WpfTestHost.WaitUntilAsync(window, () => model.PeopleNavigation.SelectedEmail == "casey@example.com");
                AssertUnifiedNotice(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                    expectDismiss: true, expectDetails: false, "NOT remembered");
                Assert.Single(window.NoticeSummary.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                WpfTestHost.Click(window.DismissNoticeButton);
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
                WpfTestHost.SelectTreePerson(window, "avery@example.com");
                await WpfTestHost.WaitUntilAsync(window, () => model.PeopleNavigation.SelectedEmail == "avery@example.com");
                AssertUnifiedNotice(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                    expectDismiss: true, expectDetails: false, "NOT remembered");
            }
            WpfTestHost.Layout(window, 1100, 900);
            WpfTestHost.RaiseKey(window, window.PeopleDivider, Key.Right);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Null(model.ViewPreferenceFeedback);
            Assert.Null(model.LayoutPreferenceFeedback);

            // Locked pane preference -> cleared by subsequent successful Person navigation!
            using (File.Open(workspacePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                WpfTestHost.RaiseKey(window, window.PeopleDivider, Key.Left);
                AssertUnifiedNotice(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                    expectDismiss: true, expectDetails: false, "Pane proportions were NOT saved");
                Assert.Single(window.NoticeSummary.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            }
            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            await WpfTestHost.WaitUntilAsync(window, () => model.PeopleNavigation.SelectedEmail == "casey@example.com");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // Locked update preference -> visible in UpdateGuidance & OperationalNotice, checkbox reverts, auto-clears on retry.
            using (File.Open(updatePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                window.StartupUpdateChecks.IsChecked = true;
                AssertUnifiedNotice(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                    expectDismiss: true, expectDetails: false, "Update preference was not saved");
                Assert.Contains("Update preference was not saved", window.UpdateGuidance.Text, StringComparison.Ordinal);
                Assert.False(window.StartupUpdateChecks.IsChecked);
                WpfTestHost.Click(window.DismissNoticeButton);
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
                Assert.Contains("Update preference was not saved", window.UpdateGuidance.Text, StringComparison.Ordinal);
            }
            window.StartupUpdateChecks.IsChecked = true;
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.DoesNotContain("Update preference was not saved", window.UpdateGuidance.Text, StringComparison.Ordinal);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        // Corrupt update-settings.json on startup surfaces in OperationalNotice and UpdateGuidance.
        var corruptDir = Path.Combine(host.Root, "corrupt-update");
        host.UseSettingsDirectory(corruptDir, disableStartupUpdates: false);
        File.WriteAllText(Path.Combine(corruptDir, "update-settings.json"), "{corrupt-update");
        var corruptWindow = host.CreateWindow();
        try
        {
            AssertUnifiedNotice(corruptWindow, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                expectDismiss: true, expectDetails: false, "Update preferences could not be read");
            Assert.Contains("Update preferences could not be read", corruptWindow.UpdateGuidance.Text, StringComparison.Ordinal);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(corruptWindow);
        }
    });

    [Fact]
    public Task Update_restart_journal_notices_route_unconfirmed_failed_and_confirmed_restarts_truthfully() => sta.RunAsync(async () =>
    {
        Assert.Null(typeof(MainWindow).Assembly.GetType("OrgExplorer.Desktop.UpdateBoundary"));

        using var host = new WpfTestHost("unified-restart-journal");
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(workspace);
        var installedVersion = typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

        // 1. Unconfirmed restart (target version > installed) -> dismissible amber notice, UpdateGuidance retains text.
        var unconfirmedDir = Path.Combine(host.Root, "unconfirmed");
        host.UseSettingsDirectory(unconfirmedDir);
        File.WriteAllText(Path.Combine(unconfirmedDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = "9999.0.0", Workspace = workspace, Pending = true, Failed = false, Message = "Pending restart"
        }));
        var unconfirmedWindow = host.CreateWindow(chooseFolder: _ => workspace);
        try
        {
            var model = WpfTestHost.ModelOf(unconfirmedWindow);
            unconfirmedWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(unconfirmedWindow, () =>
                model.IsWorkspaceCurrent && unconfirmedWindow.OpeningPanel.Visibility == Visibility.Collapsed);
            AssertUnifiedNotice(unconfirmedWindow, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder,
                expectDismiss: true, expectDetails: false, "installation/restart was not confirmed");
            WpfTestHost.Click(unconfirmedWindow.DismissNoticeButton);
            Assert.Equal(Visibility.Collapsed, unconfirmedWindow.OperationalNotice.Visibility);
            Assert.Contains("installation/restart was not confirmed", unconfirmedWindow.UpdateGuidance.Text, StringComparison.Ordinal);
        }
        finally { await WpfTestHost.CloseWindowCleanlyAsync(unconfirmedWindow); }

        // 2. Non-independent workspace path in pending receipt -> updateRecoveryError surfaces in OperationalNotice.
        var recoveryErrDir = Path.Combine(host.Root, "recovery-error");
        host.UseSettingsDirectory(recoveryErrDir);
        File.WriteAllText(Path.Combine(recoveryErrDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = installedVersion,
            Workspace = Path.Combine(AppContext.BaseDirectory, "non-independent-workspace"),
            Pending = true, Failed = false, Message = "Pending restart"
        }));
        var recoveryErrWindow = host.CreateWindow(chooseFolder: _ => workspace);
        try
        {
            recoveryErrWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(recoveryErrWindow, () =>
                recoveryErrWindow.OpeningPanel.Visibility == Visibility.Collapsed &&
                recoveryErrWindow.UpdateGuidance.Text.Contains("Update restart/Workspace recovery failed", StringComparison.Ordinal));
            if (recoveryErrWindow.SettingsPanel.Visibility == Visibility.Visible)
                WpfTestHost.Click(recoveryErrWindow.OpenSettingsButton);
            Assert.Equal(Visibility.Visible, recoveryErrWindow.OperationalNotice.Visibility);
            Assert.Contains("Update restart/Workspace recovery failed", recoveryErrWindow.NoticeSummary.Text, StringComparison.Ordinal);
        }
        finally { await WpfTestHost.CloseWindowCleanlyAsync(recoveryErrWindow); }

        // 3. Confirmed restart (installed >= target, valid workspace) -> OperationalNotice stays Collapsed.
        var confirmedDir = Path.Combine(host.Root, "confirmed");
        host.UseSettingsDirectory(confirmedDir);
        File.WriteAllText(Path.Combine(confirmedDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = installedVersion, Workspace = workspace, Pending = true, Failed = false, Message = "Pending restart"
        }));
        var confirmedWindow = host.CreateWindow(chooseFolder: _ => workspace);
        try
        {
            var model = WpfTestHost.ModelOf(confirmedWindow);
            confirmedWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(confirmedWindow, () =>
                model.IsWorkspaceCurrent && confirmedWindow.OpeningPanel.Visibility == Visibility.Collapsed &&
                confirmedWindow.WorkflowActivity.Text == "Ready");
            Assert.Equal(Visibility.Collapsed, confirmedWindow.OperationalNotice.Visibility);
        }
        finally { await WpfTestHost.CloseWindowCleanlyAsync(confirmedWindow); }
    });
}
