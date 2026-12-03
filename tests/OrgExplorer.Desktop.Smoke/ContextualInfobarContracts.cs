using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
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
                }), new SnapshotClock()], null)!;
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

            // 5. Diverged synchronization: Review versions button ONLY + collapsed Details; clicking it opens Settings & reveals/loads WorkspaceVersionsPanel without auto-selecting!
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
                    !model.EditFavorite("avery@example.com", true) ||
                    !peer.EditFavorite("casey@example.com", true) || !peer.SyncNow())
                    throw new InvalidOperationException("Divergence setup failed.");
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

    private static void VerifyTwoTonesDismissalAndAutoClear(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "tones-dismissal");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"98000000-0000-4000-8000-000000000010",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id) ||
                seed.CreatePersonNote("avery@example.com", "Daily note", "Saved body") is null)
                throw new InvalidOperationException("Could not seed tones-dismissal workspace: " + seed.Status);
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
                }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var setInfoNotice = windowType.GetMethod("SetInformationalNotice", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var showActionNotice = windowType.GetMethod("ShowActionNotice", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var showNavigationBlocked = windowType.GetMethod("ShowNavigationBlocked", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var categoryType = windowType.Assembly.GetType("OrgExplorer.Desktop.OperationalNoticeCategory", throwOnError: true)!;
        object Category(string name) => Enum.Parse(categoryType, name);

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
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            var casey = model.ReportingRoots.Single();
            var avery = casey.Reports.Single();
            void SelectPersonNode(ReportingNode node) =>
                Control<TreeView>("PeopleList").RaiseEvent(
                    new RoutedPropertyChangedEventArgs<object>(null!, node, TreeView.SelectedItemChangedEvent));
            SelectPersonNode(avery);
            var copyPeer = (IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(Control<TextBlock>("Email"))!
                .GetPattern(PatternInterface.Invoke)!;

            // 1. Two restrained visual tones: pure Info (soft blue), mixed Info+Warning (warm amber), return to Info (soft blue).
            setInfoNotice.Invoke(window, ["Remembered Person is unavailable; showing start view.", true, null]);
            AssertTone("info-dismissible-no-details", blueBg, blueBorder, expectDismiss: true, expectDetails: false);
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing a dismissible Info notice must collapse OperationalNotice.");

            setInfoNotice.Invoke(window, ["Downloading project-authorized update…", false, "Step 1: verifying payload"]);
            AssertTone("info-nondismissible-with-details", blueBg, blueBorder, expectDismiss: false, expectDetails: true);
            if (!Control<TextBlock>("NoticeExtraDetails").Text.Contains("Step 1: verifying payload", StringComparison.Ordinal))
                throw new InvalidOperationException("Informational notice extra details were not populated inside OperationalDetails.");
            setInfoNotice.Invoke(window, [null, true, null]);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Clearing Info notice must collapse OperationalNotice.");

            // Info + dismissible Warning -> warm amber (still dismissible); clearing Warning restores soft blue!
            setInfoNotice.Invoke(window, ["Remembered note was archived; showing current Person.", true, null]);
            AssertTone("info-before-warning", blueBg, blueBorder, expectDismiss: true, expectDetails: false);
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
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing restored Info notice must collapse OperationalNotice.");

            // 2. Non-diverged sync failure: amber, dismissible, non-mutating, fresh identical error re-surfaces, next sync auto-clears!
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

            // 3. Clipboard copy failure: dismissible, fresh identical failure re-surfaces, unrelated navigation does NOT clear it, successful copy auto-clears!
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

            // 4. Navigation-blocked / unavailable-target notice: dismissible without discarding dirty profile draft,
            // fresh occurrence re-surfaces, and successful Person navigation auto-clears BOTH transient notice and linked Stay OperationError!
            Invoke("EditProfileButton");
            Control<TextBox>("Department").Text = "Retained dirty department";
            if (model.TryLeaveProfileEdit(ProfileLeaveDecision.Stay))
                throw new InvalidOperationException("Stay decision should reject leaving.");
            showNavigationBlocked.Invoke(window, ["Navigation blocked: " + model.Status, false, Category("NavigationOrTarget")]);
            AssertTone("stay-navigation-blocked", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                model.ProfileEdit is not { IsDirty: true } || Control<TextBox>("Department").Text != "Retained dirty department")
                throw new InvalidOperationException("Dismissing Navigation blocked must collapse notice without discarding dirty profile draft.");
            if (model.TryLeaveProfileEdit(ProfileLeaveDecision.Stay))
                throw new InvalidOperationException("Second Stay decision should also reject leaving.");
            showNavigationBlocked.Invoke(window, ["Navigation blocked: " + model.Status, false, Category("NavigationOrTarget")]);
            AssertTone("stay-navigation-blocked-resurfaced", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            SelectPersonNode(casey);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                !model.HasUnsavedProfileEdits)
                throw new InvalidOperationException("Successful Person navigation must auto-clear navigation-blocked notice (and linked Stay OperationError) while retaining the dirty draft.");
            SelectPersonNode(avery);
            if (model.ProfileEdit is not { IsDirty: true } || Control<TextBox>("Department").Text != "Retained dirty department")
                throw new InvalidOperationException("Returning to Avery lost the retained dirty profile draft.");
            Invoke("CancelProfileButton");

            // Unavailable search match notice: dismissible, re-surfaces, auto-cleared by successful Person navigation!
            showActionNotice.Invoke(window, ["That search match is no longer available in the validated Workspace.", Category("NavigationOrTarget")]);
            AssertTone("unavailable-search-match", amberBg, amberBorder, expectDismiss: true, expectDetails: false);
            SelectPersonNode(casey);
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Successful Person navigation must auto-clear unavailable search match notice.");
            SelectPersonNode(avery);

            // 5. Persistent blocker protection (alone AND alongside a transient notice): Dismiss is hidden AND unrelated success NEVER hides persistent blocker!
            var personNotes = Control<UserControl>("PersonNotes");
            ((TabControl)personNotes.FindName("Views")).SelectedItem = personNotes.FindName("EditTab");
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                ((TextBox)personNotes.FindName("MarkdownEditor")).Text = "Locked note blocker";
                PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Failed && model.HasFailedLocalNoteDrafts &&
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
            // Reconcile while failed note draft remains -> Recovered-with-drafts is STILL a non-dismissible persistent blocker!
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Recovered &&
                ((Button)personNotes.FindName("RetryButton")).IsEnabled);
            AssertTone("persistent-recovered-with-retained-draft", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            // Coexisting dismissible Info notice stays amber & non-dismissible until persistent blocker is resolved!
            setInfoNotice.Invoke(window, ["Remembered view recovered.", true, null]);
            AssertTone("persistent-overrides-info-tone-and-dismiss", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            ((Button)personNotes.FindName("RetryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            // Once persistent blocker resolves, the Info notice returns to soft blue & dismissible!
            AssertTone("info-restored-after-blocker-resolved", blueBg, blueBorder, expectDismiss: true, expectDetails: false);
            Invoke("DismissNoticeButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Dismissing Info notice after blocker resolution failed.");

            // Stalled (>3 s) local save: amber, non-dismissible, collapsed Details!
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

            // Synchronization diverged + transient navigation notice: Dismiss hidden, navigating clears transient notice while keeping diverged blocker!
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
            showActionNotice.Invoke(window, ["That search match is no longer available in the validated Workspace.", Category("NavigationOrTarget")]);
            AssertTone("persistent-diverged-plus-transient", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            SelectPersonNode(casey);
            AssertTone("persistent-diverged-survives-navigation", amberBg, amberBorder, expectDismiss: false, expectDetails: true);
            if (Control<TextBlock>("NoticeSummary").Text.Contains("search match", StringComparison.Ordinal))
                throw new InvalidOperationException("Successful navigation did not clear the coexisting search-match notice.");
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
