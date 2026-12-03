using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using OrgExplorer.Workflow.Updates;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static readonly Color UnifiedAmberBackground = Color.FromRgb(0xFF, 0xF4, 0xDC);
    private static readonly Color UnifiedAmberBorder = Color.FromRgb(0xE6, 0xD3, 0xAB);
    private static readonly Color UnifiedBlueBackground = Color.FromRgb(0xEA, 0xF3, 0xFF);
    private static readonly Color UnifiedBlueBorder = Color.FromRgb(0xB6, 0xD4, 0xFE);

    private static void VerifyUnifiedInfobarNoticesContracts(Type windowType, string root)
    {
        var previousSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        try
        {
            void UseIsolatedSettings(string name, bool writeDisabledUpdates = true)
            {
                var dir = Path.Combine(root, "settings-" + name);
                Directory.CreateDirectory(dir);
                if (writeDisabledUpdates)
                    File.WriteAllText(Path.Combine(dir, "update-settings.json"),
                        """{"schemaVersion":1,"checkOnStartup":false}""");
                Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", dir);
            }

            UseIsolatedSettings("row0-and-remembered-view");
            VerifyRow0EliminationAndRememberedViewRecovery(windowType, root);
            UseIsolatedSettings("preference-failures", writeDisabledUpdates: false);
            VerifyPreferenceFailureNotices(windowType, root);
            VerifyUpdateNoticeRouting(windowType, root);
            Console.WriteLine("PASS: unified Row-0 notice elimination, remembered-view recovery, preference failures, and update notice routing verified without a native window.");
        }
        finally { Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettings); }
    }

    private static void AssertUnifiedNoticeState(Window window, string stage, Color expectedBg, Color expectedBorder,
        bool expectDismiss, bool expectDetails, string expectedSubstring)
    {
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        var notice = Control<GroupBox>("OperationalNotice");
        if (notice.Visibility != Visibility.Visible)
            throw new InvalidOperationException($"{stage}: OperationalNotice must be Visible.");
        var bg = (notice.Background as SolidColorBrush)?.Color;
        var border = (notice.BorderBrush as SolidColorBrush)?.Color;
        if (bg != expectedBg || border != expectedBorder)
            throw new InvalidOperationException($"{stage}: expected tone bg={expectedBg}/border={expectedBorder}, got bg={bg}/border={border}.");
        var dismissVisible = Control<Button>("DismissNoticeButton").Visibility == Visibility.Visible;
        if (dismissVisible != expectDismiss)
            throw new InvalidOperationException($"{stage}: expected DismissNoticeButton visible={expectDismiss}, got {dismissVisible} (summary='{Control<TextBlock>("NoticeSummary").Text}').");
        var detailsVisible = Control<Expander>("OperationalDetails").Visibility == Visibility.Visible;
        if (detailsVisible != expectDetails)
            throw new InvalidOperationException($"{stage}: expected OperationalDetails visible={expectDetails}, got {detailsVisible} (summary='{Control<TextBlock>("NoticeSummary").Text}').");
        var summary = Control<TextBlock>("NoticeSummary").Text;
        if (!summary.Contains(expectedSubstring, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{stage}: NoticeSummary did not contain '{expectedSubstring}'. Actual='{summary}'.");
    }

    private static void VerifyRow0EliminationAndRememberedViewRecovery(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "remembered-view-workspace");
        var settingsDir = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")!;
        var preferencesPath = Path.Combine(settingsDir, "workspace-settings.json");
        Guid archivedNoteId;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000001",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id))
                throw new InvalidOperationException("Seed failed: " + seed.Status);
            var note = seed.CreatePersonNote("avery@example.com", "Archived exact note", "Retained archived text")!;
            archivedNoteId = note.Id;
            if (!seed.ArchivePersonNote(archivedNoteId))
                throw new InvalidOperationException("Could not archive note: " + seed.Status);
        }

        var seededPreferences = new WorkspaceSettings(preferencesPath);
        var remembered = new RememberedView("avery@example.com", SearchSource.PersonNote, archivedNoteId, "avery@example.com");
        using (var prep = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seededPreferences.OpenWorkspace(prep, workspace, WorkspaceOpenMode.ExistingOnly) ||
                !seededPreferences.SetLastView(workspace, remembered))
                throw new InvalidOperationException(seededPreferences.PreferenceError ?? prep.Status);
        }
        var expectedPrefBytes = File.ReadAllBytes(preferencesPath);
        var expectedWorkspaceBytes = WorkspaceFixtures.Bytes(workspace);

        var nextFolder = (string?)workspace;
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => nextFolder),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;

        try
        {
            // 1. Zero legacy Row-0 status strips remain; ExplorerChrome Row 0 contains ONLY the compact toolbar DockPanel.
            foreach (var removed in new[] { "UpdateSummary", "ViewPreferenceStatus", "PanePreferenceStatus" })
                if (window.FindName(removed) is not null)
                    throw new InvalidOperationException($"Legacy Row-0 strip '{removed}' must be removed from MainWindow.xaml.");
            var chrome = Control<Grid>("ExplorerChrome");
            var row0Children = chrome.Children.OfType<UIElement>().Where(child => Grid.GetRow(child) == 0).ToArray();
            if (row0Children.Length != 1 || row0Children[0] is not DockPanel)
                throw new InvalidOperationException($"ExplorerChrome Row 0 must contain only the compact toolbar DockPanel, got {row0Children.Length} child(ren): {string.Join(", ", row0Children.Select(c => c.GetType().Name))}.");

            // 2. #191 OpeningPanel and in-Settings WorkspaceStartupPanel remain intact.
            static bool ContainsLogical(DependencyObject parent, DependencyObject? child)
            {
                for (; child is not null; child = LogicalTreeHelper.GetParent(child))
                    if (ReferenceEquals(parent, child)) return true;
                return false;
            }
            if (window.FindName("OpeningPanel") is not FrameworkElement ||
                window.FindName("WorkspaceStartupPanel") is not FrameworkElement startupPanel ||
                !ContainsLogical(Control<FrameworkElement>("SettingsPanel"), startupPanel))
                throw new InvalidOperationException("#191 OpeningPanel and in-Settings WorkspaceStartupPanel must remain intact.");

            // 3. Launching with an archived remembered exact note opens OperationalNotice in soft blue (dismissible),
            // preserves preference and Workspace bytes, and keeps WorkspaceStartupPanel collapsed.
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("WorkspaceStartupPanel").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Valid Workspace with unavailable remembered note must keep WorkspaceStartupPanel collapsed.");
            AssertUnifiedNoticeState(window, "remembered-archived-note-recovery",
                UnifiedBlueBackground, UnifiedBlueBorder, expectDismiss: true, expectDetails: false, "no replacement was opened");
            if (!expectedPrefBytes.SequenceEqual(File.ReadAllBytes(preferencesPath)))
                throw new InvalidOperationException("Remembered-note recovery modified workspace-settings.json.");
            AssertWorkspaceBytes(workspace, expectedWorkspaceBytes);

            // Dismissing hides OperationalNotice without replacing preferences or mutating Workspace bytes.
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing soft-blue remembered-view notice must collapse OperationalNotice.");
            if (!expectedPrefBytes.SequenceEqual(File.ReadAllBytes(preferencesPath)))
                throw new InvalidOperationException("Dismissing remembered-view notice mutated workspace-settings.json.");
            AssertWorkspaceBytes(workspace, expectedWorkspaceBytes);

            // Reopening the same Workspace re-surfaces the soft-blue remembered-view notice, and deliberate Person navigation auto-clears it.
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertUnifiedNoticeState(window, "remembered-archived-note-resurfaced",
                UnifiedBlueBackground, UnifiedBlueBorder, expectDismiss: true, expectDetails: false, "unavailable or archived");

            var casey = model.ReportingRoots.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, casey, TreeView.SelectedItemChangedEvent));
            PumpUntil(() => model.PeopleNavigation.SelectedEmail == "casey@example.com");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                model.ViewRecoveryFeedback is not null)
                throw new InvalidOperationException("Deliberate Person navigation must auto-clear remembered-view OperationalNotice.");

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Unified notice verification must not create a native window.");
        }
        finally { ClosePublishedCompiledWindow(window); }

        // 4. Launching with an archived remembered Person retains preferences/bytes, keeps LastValidView unset,
        // shows dismissible soft-blue OperationalNotice, and auto-clears on deliberate Person navigation.
        var archivedPersonWorkspace = Path.Combine(root, "remembered-archived-person-workspace");
        var archivedPersonSettings = Path.Combine(root, "settings-remembered-archived-person");
        Directory.CreateDirectory(archivedPersonSettings);
        File.WriteAllText(Path.Combine(archivedPersonSettings, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        var archivedPrefsPath = Path.Combine(archivedPersonSettings, "workspace-settings.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(archivedPersonWorkspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000004",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":"casey@example.com"},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com","archived":true}]}
                """).Id))
                throw new InvalidOperationException("Seed failed: " + seed.Status);
            var prefs = new WorkspaceSettings(archivedPrefsPath);
            if (!prefs.OpenWorkspace(seed, archivedPersonWorkspace, WorkspaceOpenMode.ExistingOnly) ||
                !prefs.SetLastView(archivedPersonWorkspace, new RememberedView("avery@example.com")))
                throw new InvalidOperationException(prefs.PreferenceError ?? seed.Status);
        }
        var archivedPrefBytes = File.ReadAllBytes(archivedPrefsPath);
        var archivedWsBytes = WorkspaceFixtures.Bytes(archivedPersonWorkspace);
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", archivedPersonSettings);
        var archivedPersonWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => archivedPersonWorkspace),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T CtrlP<T>(string name) where T : FrameworkElement => (T)archivedPersonWindow.FindName(name);
        var archivedModel = (WorkspaceViewModel)CtrlP<TreeView>("PeopleList").DataContext;
        try
        {
            archivedPersonWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => archivedModel.IsWorkspaceCurrent &&
                CtrlP<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                CtrlP<TextBlock>("WorkflowActivity").Text == "Ready");
            if (archivedModel.PeopleNavigation.LastValidView is not null)
                throw new InvalidOperationException("Archived remembered Person recovery must not overwrite LastValidView.");
            AssertUnifiedNoticeState(archivedPersonWindow, "remembered-archived-person-recovery",
                UnifiedBlueBackground, UnifiedBlueBorder, expectDismiss: true, expectDetails: false, "unavailable or archived");
            if (!archivedPrefBytes.SequenceEqual(File.ReadAllBytes(archivedPrefsPath)))
                throw new InvalidOperationException("Archived remembered Person recovery mutated workspace-settings.json.");
            AssertWorkspaceBytes(archivedPersonWorkspace, archivedWsBytes);

            var morganNode = archivedModel.ReportingRoots.Single().Reports.Single();
            CtrlP<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, morganNode, TreeView.SelectedItemChangedEvent));
            PumpUntil(() => archivedModel.PeopleNavigation.SelectedEmail == "morgan@example.com");
            if (CtrlP<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                archivedModel.ViewRecoveryFeedback is not null)
                throw new InvalidOperationException("Deliberate Person navigation must auto-clear archived remembered Person notice.");
        }
        finally { ClosePublishedCompiledWindow(archivedPersonWindow); }
    }

    private static void VerifyPreferenceFailureNotices(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "preference-failure-workspace");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000002",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id))
                throw new InvalidOperationException("Seed failed: " + seed.Status);
        }

        var settingsDir = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")!;
        var workspacePrefsPath = Path.Combine(settingsDir, "workspace-settings.json");
        var updatePrefsPath = Path.Combine(settingsDir, "update-settings.json");

        // 1. Corrupt workspace-settings.json on startup -> standalone workspaceSettings.PreferenceError in warm amber infobar (dismissible),
        // WorkspaceStartupPanel stays Collapsed; corrupt write on Workspace open re-surfaces with Settings closed; valid save auto-clears!
        File.WriteAllText(workspacePrefsPath, "{corrupt-workspace-prefs");
        File.WriteAllText(updatePrefsPath, """{"schemaVersion":1,"checkOnStartup":false}""");

        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var content = (FrameworkElement)window.Content;
        void LayoutWide()
        {
            content.Measure(new Size(1100, 900));
            content.Arrange(new Rect(0, 0, 1100, 900));
            content.UpdateLayout();
        }
        try
        {
            if (Control<FrameworkElement>("WorkspaceStartupPanel").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Standalone preference read failure must not show #191 WorkspaceStartupPanel.");
            AssertUnifiedNoticeState(window, "corrupt-workspace-prefs-startup",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "Workspace preferences could not be read");
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing startup workspace-preference error must collapse OperationalNotice.");
            if (File.ReadAllText(workspacePrefsPath) != "{corrupt-workspace-prefs")
                throw new InvalidOperationException("Dismissing preference notice must not modify workspace-settings.json.");

            // Opening a valid Workspace while workspace-settings.json is still corrupt -> Workspace opens (Settings closes!),
            // startup preference write fails -> re-surfaces in OperationalNotice even with Settings closed!
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Successful Workspace open must close SettingsPanel.");
            AssertUnifiedNoticeState(window, "corrupt-workspace-prefs-on-open",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "startup preference was NOT saved");

            // Restore valid preferences and navigate to Avery -> successful write auto-clears the startup preference error!
            File.Delete(workspacePrefsPath);
            var casey = model.ReportingRoots.Single();
            var avery = casey.Reports.Single();
            void SelectPerson(ReportingNode node) =>
                Control<TreeView>("PeopleList").RaiseEvent(
                    new RoutedPropertyChangedEventArgs<object>(null!, node, TreeView.SelectedItemChangedEvent));
            SelectPerson(avery);
            PumpUntil(() => model.PeopleNavigation.SelectedEmail == "avery@example.com");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Subsequent successful preference write must auto-clear Workspace preference error.");

            // 2. View preference write failure (locked workspace-settings.json):
            // warm amber, dismissible, single deduplicated line, re-surfaces on fresh identical failure, auto-clears on successful write!
            using (File.Open(workspacePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                SelectPerson(casey);
                PumpUntil(() => model.PeopleNavigation.SelectedEmail == "casey@example.com");
                AssertUnifiedNoticeState(window, "locked-view-pref-first",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "NOT remembered");
                if (Control<TextBlock>("NoticeSummary").Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length != 1)
                    throw new InvalidOperationException("View preference failure duplicated in NoticeSummary: " + Control<TextBlock>("NoticeSummary").Text);
                Invoke("DismissNoticeButton");
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Dismissing view preference failure must collapse OperationalNotice.");
                // Fresh identical failure re-surfaces!
                SelectPerson(avery);
                PumpUntil(() => model.PeopleNavigation.SelectedEmail == "avery@example.com");
                AssertUnifiedNoticeState(window, "locked-view-pref-resurfaced",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "NOT remembered");
            }
            SelectPerson(casey);
            PumpUntil(() => model.PeopleNavigation.SelectedEmail == "casey@example.com");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                model.ViewPreferenceFeedback is not null)
                throw new InvalidOperationException("Subsequent successful view preference write must auto-clear OperationalNotice.");

            // 3. Pane preference write failure (locked workspace-settings.json):
            // warm amber, dismissible, single deduplicated line, re-surfaces on fresh identical failure, auto-clears on successful write!
            LayoutWide();
            var divider = Control<FrameworkElement>("PeopleDivider");
            void NudgeDivider(Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, new UnshownInputSource { RootVisual = content }, 0, key)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                };
                divider.RaiseEvent(args);
            }
            using (File.Open(workspacePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                NudgeDivider(Key.Right);
                AssertUnifiedNoticeState(window, "locked-pane-pref-first",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "Pane proportions were NOT saved");
                if (Control<TextBlock>("NoticeSummary").Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length != 1)
                    throw new InvalidOperationException("Pane preference failure duplicated in NoticeSummary: " + Control<TextBlock>("NoticeSummary").Text);
                Invoke("DismissNoticeButton");
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Dismissing pane preference failure must collapse OperationalNotice.");
                // Fresh identical failure re-surfaces!
                NudgeDivider(Key.Left);
                AssertUnifiedNoticeState(window, "locked-pane-pref-resurfaced",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "Pane proportions were NOT saved");
            }
            NudgeDivider(Key.Right);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                model.LayoutPreferenceFeedback is not null)
                throw new InvalidOperationException("Subsequent successful pane preference write must auto-clear OperationalNotice.");

            // 4. Update preference write failure (locked update-settings.json):
            // warm amber, dismissible, visible in BOTH UpdateGuidance and OperationalNotice, re-surfaces on fresh failure, auto-clears on successful toggle!
            var checkbox = Control<CheckBox>("StartupUpdateChecks");
            using (File.Open(updatePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                checkbox.IsChecked = true;
                AssertUnifiedNoticeState(window, "locked-update-pref-first",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "Update preference was not saved");
                if (!Control<TextBlock>("UpdateGuidance").Text.Contains("Update preference was not saved", StringComparison.Ordinal))
                    throw new InvalidOperationException("UpdateGuidance must also remain explicit on update preference save failure.");
                if (checkbox.IsChecked != false)
                    throw new InvalidOperationException("Failed update preference save must retain the previous setting.");
                Invoke("DismissNoticeButton");
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Dismissing update preference failure must collapse OperationalNotice.");
                if (!Control<TextBlock>("UpdateGuidance").Text.Contains("Update preference was not saved", StringComparison.Ordinal))
                    throw new InvalidOperationException("Dismissing OperationalNotice must not erase UpdateGuidance.");
                // Fresh identical failure re-surfaces!
                checkbox.IsChecked = true;
                AssertUnifiedNoticeState(window, "locked-update-pref-resurfaced",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "Update preference was not saved");
            }
            checkbox.IsChecked = true;
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                Control<TextBlock>("UpdateGuidance").Text.Contains("Update preference was not saved", StringComparison.Ordinal))
                throw new InvalidOperationException("Subsequent successful update preference write must auto-clear OperationalNotice and UpdateGuidance.");
        }
        finally { ClosePublishedCompiledWindow(window); }

        // 5. Corrupt update-settings.json read failure on launch surfaces immediately in warm amber OperationalNotice (dismissible)!
        var corruptUpdateDir = Path.Combine(root, "settings-corrupt-update-prefs");
        Directory.CreateDirectory(corruptUpdateDir);
        File.WriteAllText(Path.Combine(corruptUpdateDir, "update-settings.json"), "{corrupt-update-prefs");
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", corruptUpdateDir);
        var corruptWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => null),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        try
        {
            AssertUnifiedNoticeState(corruptWindow, "corrupt-update-prefs-startup",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "Update preferences could not be read");
            if (!((TextBlock)corruptWindow.FindName("UpdateGuidance")).Text.Contains("Update preferences could not be read", StringComparison.Ordinal))
                throw new InvalidOperationException("UpdateGuidance must remain explicit on update preference read failure.");
            ((Button)corruptWindow.FindName("DismissNoticeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((FrameworkElement)corruptWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing startup update preference read error must collapse OperationalNotice.");
        }
        finally { ClosePublishedCompiledWindow(corruptWindow); }
    }

    private sealed class ControlledReleaseFeed(Func<CancellationToken, Task<byte[]>> handler) : IReleaseFeed
    {
        public Func<CancellationToken, Task<byte[]>> Handler { get; set; } = handler;
        public Task<byte[]> ReadManifestAsync(CancellationToken cancellationToken) => Handler(cancellationToken);
    }

    private sealed class ControlledPackageTransport(Func<AuthorizedRelease, CancellationToken, Task<Stream>> handler) : IReleasePackageTransport
    {
        public Func<AuthorizedRelease, CancellationToken, Task<Stream>> Handler { get; set; } = handler;
        public Task<Stream> OpenPackageAsync(AuthorizedRelease release, CancellationToken cancellationToken) =>
            Handler(release, cancellationToken);
    }

    private sealed class ControlledUpdateRestart(Action<AuthorizedRelease, string, string?> handler) : IUpdateRestart
    {
        public Action<AuthorizedRelease, string, string?> Handler { get; set; } = handler;
        public void ApplyAndRestart(AuthorizedRelease release, string packagePath, string? workspace) =>
            Handler(release, packagePath, workspace);
    }

    private static Window CreateWindowWithUpdateBoundary(Type windowType, string? workspaceFolder,
        Func<UpdateTrust> readTrust, Func<UpdateTrust, IReleaseFeed> createFeed,
        IReleasePackageTransport? transport = null, IUpdateRestart? restart = null, Version? installedVersion = null)
    {
        var boundaryType = windowType.Assembly.GetType("OrgExplorer.Desktop.UpdateBoundary", throwOnError: true)!;
        var boundary = Activator.CreateInstance(boundaryType,
            [readTrust, createFeed, transport, restart, installedVersion])!;
        return (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspaceFolder),
                (Action<string>)(_ => { }), new SnapshotClock(), TimeProvider.System, boundary], null)!;
    }

    private static void VerifyUpdateNoticeRouting(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "updates-workspace");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"99000000-0000-4000-8000-000000000003",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id))
                throw new InvalidOperationException("Seed failed: " + seed.Status);
        }

        string PrepareSettings(string name, bool rememberWorkspace = true, bool? checkOnStartup = true)
        {
            var dir = Path.Combine(root, "settings-upd-" + name);
            Directory.CreateDirectory(dir);
            if (checkOnStartup is { } enabled)
                File.WriteAllText(Path.Combine(dir, "update-settings.json"),
                    $$"""{"schemaVersion":1,"checkOnStartup":{{(enabled ? "true" : "false")}}}""");
            if (rememberWorkspace)
            {
                var wsSettings = new WorkspaceSettings(Path.Combine(dir, "workspace-settings.json"));
                using var prep = ApplicationWorkflow.CreateFileBacked();
                if (!wsSettings.OpenWorkspace(prep, workspace, WorkspaceOpenMode.ExistingOnly))
                    throw new InvalidOperationException(wsSettings.PreferenceError ?? prep.Status);
            }
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", dir);
            return dir;
        }

        using var fixture = new SignedReleaseFixture();
        var validTrustJson = fixture.Configuration("https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json");
        var emptyTrustJson = """{"schemaVersion":1,"manifestUrl":"https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json","keys":[]}""";
        var installed = new Version(1, 0, 0);

        // 1. Invalid embedded verification config -> warm amber, dismissible, even with Settings closed; UpdateGuidance stays explicit!
        PrepareSettings("invalid-config");
        var badConfigWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => throw new UpdateVerificationException("Malformed embedded public key."),
            createFeed: _ => new ControlledReleaseFeed(_ => Task.FromResult(Array.Empty<byte>())),
            installedVersion: installed);
        try
        {
            badConfigWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)((TreeView)badConfigWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                ((FrameworkElement)badConfigWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed);
            if (((FrameworkElement)badConfigWindow.FindName("SettingsPanel")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("SettingsPanel must be closed after automatic Workspace reopen.");
            AssertUnifiedNoticeState(badConfigWindow, "invalid-update-config",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "Update verification configuration is invalid");
            ((Button)badConfigWindow.FindName("DismissNoticeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((FrameworkElement)badConfigWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing invalid-update-config notice must collapse OperationalNotice.");
            if (!((TextBlock)badConfigWindow.FindName("UpdateGuidance")).Text.Contains("Update verification configuration is invalid", StringComparison.Ordinal))
                throw new InvalidOperationException("UpdateGuidance must stay explicit after dismissing OperationalNotice.");
        }
        finally { ClosePublishedCompiledWindow(badConfigWindow); }

        // 2. Empty embedded trust (NotConfigured) on startup with Settings closed -> warm amber, dismissible!
        PrepareSettings("not-configured");
        var notConfigWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => UpdateTrust.Parse(emptyTrustJson),
            createFeed: _ => new ControlledReleaseFeed(_ => throw new InvalidOperationException("NotConfigured must not hit feed.")),
            installedVersion: installed);
        try
        {
            notConfigWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)((TreeView)notConfigWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                ((FrameworkElement)notConfigWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                ((Button)notConfigWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((TextBlock)notConfigWindow.FindName("UpdateGuidance")).Text.Contains("not configured", StringComparison.Ordinal));
            AssertUnifiedNoticeState(notConfigWindow, "update-not-configured-startup",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false, "not configured");
        }
        finally { ClosePublishedCompiledWindow(notConfigWindow); }

        // 3. Routine startup Checking... and UpToDate stay explicit in UpdateGuidance while keeping OperationalNotice Collapsed!
        PrepareSettings("checking-and-uptodate");
        var feedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFeed = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkingFeed = new ControlledReleaseFeed(async ct =>
        {
            feedStarted.TrySetResult();
            return await releaseFeed.Task.WaitAsync(ct);
        });
        var quietWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => UpdateTrust.Parse(validTrustJson),
            createFeed: _ => checkingFeed,
            installedVersion: installed);
        try
        {
            quietWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)((TreeView)quietWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                ((FrameworkElement)quietWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                feedStarted.Task.IsCompleted &&
                ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("Checking", StringComparison.Ordinal));
            if (((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Routine startup update Checking... must NOT open OperationalNotice.");
            releaseFeed.SetResult(fixture.Sign(fixture.Manifest("1.0.0")));
            PumpUntil(() => ((Button)quietWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("up to date", StringComparison.Ordinal));
            if (((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("UpToDate check result must NOT open OperationalNotice.");

            // Manual RateLimited and Offline inside Settings stay explicit in UpdateGuidance and keep OperationalNotice Collapsed!
            checkingFeed.Handler = _ => throw new ReleaseFeedException(ReleaseCheckStatus.RateLimited,
                "Update checks are rate limited by the release host. Retry later.");
            ((Button)quietWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => ((Button)quietWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("rate limited", StringComparison.OrdinalIgnoreCase));
            if (((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("up to date", StringComparison.OrdinalIgnoreCase) ||
                ((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Manual RateLimited check must stay explicit in UpdateGuidance and keep OperationalNotice Collapsed.");

            checkingFeed.Handler = _ => throw new HttpRequestException("Simulated offline network.");
            ((Button)quietWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => ((Button)quietWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("offline", StringComparison.OrdinalIgnoreCase));
            if (((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("up to date", StringComparison.OrdinalIgnoreCase) ||
                ((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Manual Offline check must stay explicit in UpdateGuidance and keep OperationalNotice Collapsed.");
        }
        finally
        {
            releaseFeed.TrySetCanceled();
            ClosePublishedCompiledWindow(quietWindow);
        }

        // 4. Automatic startup Offline and RateLimited keep OperationalNotice Collapsed while staying explicit in UpdateGuidance!
        foreach (var (name, exceptionFactory, expectedWord) in new (string, Func<Exception>, string)[]
        {
            ("startup-offline", () => new HttpRequestException("Offline at launch."), "offline"),
            ("startup-ratelimited", () => new ReleaseFeedException(ReleaseCheckStatus.RateLimited,
                "Update checks are rate limited by the release host. Retry later."), "rate limited")
        })
        {
            PrepareSettings(name);
            var startupQuiet = CreateWindowWithUpdateBoundary(windowType, workspace,
                readTrust: () => UpdateTrust.Parse(validTrustJson),
                createFeed: _ => new ControlledReleaseFeed(_ => throw exceptionFactory()),
                installedVersion: installed);
            try
            {
                startupQuiet.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                PumpUntil(() => ((WorkspaceViewModel)((TreeView)startupQuiet.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                    ((FrameworkElement)startupQuiet.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                    ((Button)startupQuiet.FindName("CheckForUpdatesButton")).IsEnabled &&
                    ((TextBlock)startupQuiet.FindName("UpdateGuidance")).Text.Contains(expectedWord, StringComparison.OrdinalIgnoreCase));
                var guidance = ((TextBlock)startupQuiet.FindName("UpdateGuidance")).Text;
                if (!guidance.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
                    guidance.Contains("up to date", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{name}: UpdateGuidance must stay explicit and never claim up to date: {guidance}");
                if (((FrameworkElement)startupQuiet.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException($"{name}: automatic startup {expectedWord} must NOT open OperationalNotice.");
            }
            finally { ClosePublishedCompiledWindow(startupQuiet); }
        }

        // 5. Startup VerificationFailed (invalid signature) surfaces in warm amber with Settings closed, dismisses cleanly,
        // re-surfaces on fresh identical failure, surfaces HTTP 500 Failed, and auto-clears on UpToDate!
        PrepareSettings("verification-and-http-failures");
        using var attacker = new SignedReleaseFixture();
        var dynamicFeed = new ControlledReleaseFeed(_ => Task.FromResult(attacker.Sign(attacker.Manifest("9999.0.0"))));
        var verifyWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => UpdateTrust.Parse(validTrustJson),
            createFeed: _ => dynamicFeed,
            installedVersion: installed);
        try
        {
            verifyWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)((TreeView)verifyWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                ((FrameworkElement)verifyWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((TextBlock)verifyWindow.FindName("UpdateGuidance")).Text.Contains("project signature is invalid", StringComparison.Ordinal));
            if (((FrameworkElement)verifyWindow.FindName("SettingsPanel")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("SettingsPanel must stay closed after automatic Workspace reopen.");
            AssertUnifiedNoticeState(verifyWindow, "startup-verification-failed",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "project signature is invalid");

            // Dismiss hides OperationalNotice while UpdateGuidance remains explicit; fresh identical check re-surfaces!
            ((Button)verifyWindow.FindName("DismissNoticeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((FrameworkElement)verifyWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing VerificationFailed must collapse OperationalNotice.");
            if (!((TextBlock)verifyWindow.FindName("UpdateGuidance")).Text.Contains("project signature is invalid", StringComparison.Ordinal))
                throw new InvalidOperationException("Dismissing OperationalNotice must not clear UpdateGuidance.");

            ((Button)verifyWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((FrameworkElement)verifyWindow.FindName("OperationalNotice")).Visibility == Visibility.Visible);
            AssertUnifiedNoticeState(verifyWindow, "manual-verification-failed-resurfaced",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "project signature is invalid");

            // Unexpected HTTP 500 (ReleaseCheckStatus.Failed) surfaces in warm amber; multiline error exposes collapsed Details!
            dynamicFeed.Handler = _ => throw new ReleaseFeedException(ReleaseCheckStatus.Failed,
                "Update feed returned HTTP 500. Retry later.\nDiagnostic detail: gateway timeout trace.");
            ((Button)verifyWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((TextBlock)verifyWindow.FindName("NoticeSummary")).Text.Contains("HTTP 500", StringComparison.Ordinal));
            AssertUnifiedNoticeState(verifyWindow, "http-500-failed",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: true, "HTTP 500");
            if (((TextBlock)verifyWindow.FindName("NoticeSummary")).Text.Contains('\n') ||
                !((TextBlock)verifyWindow.FindName("NoticeExtraDetails")).Text.Contains("gateway timeout trace", StringComparison.Ordinal))
                throw new InvalidOperationException("Multiline update error must keep NoticeSummary single-line and place full detail inside OperationalDetails.");

            // Subsequent UpToDate check auto-clears prior update failure!
            dynamicFeed.Handler = _ => Task.FromResult(fixture.Sign(fixture.Manifest("1.0.0")));
            ((Button)verifyWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                ((TextBlock)verifyWindow.FindName("UpdateGuidance")).Text.Contains("up to date", StringComparison.Ordinal));
            if (((FrameworkElement)verifyWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Subsequent UpToDate check must auto-clear prior update failure from OperationalNotice.");
        }
        finally { ClosePublishedCompiledWindow(verifyWindow); }

        // 6. Active update install progress (soft blue, non-dismissible) & install failures (DownloadFailed, VerificationFailed, LocalWorkBlocked, InstallFailed)!
        PrepareSettings("install-progress-and-failures", checkOnStartup: false);
        fixture.Package = ControlledFullPackage("9999.0.0");
        var installFeed = new ControlledReleaseFeed(_ => Task.FromResult(fixture.Sign(fixture.Manifest("9999.0.0"))));
        var downloadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadGate = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new ControlledPackageTransport(async (_, ct) =>
        {
            downloadEntered.TrySetResult();
            return await downloadGate.Task.WaitAsync(ct);
        });
        var restart = new ControlledUpdateRestart((_, _, _) =>
            throw new IOException("Controlled install failure."));
        var installWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => UpdateTrust.Parse(validTrustJson),
            createFeed: _ => installFeed,
            transport: transport,
            restart: restart,
            installedVersion: installed);
        T Ctrl<T>(string name) where T : FrameworkElement => (T)installWindow.FindName(name);
        void ClickBtn(string name) => Ctrl<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            installWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)Ctrl<TreeView>("PeopleList").DataContext).IsWorkspaceCurrent &&
                Ctrl<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Ctrl<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Ctrl<FrameworkElement>("SettingsPanel").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("SettingsPanel must be closed.");

            // Downloading -> soft blue, non-dismissible, even with Settings closed!
            ClickBtn("CheckForUpdatesButton");
            PumpUntil(() => downloadEntered.Task.IsCompleted &&
                Ctrl<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
            AssertUnifiedNoticeState(installWindow, "install-downloading-soft-blue",
                UnifiedBlueBackground, UnifiedBlueBorder, expectDismiss: false, expectDetails: false,
                "Downloading project-authorized update");

            // DownloadFailed -> switches from soft blue to warm amber, dismissible!
            downloadGate.SetException(new HttpRequestException("Simulated dropped package connection."));
            PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                Ctrl<TextBlock>("NoticeSummary").Text.Contains("DownloadFailed", StringComparison.Ordinal));
            AssertUnifiedNoticeState(installWindow, "install-download-failed",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "DownloadFailed");

            // Dismiss & re-surface on fresh identical DownloadFailed!
            ClickBtn("DismissNoticeButton");
            if (Ctrl<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing DownloadFailed must collapse OperationalNotice.");
            transport.Handler = (_, _) => Task.FromException<Stream>(new HttpRequestException("Simulated dropped package connection."));
            ClickBtn("CheckForUpdatesButton");
            PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                Ctrl<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
            AssertUnifiedNoticeState(installWindow, "install-download-failed-resurfaced",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "DownloadFailed");

            // Package VerificationFailed (mismatched package bytes) -> warm amber, dismissible!
            transport.Handler = (_, _) => Task.FromResult<Stream>(new MemoryStream("tampered bytes"u8.ToArray()));
            ClickBtn("CheckForUpdatesButton");
            PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                Ctrl<TextBlock>("NoticeSummary").Text.Contains("VerificationFailed", StringComparison.Ordinal));
            AssertUnifiedNoticeState(installWindow, "install-package-verification-failed",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "VerificationFailed");

            // LocalWorkBlocked (unsubmitted Preferred-name draft with Settings closed) -> warm amber, dismissible!
            transport.Handler = (_, _) => Task.FromResult<Stream>(new MemoryStream(fixture.Package));
            ClickBtn("EditPreferredNameButton");
            Ctrl<TextBox>("PreferredName").Text = "Blocking update draft";
            ClickBtn("CheckForUpdatesButton");
            PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                Ctrl<TextBlock>("NoticeSummary").Text.Contains("Automatic update paused", StringComparison.Ordinal));
            AssertUnifiedNoticeState(installWindow, "install-local-work-blocked",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "Automatic update paused");
            ClickBtn("CancelPreferredNameButton");

            // WaitingForLocalWork (while restart holds) -> soft blue non-dismissible, then InstallFailed -> warm amber dismissible!
            var restartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var restartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            restart.Handler = (_, _, _) =>
            {
                restartEntered.TrySetResult();
                restartGate.Task.GetAwaiter().GetResult();
                throw new IOException("Controlled install failure.");
            };
            ClickBtn("CheckForUpdatesButton");
            PumpUntil(() => restartEntered.Task.IsCompleted &&
                Ctrl<TextBlock>("NoticeSummary").Text.Contains("Waiting for pending local saves", StringComparison.Ordinal));
            AssertUnifiedNoticeState(installWindow, "install-waiting-for-local-work-soft-blue",
                UnifiedBlueBackground, UnifiedBlueBorder, expectDismiss: false, expectDetails: false,
                "Waiting for pending local saves");
            restartGate.SetResult();
            PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                Ctrl<TextBlock>("NoticeSummary").Text.Contains("InstallFailed", StringComparison.Ordinal));
            AssertUnifiedNoticeState(installWindow, "install-failed-amber",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "InstallFailed");

            // Subsequent UpToDate check clears InstallFailed!
            installFeed.Handler = _ => Task.FromResult(fixture.Sign(fixture.Manifest("1.0.0")));
            ClickBtn("CheckForUpdatesButton");
            PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                Ctrl<TextBlock>("UpdateGuidance").Text.Contains("up to date", StringComparison.Ordinal));
            if (Ctrl<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Subsequent UpToDate check must clear prior InstallFailed notice.");
        }
        finally
        {
            downloadGate.TrySetCanceled();
            ClosePublishedCompiledWindow(installWindow);
        }

        // 7. Failed update restart recovery (unconfirmed old-version journal -> warm amber, dismissible) vs confirmed restart (quiet)!
        var unconfirmedDir = PrepareSettings("unconfirmed-restart", rememberWorkspace: false, checkOnStartup: false);
        File.WriteAllText(Path.Combine(unconfirmedDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = "9999.0.0",
            Workspace = workspace,
            Pending = true,
            Failed = false,
            Message = "Pending restart"
        }));
        var unconfirmedWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => UpdateTrust.Parse(validTrustJson),
            createFeed: _ => new ControlledReleaseFeed(_ => Task.FromResult(fixture.Sign(fixture.Manifest("1.0.0")))),
            installedVersion: installed);
        try
        {
            unconfirmedWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)((TreeView)unconfirmedWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                ((FrameworkElement)unconfirmedWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed);
            AssertUnifiedNoticeState(unconfirmedWindow, "unconfirmed-update-restart",
                UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                "installation/restart was not confirmed");
            ((Button)unconfirmedWindow.FindName("DismissNoticeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((FrameworkElement)unconfirmedWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing unconfirmed restart notice must collapse OperationalNotice.");
            if (!((TextBlock)unconfirmedWindow.FindName("UpdateGuidance")).Text.Contains("installation/restart was not confirmed", StringComparison.Ordinal))
                throw new InvalidOperationException("UpdateGuidance must retain explicit unconfirmed restart notice after dismissal.");
        }
        finally { ClosePublishedCompiledWindow(unconfirmedWindow); }

        // updateRecoveryError (invalid non-independent workspace in pending update receipt) -> warm amber, dismissible!
        var recoveryErrDir = PrepareSettings("recovery-error", rememberWorkspace: false, checkOnStartup: false);
        var insideApp = Path.Combine(AppContext.BaseDirectory, "non-independent-workspace");
        File.WriteAllText(Path.Combine(recoveryErrDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = "1.0.0",
            Workspace = insideApp,
            Pending = true,
            Failed = false,
            Message = "Pending restart"
        }));
        var recoveryErrWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => UpdateTrust.Parse(validTrustJson),
            createFeed: _ => new ControlledReleaseFeed(_ => Task.FromResult(fixture.Sign(fixture.Manifest("1.0.0")))),
            installedVersion: installed);
        try
        {
            recoveryErrWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((FrameworkElement)recoveryErrWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                ((TextBlock)recoveryErrWindow.FindName("UpdateGuidance")).Text.Contains("Update restart/Workspace recovery failed", StringComparison.Ordinal));
            // Close Settings if open so we verify recoveryError surfaces clearly without duplicating failed opening!
            if (((FrameworkElement)recoveryErrWindow.FindName("SettingsPanel")).Visibility == Visibility.Visible)
                ((Button)recoveryErrWindow.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((FrameworkElement)recoveryErrWindow.FindName("OperationalNotice")).Visibility != Visibility.Visible ||
                !((TextBlock)recoveryErrWindow.FindName("NoticeSummary")).Text.Contains("Update restart/Workspace recovery failed", StringComparison.Ordinal))
                throw new InvalidOperationException("updateRecoveryError must surface in OperationalNotice.");
        }
        finally { ClosePublishedCompiledWindow(recoveryErrWindow); }

        // Confirmed update restart (running version >= target version, workspace reopened) -> explicit in UpdateGuidance, OperationalNotice Collapsed!
        var confirmedDir = PrepareSettings("confirmed-restart", rememberWorkspace: false, checkOnStartup: false);
        File.WriteAllText(Path.Combine(confirmedDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = "1.0.0",
            Workspace = workspace,
            Pending = true,
            Failed = false,
            Message = "Pending restart"
        }));
        var confirmedWindow = CreateWindowWithUpdateBoundary(windowType, workspace,
            readTrust: () => UpdateTrust.Parse(validTrustJson),
            createFeed: _ => new ControlledReleaseFeed(_ => Task.FromResult(fixture.Sign(fixture.Manifest("1.0.0")))),
            installedVersion: installed);
        try
        {
            confirmedWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)((TreeView)confirmedWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                ((FrameworkElement)confirmedWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                ((TextBlock)confirmedWindow.FindName("UpdateGuidance")).Text.Contains("installation confirmed by running version 1.0.0", StringComparison.Ordinal));
            if (((FrameworkElement)confirmedWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Confirmed update restart must stay in UpdateGuidance without opening OperationalNotice.");
        }
        finally { ClosePublishedCompiledWindow(confirmedWindow); }
    }
}
