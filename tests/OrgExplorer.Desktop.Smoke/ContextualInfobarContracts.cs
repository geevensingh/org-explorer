using Microsoft.Extensions.Time.Testing;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyContextualInfobarContracts(Type windowType, string root)
    {
        var previousSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        try
        {
            void UseIsolatedSettings(string name)
            {
                var dir = Path.Combine(root, "settings-" + name);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "update-settings.json"),
                    """{"schemaVersion":1,"checkOnStartup":false}""");
                Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", dir);
            }
            UseIsolatedSettings("contextual-actions");
            VerifyContextualActionsAndDetailsVisibility(windowType, root);
            UseIsolatedSettings("cancelled-open-no-leak");
            VerifyCancelledOpeningDoesNotLeakNoticeButtons(windowType, root);
            UseIsolatedSettings("tones-dismissal-autoclear");
            VerifyTwoTonesDismissalAndAutoClear(windowType, root);
            Console.WriteLine("PASS: contextual infobar actions, Details visibility, two-tone styling, dismissal/re-surfacing, auto-clearing and persistent-blocker protection verified without a native window.");
        }
        finally { Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettings); }
    }

    private static void VerifyContextualActionsAndDetailsVisibility(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "contextual-actions");
        var importFile = Path.Combine(root, "contextual-import.json");
        File.WriteAllText(importFile, """
            {"schemaVersion":1,"batchId":"98000000-0000-4000-8000-000000000002",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"avery@example.com","officeBuilding":"Maple"}]}
            """);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"98000000-0000-4000-8000-000000000001",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id))
                throw new InvalidOperationException("Could not seed contextual-actions workspace: " + seed.Status);
        }

        var nextFolder = (string?)workspace;
        var failCopy = false;
        var copied = "";
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => nextFolder),
                (Action<string>)(value =>
                {
                    if (failCopy) throw new System.Runtime.InteropServices.ExternalException("Simulated clipboard refusal.");
                    copied = value;
                }), new FakeTimeProvider()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;

        void AssertButtons(string stage, bool retry = false, bool choose = false, bool review = false,
            bool profileActions = false, bool discardImport = false, bool details = false)
        {
            void Check(string id, bool expected)
            {
                var actual = Control<FrameworkElement>(id).Visibility == Visibility.Visible;
                if (actual != expected)
                    throw new InvalidOperationException($"{stage}: expected {id} visible={expected}, got {actual} (summary='{Control<TextBlock>("NoticeSummary").Text}').");
            }
            Check("NoticeRetryButton", retry);
            Check("NoticeChooseWorkspaceButton", choose);
            Check("NoticeReviewVersionsButton", review);
            Check("RetryProfileButton", profileActions);
            Check("DiscardProfileButton", profileActions);
            Check("DiscardImportButton", discardImport);
            Check("OperationalDetails", details);
            if (details && Control<Expander>("OperationalDetails").IsExpanded)
                throw new InvalidOperationException($"{stage}: OperationalDetails must start collapsed.");
        }

        try
        {
            // 1. Permanent generic Settings button (NoticeRecovery) must be removed from OperationalNotice.
            if (window.FindName("NoticeRecoveryButton") is not null)
                throw new InvalidOperationException("Redundant NoticeRecoveryButton must be removed from OperationalNotice.");
            var noticeButtons = LogicalDescendants(Control<FrameworkElement>("OperationalNotice")).OfType<Button>().ToArray();
            if (noticeButtons.Any(b => AutomationProperties.GetAutomationId(b) == "NoticeRecovery" ||
                string.Equals(b.Content as string, "Settings", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("OperationalNotice must not contain a permanent generic Settings button.");

            // Open healthy workspace and select Avery.
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            var avery = model.ReportingRoots.Single().Reports.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, avery, TreeView.SelectedItemChangedEvent));

            // 2. Simple single-line clipboard failure: no Retry/Choose/Review/Profile/Import buttons AND OperationalDetails Collapsed!
            failCopy = true;
            var copyPeer = (IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(Control<TextBlock>("Email"))!
                .GetPattern(PatternInterface.Invoke)!;
            copyPeer.Invoke();
            PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertButtons("simple-copy-failure", details: false);
            if (AutomationProperties.GetItemStatus(window) != Control<TextBlock>("WorkflowActivity").Text ||
                AutomationProperties.GetHelpText(window) != Control<TextBlock>("StatusText").Text)
                throw new InvalidOperationException("Window automation bindings must remain active while OperationalDetails is Collapsed.");
            failCopy = false;
            copyPeer.Invoke();
            PumpUntil(() => copied == "avery@example.com" &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);

            // 3. Locked profile save failure: Retry + failed-profile Retry/Discard + collapsed Details; no Choose/Review/DiscardImport.
            Invoke("EditProfileButton");
            Control<TextBox>("OfficeNumber").Text = "Lock-test 208";
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Invoke("SaveProfileButton");
                PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Failed &&
                    Control<Button>("NoticeRetryButton").IsEnabled);
                AssertButtons("failed-profile-save", retry: true, profileActions: true, details: true);
            }
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.CanEditLocalWorkspace);
            Invoke("CancelProfileButton");
            PumpUntil(() => model.CanSafelyClose &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);

            // 4. Locked failed Import: while locked, Retry + Choose (Workspace marked unavailable) + DiscardImport + Details;
            // after reconciling while failed Import is still retained, ONLY DiscardImport + Details stay visible!
            Invoke("OpenSettingsButton");
            Invoke("OpenImportButton");
            Control<TextBox>("ImportPath").Text = importFile;
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Invoke("ApplyButton");
                PumpUntil(() => model.HasFailedImport && Control<Button>("NoticeRetryButton").IsEnabled);
                AssertButtons("failed-import-locked", retry: true, choose: true, discardImport: true, details: true);
            }
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.CanEditLocalWorkspace && model.IsWorkspaceCurrent && model.HasFailedImport);
            AssertButtons("failed-import-reconciled-retained", discardImport: true, details: true);
            Invoke("DiscardImportButton");
            PumpUntil(() => !model.HasFailedImport &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);
            var backButton = LogicalDescendants(Control<FrameworkElement>("ImportPanel")).OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople");
            backButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            // 5. Diverged synchronization: Review versions button ONLY + collapsed Details; clicking it reloads even when
            // a cached review already exists for the same WorkspaceId and LocalRevision, reveals fresh choices without auto-selecting, and passes resolution!
            var syncFolder = Path.Combine(root, "contextual-sync");
            Directory.CreateDirectory(syncFolder);
            if (!model.ConfigureSynchronizationFolder(syncFolder) || !model.SyncNow())
                throw new InvalidOperationException("Sync setup failed: " + model.Status);
            var peerWorkspace = Path.Combine(root, "contextual-peer");
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                if (!peer.OpenWorkspace(peerWorkspace) ||
                    !peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true) ||
                    !peer.SyncNow() ||
                    !model.EditFavorite("avery@example.com", true))
                    throw new InvalidOperationException("Divergence local setup failed.");
                // Cache a review for the unpublished local revision BEFORE the peer publishes its divergent version.
                Invoke("OpenSettingsButton");
                Invoke("ReviewWorkspaceVersionsButton");
                PumpUntil(() => Control<ListBox>("WorkspaceVersionChoices").Items.Count == 1 &&
                    Control<Button>("ReviewWorkspaceVersionsButton").IsEnabled);
                Invoke("OpenSettingsButton");
                if (!peer.EditFavorite("casey@example.com", true) || !peer.SyncNow())
                    throw new InvalidOperationException("Divergence peer publish failed.");
            }
            model.SyncNow();
            PumpUntil(() => model.Synchronization.Diverged &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
            if (Control<FrameworkElement>("SettingsPanel").Visibility == Visibility.Visible)
                Invoke("OpenSettingsButton");
            AssertButtons("sync-diverged", review: true, details: true);
            if (!Control<Button>("NoticeReviewVersionsButton").IsEnabled)
                throw new InvalidOperationException("NoticeReviewVersionsButton must be enabled when diverged.");
            Invoke("NoticeReviewVersionsButton");
            PumpUntil(() => Control<FrameworkElement>("SettingsPanel").Visibility == Visibility.Visible &&
                Control<FrameworkElement>("WorkspaceVersionsPanel").Visibility == Visibility.Visible &&
                Control<ListBox>("WorkspaceVersionChoices").Items.Count >= 2 &&
                Control<ListBox>("WorkspaceVersionChoices").Items.Cast<WorkspaceVersion>().Any(v => !v.IsLocal) &&
                Control<Button>("ReviewWorkspaceVersionsButton").IsEnabled);
            var choices = Control<ListBox>("WorkspaceVersionChoices");
            if (choices.SelectedItem is not null || Control<Button>("ChooseWorkspaceVersionButton").IsEnabled)
                throw new InvalidOperationException("Review versions deep-link must not auto-select a Workspace version.");
            choices.SelectedItem = choices.Items.Cast<WorkspaceVersion>().First(v => v.IsLocal);
            Invoke("ChooseWorkspaceVersionButton");
            PumpUntil(() => !model.Synchronization.Diverged &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);
            Invoke("OpenSettingsButton");

            // 6. Incompatible/unavailable Workspace: when Settings closes after failed open, Retry + Choose another folder… + collapsed Details; clicking Choose another folder… opens valid workspace!
            var incompatible = Path.Combine(root, "contextual-incompatible");
            Directory.CreateDirectory(incompatible);
            File.WriteAllText(Path.Combine(incompatible, "workspace.json"), "{invalid");
            nextFolder = incompatible;
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Failed opening displayed in Settings must not duplicate OperationalNotice.");
            Invoke("OpenSettingsButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Closing Settings after failed open must show OperationalNotice.");
            AssertButtons("incompatible-workspace-settings-closed", retry: true, choose: true, details: true);
            nextFolder = workspace;
            Invoke("NoticeChooseWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Choosing a valid Workspace via NoticeChooseWorkspaceButton did not clear OperationalNotice.");

            // 7. Already-open Workspace becomes unavailable: Retry + Choose another folder… + collapsed Details; Dismiss hidden!
            var tempWorkspace = Path.Combine(root, "contextual-temp-open");
            using (var seedTemp = ApplicationWorkflow.CreateFileBacked())
                if (!seedTemp.OpenWorkspace(tempWorkspace))
                    throw new InvalidOperationException(seedTemp.Status);
            nextFolder = tempWorkspace;
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            using (File.Open(Path.Combine(tempWorkspace, "workspace.sqlite"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Invoke("RetryWorkspaceButton");
                PumpUntil(() => !model.IsWorkspaceCurrent && Control<Button>("NoticeChooseWorkspaceButton").IsEnabled);
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                    Control<Button>("DismissNoticeButton").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Already-open unavailable Workspace must show non-dismissible OperationalNotice.");
                AssertButtons("open-workspace-became-unavailable", retry: true, choose: true, details: true);
            }
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.IsWorkspaceCurrent && model.CanEditLocalWorkspace &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Contextual infobar verification created a native window.");
        }
        finally
        {
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyCancelledOpeningDoesNotLeakNoticeButtons(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "cancelled-open-workspace");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!seed.OpenWorkspace(workspace))
                throw new InvalidOperationException("Could not seed cancelled-open workspace: " + seed.Status);

        using var held = new OpeningHeldRead();
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: held), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => Control<Button>("OpenWorkspaceButton").IsEnabled &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => held.Entered.Task.IsCompleted && Control<Button>("CancelWorkspaceOpeningButton").IsEnabled);
            Invoke("CancelWorkspaceOpeningButton");
            held.Release.Set();
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (model.Opening?.Outcome != WorkspaceOpeningOutcome.Cancelled ||
                Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains("Opening cancelled", StringComparison.Ordinal))
                throw new InvalidOperationException("Workspace opening did not finish in the expected cancelled state.");

            // Trigger an unrelated transient notice (locked update preference write) and close Settings:
            // cancelled Workspace opening must NEVER leak Retry or Choose another folder… onto unrelated notices!
            var updatePrefsPath = Path.Combine(Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")!, "update-settings.json");
            using (File.Open(updatePrefsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                Control<CheckBox>("StartupUpdateChecks").IsChecked = true;
            Invoke("OpenSettingsButton");
            PumpUntil(() => Control<FrameworkElement>("SettingsPanel").Visibility == Visibility.Collapsed &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                Control<TextBlock>("NoticeSummary").Text.Contains("Update preference was not saved", StringComparison.Ordinal));
            if (Control<Button>("DismissNoticeButton").Visibility != Visibility.Visible ||
                Control<Button>("NoticeRetryButton").Visibility != Visibility.Collapsed ||
                Control<Button>("NoticeChooseWorkspaceButton").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException(
                    "Cancelled Workspace opening leaked Retry or Choose another folder… onto an unrelated notice: " +
                    $"retry={Control<Button>("NoticeRetryButton").Visibility}, " +
                    $"choose={Control<Button>("NoticeChooseWorkspaceButton").Visibility}, " +
                    $"dismiss={Control<Button>("DismissNoticeButton").Visibility}, " +
                    $"summary='{Control<TextBlock>("NoticeSummary").Text}'.");
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing unrelated notice after cancelled opening did not collapse OperationalNotice.");
        }
        finally
        {
            held.Release.Set();
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyTwoTonesDismissalAndAutoClear(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "tones-dismissal");
        var settingsDir = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")!;
        var preferencesPath = Path.Combine(settingsDir, "workspace-settings.json");
        Guid archivedNoteId;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"98000000-0000-4000-8000-000000000010",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"},
                 {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":"casey@example.com"}]}
                """).Id) ||
                seed.CreatePersonNote("avery@example.com", "Daily note", "Saved body") is null)
                throw new InvalidOperationException("Could not seed tones-dismissal workspace: " + seed.Status);
            archivedNoteId = seed.CreatePersonNote("avery@example.com", "Archived remembered note", "Archived body")!.Id;
            if (!seed.ArchivePersonNote(archivedNoteId))
                throw new InvalidOperationException("Could not archive remembered note: " + seed.Status);
            var seededPrefs = new WorkspaceSettings(preferencesPath);
            if (!seededPrefs.OpenWorkspace(seed, workspace, WorkspaceOpenMode.ExistingOnly) ||
                !seededPrefs.SetLastView(workspace, new RememberedView("avery@example.com", SearchSource.PersonNote, archivedNoteId, "avery@example.com")))
                throw new InvalidOperationException(seededPrefs.PreferenceError ?? seed.Status);
        }

        using var observer = new SaveStatusObserver();
        var nextFolder = (string?)workspace;
        var failCopy = false;
        var copied = "";
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: observer), (Func<Window, string?>)(_ => nextFolder),
                (Action<string>)(value =>
                {
                    if (failCopy) throw new System.Runtime.InteropServices.ExternalException("Simulated clipboard refusal.");
                    copied = value;
                }), new FakeTimeProvider()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;

        void AssertTone(string stage, Color expectedBg, Color expectedBorder, bool expectDismiss, bool expectDetails)
        {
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
        }

        var amberBg = Color.FromRgb(0xFF, 0xF4, 0xDC);
        var amberBorder = Color.FromRgb(0xE6, 0xD3, 0xAB);
        var blueBg = Color.FromRgb(0xEA, 0xF3, 0xFF);
        var blueBorder = Color.FromRgb(0xB6, 0xD4, 0xFE);

        try
        {
            // 1. Real remembered archived-note recovery opens OperationalNotice in soft blue (dismissible, no extra Details).
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertTone("info-dismissible-no-details", blueBg, blueBorder, expectDismiss: true, expectDetails: false);
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing a dismissible Info notice must collapse OperationalNotice.");

            // Reopen Workspace to re-surface real soft-blue Info notice, then mix Info + dismissible Warning -> warm amber;
            // clearing Warning restores soft blue!
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertTone("info-before-warning", blueBg, blueBorder, expectDismiss: true, expectDetails: false);
            var copyPeer = (IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(Control<TextBlock>("Email"))!
                .GetPattern(PatternInterface.Invoke)!;
            failCopy = true;
            copyPeer.Invoke();
            PumpUntil(() => Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone("info-plus-copy-warning", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            failCopy = false;
            copied = "";
            copyPeer.Invoke();
            PumpUntil(() => copied == "avery@example.com" &&
                !Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone("info-after-copy-cleared", blueBg, blueBorder, expectDismiss: true, expectDetails: false);

            // 2. Persistent blocker protection while real soft-blue Info notice is active (without deliberate navigation):
            // locked profile save failure overrides tone to warm amber & non-dismissible, coexisting copy failure/success never hides it,
            // Recovered-with-retained-profile-failure stays warm amber & non-dismissible, and resolving restores soft-blue dismissible Info!
            Invoke("EditProfileButton");
            Control<TextBox>("Department").Text = "Locked profile blocker";
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Invoke("SaveProfileButton");
                PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Failed &&
                    Control<Button>("NoticeRetryButton").IsEnabled &&
                    Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
                AssertTone("persistent-failed-local-save", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
                // Coexisting transient copy error still keeps Dismiss hidden!
                failCopy = true;
                copyPeer.Invoke();
                PumpUntil(() => Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
                AssertTone("persistent-plus-copy-error", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
                // Programmatic Dismiss attempt refuses to hide persistent blocker!
                Invoke("DismissNoticeButton");
                AssertTone("persistent-refuses-dismiss", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
                // Successful copy clears ONLY the copy error, NEVER hiding the persistent blocker!
                failCopy = false;
                copied = "";
                copyPeer.Invoke();
                PumpUntil(() => copied == "avery@example.com" &&
                    !Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
                AssertTone("persistent-survives-copy-success", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            }
            // Reconcile while failed profile draft remains -> Recovered-with-drafts stays warm amber & non-dismissible (overriding Info)!
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Recovered &&
                Control<Button>("RetryProfileButton").IsEnabled);
            AssertTone("persistent-recovered-with-retained-draft", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            Invoke("RetryProfileButton");
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            // Once persistent blocker resolves, the real remembered-view Info notice returns to soft blue & dismissible!
            AssertTone("info-restored-after-blocker-resolved", blueBg, blueBorder, expectDismiss: true, expectDetails: false);
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing Info notice after blocker resolution failed.");

            var personNotes = Control<UserControl>("PersonNotes");
            ((ListBox)personNotes.FindName("NotesList")).SelectedItem =
                ((ListBox)personNotes.FindName("NotesList")).Items.Cast<OwnedNote>().Single(n => n.Title == "Daily note");
            ((TabControl)personNotes.FindName("Views")).SelectedItem = personNotes.FindName("EditTab");

            var casey = model.ReportingRoots.Single();
            var avery = casey.Reports.Single(node => node.Person.Email == "avery@example.com");
            void SelectPersonNode(ReportingNode node) =>
                Control<TreeView>("PeopleList").RaiseEvent(
                    new RoutedPropertyChangedEventArgs<object>(null!, node, TreeView.SelectedItemChangedEvent));

            // 3. Non-diverged sync failure: amber, dismissible, non-mutating, fresh identical error re-surfaces, next sync auto-clears!
            var syncFolder = Path.Combine(root, "tones-sync");
            Directory.CreateDirectory(syncFolder);
            if (!model.ConfigureSynchronizationFolder(syncFolder) || !model.SyncNow())
                throw new InvalidOperationException("Sync setup failed: " + model.Status);
            Directory.Delete(syncFolder, recursive: true);
            File.WriteAllText(syncFolder, "blocking sync folder");
            try
            {
                var beforeBytes = WorkspaceFixtures.Bytes(workspace);
                if (model.SyncNow()) throw new InvalidOperationException("Sync should fail on blocked sync folder.");
                PumpUntil(() => model.Synchronization.Error is not null &&
                    Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
                AssertTone("non-diverged-sync-error", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
                var syncErrorText = Control<TextBlock>("NoticeSummary").Text;
                if (!syncErrorText.Contains("Synchronization failed:", StringComparison.Ordinal))
                    throw new InvalidOperationException("Non-diverged sync notice missing failure text: " + syncErrorText);
                Invoke("DismissNoticeButton");
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Dismissing non-diverged sync error must collapse OperationalNotice.");
                AssertWorkspaceBytes(workspace, beforeBytes);
                if (model.Synchronization.Error is null)
                    throw new InvalidOperationException("Dismissing sync notice must not mutate or clear underlying Synchronization.Error.");

                // Fresh occurrence of the EXACT same sync error re-surfaces immediately!
                if (model.SyncNow()) throw new InvalidOperationException("Second sync should also fail.");
                PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
                AssertTone("non-diverged-sync-error-resurfaced", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            }
            finally
            {
                File.Delete(syncFolder);
                Directory.CreateDirectory(syncFolder);
            }
            if (!model.SyncNow()) throw new InvalidOperationException("Recovery sync failed: " + model.Status);
            PumpUntil(() => model.Synchronization.Error is null &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);

            // 4. Clipboard copy failure: dismissible, fresh identical failure re-surfaces, unrelated navigation does NOT clear it, successful copy auto-clears!
            var bytesBeforeCopy = WorkspaceFixtures.Bytes(workspace);
            failCopy = true;
            copyPeer.Invoke();
            PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone("copy-failure-first", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing copy error must collapse OperationalNotice.");
            AssertWorkspaceBytes(workspace, bytesBeforeCopy);
            copyPeer.Invoke();
            PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone("copy-failure-resurfaced", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            SelectPersonNode(casey);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                !Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal))
                throw new InvalidOperationException("Unrelated Person navigation must not clear an active clipboard copy error.");
            failCopy = false;
            copied = "";
            copyPeer.Invoke();
            PumpUntil(() => copied == "casey@example.com" &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);
            SelectPersonNode(avery);

            // 5. Real navigation-blocked notice (dirty Preferred name + OpenImportButton): dismissible without discarding draft,
            // fresh occurrence re-surfaces, and deliberate Person navigation auto-clears the blocked-navigation notice!
            Invoke("EditPreferredNameButton");
            Control<TextBox>("PreferredName").Text = "Retained dirty preferred name";
            Invoke("OpenImportButton");
            PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                Control<TextBlock>("NoticeSummary").Text.Contains("Navigation blocked", StringComparison.Ordinal));
            AssertTone("preferred-name-navigation-blocked", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                Control<TextBox>("PreferredName").Text != "Retained dirty preferred name")
                throw new InvalidOperationException("Dismissing Navigation blocked must collapse notice without discarding Preferred-name draft.");
            Invoke("OpenImportButton");
            PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                Control<TextBlock>("NoticeSummary").Text.Contains("Navigation blocked", StringComparison.Ordinal));
            AssertTone("preferred-name-navigation-blocked-resurfaced", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            SelectPersonNode(casey);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Successful Person navigation must auto-clear navigation-blocked notice.");
            SelectPersonNode(avery);
            if (Control<TextBox>("PreferredName").Text != "Retained dirty preferred name")
                throw new InvalidOperationException("Returning to Avery lost the retained dirty Preferred-name draft.");
            Invoke("CancelPreferredNameButton");

            // 5b. BlockedAction during a pending Favorite save survives unrelated note-typing ShowStatus() refreshes
            // and clears only when the blocked action is retried after work finishes!
            observer.Hold("local-sqlite-commit");
            try
            {
                Invoke("FavoriteButton");
                PumpUntil(() => observer.Entered.IsSet);
                Invoke("OpenImportButton");
                PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                    Control<TextBlock>("NoticeSummary").Text.Contains("local work is in progress", StringComparison.Ordinal));
                AssertTone("blocked-import-during-favorite", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
                ((TextBox)personNotes.FindName("MarkdownEditor")).Text = "Independent note typing during pending favorite";
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                    !Control<TextBlock>("NoticeSummary").Text.Contains("local work is in progress", StringComparison.Ordinal))
                    throw new InvalidOperationException("Unrelated note typing ShowStatus() must not clear an active BlockedAction notice while work is still pending.");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                !Control<TextBlock>("NoticeSummary").Text.Contains("local work is in progress", StringComparison.Ordinal))
                throw new InvalidOperationException("BlockedAction notice must remain until retried or dismissed, not cleared by unrelated ShowStatus().");
            Invoke("OpenImportButton");
            PumpUntil(() => model.IsImportOpen &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);
            var backFromBlockedImport = LogicalDescendants(Control<FrameworkElement>("ImportPanel")).OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople");
            backFromBlockedImport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => !model.IsImportOpen);

            // 6. Real unavailable search match notice: match Morgan via a Person note, edit the note body so the
            // stale SearchResults item no longer matches, press Enter -> amber, dismissible, auto-cleared by Person navigation!
            var morganNote = model.CreatePersonNote("morgan@example.com", "Search probe", "ZirconUnique note body")
                ?? throw new InvalidOperationException("Could not create Morgan note for search-match test: " + model.Status);
            var searchBox = Control<TextBox>("SearchQuery");
            var searchResults = Control<ListBox>("SearchResults");
            searchBox.Text = "ZirconUnique";
            PumpUntil(() => searchResults.Items.Cast<PersonSearchResult>().Any(r => r.Person.Email == "morgan@example.com"));
            searchResults.SelectedItem = searchResults.Items.Cast<PersonSearchResult>().Single(r => r.Person.Email == "morgan@example.com");
            if (!model.EditPersonNote(morganNote.Id, "Search probe", "Replaced body"))
                throw new InvalidOperationException("Could not update Morgan note for stale-search-match test: " + model.Status);
            searchResults.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                new UnshownInputSource { RootVisual = (Visual)window.Content }, 0, Key.Enter)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            PumpUntil(() => Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                Control<TextBlock>("NoticeSummary").Text.Contains("search match is no longer available", StringComparison.Ordinal));
            AssertTone("unavailable-search-match", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            searchBox.Clear();
            SelectPersonNode(casey);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Successful Person navigation must auto-clear unavailable search match notice.");
            SelectPersonNode(avery);

            // 7. Stalled (>3 s) local save: amber, non-dismissible, collapsed Details!
            observer.Hold("local-sqlite-commit");
            try
            {
                ((TextBox)personNotes.FindName("MarkdownEditor")).Text = "Stalled note blocker 208";
                PumpUntil(() => observer.Entered.IsSet);
                PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Stalled &&
                    Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
                AssertTone("persistent-stalled-save", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);

            // 8. Synchronization diverged + coexisting real clipboard copy failure:
            // Dismiss hidden, successful copy clears ONLY copy failure while keeping diverged blocker!
            var peerWorkspace = Path.Combine(root, "tones-diverged-peer");
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                if (!peer.OpenWorkspace(peerWorkspace) ||
                    !peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true) ||
                    !peer.SyncNow() ||
                    !model.EditFavorite("avery@example.com", true) ||
                    !peer.EditFavorite("casey@example.com", true) || !peer.SyncNow())
                    throw new InvalidOperationException("Divergence setup failed in tones test.");
            }
            model.SyncNow();
            PumpUntil(() => model.Synchronization.Diverged &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
            AssertTone("persistent-diverged", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            failCopy = true;
            copyPeer.Invoke();
            PumpUntil(() => Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone("persistent-diverged-plus-transient", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            failCopy = false;
            copied = "";
            copyPeer.Invoke();
            PumpUntil(() => copied == "avery@example.com" &&
                !Control<TextBlock>("NoticeSummary").Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone("persistent-diverged-survives-copy-success", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            var review = model.GetWorkspaceVersionReview()!;
            if (!model.ChooseWorkspaceVersion(review.Id, review.Versions.First(v => v.IsLocal).Revision))
                throw new InvalidOperationException("Failed to resolve divergence: " + model.Status);
            PumpUntil(() => !model.Synchronization.Diverged &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Two-tones/dismissal verification created a native window.");
        }
        finally
        {
            observer.ClearHold();
            ClosePublishedCompiledWindow(window);
        }
    }
}
