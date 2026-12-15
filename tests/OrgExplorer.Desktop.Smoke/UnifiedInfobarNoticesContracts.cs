using Microsoft.Extensions.Time.Testing;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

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
            VerifyUpdateRestartJournalNotices(windowType, root);
            Console.WriteLine("PASS: unified Row-0 notice elimination, remembered-view recovery, preference failures, and restart-journal update notices verified without a native window.");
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
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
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
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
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
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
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

            // Cross-write reconciliation: locked pane write cleared by successful Person navigation, and locked view write cleared by successful pane resize!
            using (File.Open(workspacePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                NudgeDivider(Key.Left);
                AssertUnifiedNoticeState(window, "locked-pane-pref-before-nav",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "Pane proportions were NOT saved");
            }
            SelectPerson(avery);
            PumpUntil(() => model.PeopleNavigation.SelectedEmail == "avery@example.com");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                model.LayoutPreferenceFeedback is not null || model.ViewPreferenceFeedback is not null)
                throw new InvalidOperationException("Successful view-preference save must clear prior locked pane-preference notice.");

            using (File.Open(workspacePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                SelectPerson(casey);
                PumpUntil(() => model.PeopleNavigation.SelectedEmail == "casey@example.com");
                AssertUnifiedNoticeState(window, "locked-view-pref-before-pane",
                    UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                    "NOT remembered");
            }
            NudgeDivider(Key.Right);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                model.ViewPreferenceFeedback is not null || model.LayoutPreferenceFeedback is not null)
                throw new InvalidOperationException("Successful pane-preference save must clear prior locked view-preference notice.");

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
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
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

    private static void VerifyUpdateRestartJournalNotices(Type windowType, string root)
    {
        if (windowType.Assembly.GetType("OrgExplorer.Desktop.UpdateBoundary") is not null)
            throw new InvalidOperationException("Production OrgExplorer.Desktop.dll must not define runtime UpdateBoundary overrides.");

        var workspace = Path.Combine(root, "restart-journal-workspace");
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

        string PrepareSettings(string name)
        {
            var dir = Path.Combine(root, "settings-upd-" + name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "update-settings.json"),
                """{"schemaVersion":1,"checkOnStartup":false}""");
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", dir);
            return dir;
        }

        var installedVersion = windowType.Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];

        // 1. Failed update restart recovery (unconfirmed old-version journal -> warm amber, dismissible) while UpdateGuidance remains explicit!
        var unconfirmedDir = PrepareSettings("unconfirmed-restart");
        File.WriteAllText(Path.Combine(unconfirmedDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = "9999.0.0",
            Workspace = workspace,
            Pending = true,
            Failed = false,
            Message = "Pending restart"
        }));
        var unconfirmedWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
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

        // 2. updateRecoveryError (invalid non-independent workspace in pending update receipt) -> warm amber, dismissible!
        var recoveryErrDir = PrepareSettings("recovery-error");
        var insideApp = Path.Combine(AppContext.BaseDirectory, "non-independent-workspace");
        File.WriteAllText(Path.Combine(recoveryErrDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = installedVersion,
            Workspace = insideApp,
            Pending = true,
            Failed = false,
            Message = "Pending restart"
        }));
        var recoveryErrWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
        try
        {
            recoveryErrWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((FrameworkElement)recoveryErrWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                ((TextBlock)recoveryErrWindow.FindName("UpdateGuidance")).Text.Contains("Update restart/Workspace recovery failed", StringComparison.Ordinal));
            if (((FrameworkElement)recoveryErrWindow.FindName("SettingsPanel")).Visibility == Visibility.Visible)
                ((Button)recoveryErrWindow.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((FrameworkElement)recoveryErrWindow.FindName("OperationalNotice")).Visibility != Visibility.Visible ||
                !((TextBlock)recoveryErrWindow.FindName("NoticeSummary")).Text.Contains("Update restart/Workspace recovery failed", StringComparison.Ordinal))
                throw new InvalidOperationException("updateRecoveryError must surface in OperationalNotice.");
        }
        finally { ClosePublishedCompiledWindow(recoveryErrWindow); }

        // 3. Confirmed update restart (running version >= target version, workspace reopened) -> explicit in UpdateGuidance, OperationalNotice Collapsed!
        var confirmedDir = PrepareSettings("confirmed-restart");
        File.WriteAllText(Path.Combine(confirmedDir, "update-attempt.json"), JsonSerializer.Serialize(new
        {
            Version = installedVersion,
            Workspace = workspace,
            Pending = true,
            Failed = false,
            Message = "Pending restart"
        }));
        var confirmedWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
        try
        {
            confirmedWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => ((WorkspaceViewModel)((TreeView)confirmedWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                ((FrameworkElement)confirmedWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                ((TextBlock)confirmedWindow.FindName("UpdateGuidance")).Text.Contains($"installation confirmed by running version {installedVersion}", StringComparison.Ordinal));
            if (((FrameworkElement)confirmedWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Confirmed update restart must stay in UpdateGuidance without opening OperationalNotice.");
        }
        finally { ClosePublishedCompiledWindow(confirmedWindow); }
    }
}
