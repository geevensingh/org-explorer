using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using OrgExplorer.Workflow.Updates;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private UpdateSettings? updates;
    private readonly HttpClient updateHttp = new();
    private readonly CancellationTokenSource updateLifetime = new();
    private bool updateLifetimeDisposed;
    private Task? activeUpdateCheck;
    private string? updateConfigurationError;
    private bool updateCheckPending;
    private bool manualUpdateCheck;
    private volatile bool showInstallProgress;
    private long updateCheckNoticeGeneration;
    private long updateInstallNoticeGeneration;
    private bool updateHandoffPending;
    private UpdateInstaller? updateInstaller;
    private UpdateRestartJournal? updateJournal;
    private Version? installedVersion;
    private string? updateRecoveryError;

    private void InitializeUpdates(
        Func<UpdateTrust>? loadUpdateTrust = null,
        Func<HttpClient, UpdateTrust, IReleaseFeed>? createReleaseFeed = null,
        Func<HttpClient, IReleasePackageTransport>? createUpdateTransport = null,
        Func<UpdateRestartJournal, IUpdateRestart>? createUpdateRestart = null)
    {
        try
        {
            UpdateTrust trust;
            if (loadUpdateTrust is not null)
            {
                trust = loadUpdateTrust();
            }
            else
            {
                using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("OrgExplorer.UpdateTrust.json")
                    ?? throw new IOException("Embedded update trust is missing.");
                using var reader = new StreamReader(resource);
                trust = UpdateTrust.Parse(reader.ReadToEnd());
            }
            var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion.Split('+')[0];
            var directory = SettingsDirectory;
            installedVersion = Version.Parse(version);
            updateJournal = new(Path.Combine(directory, "update-attempt.json"));
            var transport = createUpdateTransport?.Invoke(updateHttp) ?? UpdateEffects.Transport(updateHttp);
            var restart = createUpdateRestart?.Invoke(updateJournal) ?? UpdateEffects.Restart(updateJournal);
            updateInstaller = new(transport, restart,
                Path.Combine(directory, "staged-updates"), installedVersion);
            updateInstaller.Changed += (_, _) =>
            {
                Interlocked.Increment(ref updateInstallNoticeGeneration);
                if (!updateLifetime.IsCancellationRequested) _ = Dispatcher.BeginInvoke(ShowUpdates);
            };
            var feed = createReleaseFeed?.Invoke(updateHttp, trust) ?? new HttpReleaseFeed(updateHttp, trust.ManifestUrl);
            updates = new(new UpdateChecker(feed, trust, installedVersion),
                Path.Combine(directory, "update-settings.json"), async (release, token) =>
                {
                    if (!manualUpdateCheck && !updateJournal.AllowAutomatic(release)) return;
                    showInstallProgress = true;
                    await updateInstaller.InstallAsync(release, AtSafeUpdatePoint, token);
                });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            UpdateVerificationException or CryptographicException or ArgumentException or FormatException or InvalidOperationException)
        {
            updateConfigurationError = "Update verification configuration is invalid; availability is unknown. Obtain a trusted app rebootstrap. Local use remains available. " + error.Message;
        }
        ShowUpdates();
        Loaded += async (_, _) =>
        {
            await RestoreStartupWorkspaceAsync();
            ShowUpdates();
            if (updates is null || !updates.CheckOnStartup) return;
            await RunUpdateCheck(manual: false);
        };
        Closed += (_, _) => DisposeUpdateLifetime();
    }

    internal Task WaitForUpdateCheckForTestAsync() => activeUpdateCheck ?? Task.CompletedTask;

    private void DisposeUpdateLifetime()
    {
        if (updateLifetimeDisposed) return;
        updateLifetimeDisposed = true;
        updateLifetime.Cancel();
        updateHttp.Dispose();
        updateLifetime.Dispose();
    }

    private async void CheckForUpdates(object sender, RoutedEventArgs e) => await RunUpdateCheck(manual: true);

    private Task RunUpdateCheck(bool manual)
    {
        if (updates is null || updateCheckPending || updateLifetimeDisposed) return Task.CompletedTask;
        var task = RunUpdateCheckCoreAsync(manual);
        activeUpdateCheck = task;
        return task;
    }

    private async Task RunUpdateCheckCoreAsync(bool manual)
    {
        updateCheckPending = true;
        manualUpdateCheck = manual;
        showInstallProgress = false;
        ShowUpdates();
        // HTTP/cryptographic work never owns the Workspace work gate or dispatcher.
        var lifetime = updateLifetime.Token;
        try { await Task.Run(() => updates!.CheckAsync(lifetime)); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            updateCheckPending = false;
            updateCheckNoticeGeneration++;
            if (!lifetime.IsCancellationRequested) ShowUpdates();
            if (forceCloseForTest) updateInstaller?.Dispose();
        }
        if (updateInstaller?.Status == UpdateInstallStatus.Restarting && !lifetime.IsCancellationRequested) Close();
    }

    private async Task<bool> AtSafeUpdatePoint(Action<string?> restart)
    {
        return await Dispatcher.InvokeAsync(async () =>
        {
            updateHandoffPending = true;
            SetUpdateWorkEnabled(false);
            var accepted = false;
            try
            {
                await WaitForLocalWork();
                if (workflow.ProfileEdit is { IsDirty: true } || workflow.LocalSaveError is not null || HasUnsavedRelationship) return false;
                if (HasPreferredNameDraft ||
                    !await PersonNotes.FlushPendingDraftAsync() || !await TeamNotes.FlushPendingDraftAsync()) return false;
                if (!TryLeaveLocalEdits()) return false;
                accepted = await Task.Run(() => workflow.RestartWhenSafe(restart));
                return accepted;
            }
            finally
            {
                updateHandoffPending = false;
                if (!accepted) SetUpdateWorkEnabled(true);
                ShowStatus();
            }
        }).Task.Unwrap();
    }

    private void SetUpdateWorkEnabled(bool enabled)
    {
        ExplorerPanel.IsEnabled = WorkspaceControls.IsEnabled = OpenImportButton.IsEnabled = WorkspaceStartupPanel.IsEnabled =
            ImportControls.IsEnabled = ImportPreviewPanel.IsEnabled = enabled;
        ShowOperationalNotice();
    }

    private void ChangeStartupUpdateChecks(object sender, RoutedEventArgs e)
    {
        // State events also fire when restoring the accepted setting, including after a failed save.
        if (updates is null || StartupUpdateChecks.IsChecked == updates.CheckOnStartup) return;
        updates.SetCheckOnStartup(StartupUpdateChecks.IsChecked == true);
        ShowUpdates();
    }

    private void ShowUpdates()
    {
        CheckForUpdatesButton.IsEnabled = updates is not null && !updateCheckPending;
        StartupUpdateChecks.IsEnabled = updates is not null;
        StartupUpdateChecks.IsChecked = updates?.CheckOnStartup ?? true;
        StartupUpdateStatus.Text = updates?.StartupPreferenceGuidance ?? "Startup update preference is unavailable.";
        var message = showInstallProgress ? updateInstaller?.Message : updateCheckPending
            ? "Checking project-authorized updates… Local browsing and editing remain available."
            : updates?.Result.Message;
        var guidance = updateConfigurationError ??
            string.Join("\n", new[] { message, updates?.PreferenceError, updateRecoveryError, updateJournal?.Message }.Where(text => !string.IsNullOrEmpty(text)));
        var changed = !string.Equals(UpdateGuidance.Text, guidance, StringComparison.Ordinal);
        UpdateGuidance.Text = guidance;
        if (changed && SettingsPanel.Visibility == Visibility.Visible && !string.IsNullOrEmpty(guidance))
            UIElementAutomationPeer.CreatePeerForElement(UpdateGuidance)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        ShowOperationalNotice();
    }

    private void CollectUpdateNoticeItems(List<OperationalNoticeItem> items)
    {
        static void AddUpdateItem(List<OperationalNoticeItem> target, string message, OperationalNoticeSeverity severity,
            bool dismissible, OperationalNoticeCategory category)
        {
            var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var summary = lines.FirstOrDefault() ?? message;
            target.Add(new(summary, severity, dismissible, category, Details: lines.Length > 1 ? message : null));
        }

        if (!dismissedNotices.IsDismissed(NoticeKeys.UpdateConfig, 0, updateConfigurationError) &&
            updateConfigurationError is { } configError)
            AddUpdateItem(items, configError, OperationalNoticeSeverity.Warning, dismissible: true,
                OperationalNoticeCategory.UpdateError);

        if (!dismissedNotices.IsDismissed(NoticeKeys.UpdateRecovery, 0, updateRecoveryError) &&
            updateRecoveryError is { } recoveryError)
            AddUpdateItem(items, recoveryError, OperationalNoticeSeverity.Warning, dismissible: true,
                OperationalNoticeCategory.UpdateError);

        var journalMessage = updateJournal is { RequiresAttention: true } ? updateJournal.Message : null;
        if (!dismissedNotices.IsDismissed(NoticeKeys.UpdateJournal, 0, journalMessage) &&
            !string.IsNullOrEmpty(journalMessage))
            AddUpdateItem(items, journalMessage, OperationalNoticeSeverity.Warning, dismissible: true,
                OperationalNoticeCategory.UpdateError);

        if (showInstallProgress && updateInstaller is not null && !string.IsNullOrEmpty(updateInstaller.Message))
        {
            var kind = UpdateNoticeClassifier.Classify(updateInstaller.Status);
            var installMessage = updateInstaller.Message;
            var installGen = Volatile.Read(ref updateInstallNoticeGeneration);
            if (kind == UpdateNoticeKind.Progress)
            {
                dismissedNotices.Clear(NoticeKeys.UpdateInstall);
                AddUpdateItem(items, installMessage, OperationalNoticeSeverity.Info, dismissible: false,
                    OperationalNoticeCategory.UpdateProgress);
            }
            else if (kind == UpdateNoticeKind.Failure)
            {
                if (!dismissedNotices.IsDismissed(NoticeKeys.UpdateInstall, installGen, installMessage))
                    AddUpdateItem(items, installMessage, OperationalNoticeSeverity.Warning, dismissible: true,
                        OperationalNoticeCategory.UpdateError);
            }
            else
            {
                dismissedNotices.Clear(NoticeKeys.UpdateInstall);
            }
            return;
        }
        dismissedNotices.Clear(NoticeKeys.UpdateInstall);

        if (!updateCheckPending && updates is not null)
        {
            var result = updates.Result;
            var checkError = UpdateNoticeClassifier.Classify(result.Status) == UpdateNoticeKind.Failure
                ? result.Message : null;
            if (!dismissedNotices.IsDismissed(NoticeKeys.UpdateCheck, updateCheckNoticeGeneration, checkError) &&
                !string.IsNullOrEmpty(checkError))
                AddUpdateItem(items, checkError, OperationalNoticeSeverity.Warning, dismissible: true,
                    OperationalNoticeCategory.UpdateError);
        }
    }

    private void DismissUpdateNotices()
    {
        dismissedNotices.Dismiss(NoticeKeys.UpdateConfig, 0, updateConfigurationError);
        dismissedNotices.Dismiss(NoticeKeys.UpdateRecovery, 0, updateRecoveryError);
        if (updateJournal is { RequiresAttention: true })
            dismissedNotices.Dismiss(NoticeKeys.UpdateJournal, 0, updateJournal.Message);
        if (showInstallProgress && updateInstaller is not null &&
            UpdateNoticeClassifier.Classify(updateInstaller.Status) == UpdateNoticeKind.Failure)
            dismissedNotices.Dismiss(NoticeKeys.UpdateInstall, Volatile.Read(ref updateInstallNoticeGeneration), updateInstaller.Message);
        if (!updateCheckPending && updates is not null &&
            UpdateNoticeClassifier.Classify(updates.Result.Status) == UpdateNoticeKind.Failure)
            dismissedNotices.Dismiss(NoticeKeys.UpdateCheck, updateCheckNoticeGeneration, updates.Result.Message);
    }
}
