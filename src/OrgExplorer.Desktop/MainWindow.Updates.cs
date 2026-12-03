using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using OrgExplorer.Workflow.Updates;

namespace OrgExplorer.Desktop;

internal sealed record UpdateBoundary(
    Func<UpdateTrust> ReadTrust,
    Func<UpdateTrust, IReleaseFeed> CreateFeed,
    IReleasePackageTransport? PackageTransport = null,
    IUpdateRestart? Restart = null,
    Version? InstalledVersion = null);

public partial class MainWindow
{
    private readonly UpdateBoundary? updateBoundary;
    private UpdateSettings? updates;
    private readonly HttpClient updateHttp = new();
    private readonly CancellationTokenSource updateLifetime = new();
    private string? updateConfigurationError;
    private bool updateCheckPending;
    private bool manualUpdateCheck;
    private volatile bool showInstallProgress;
    private long updateCheckNoticeGeneration;
    private long updateInstallNoticeGeneration;
    private bool dismissedUpdateConfigurationError;
    private string? dismissedUpdateRecoveryError;
    private string? dismissedUpdateJournalAttention;
    private (long Generation, string Message)? dismissedUpdateCheckFailure;
    private (long Generation, string Message)? dismissedUpdateInstallFailure;
    private bool updateHandoffPending;
    private UpdateInstaller? updateInstaller;
    private UpdateRestartJournal? updateJournal;
    private Version? installedVersion;
    private string? updateRecoveryError;

    private void InitializeUpdates()
    {
        try
        {
            UpdateTrust trust;
            if (updateBoundary is not null)
                trust = updateBoundary.ReadTrust();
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
            installedVersion = updateBoundary?.InstalledVersion ?? Version.Parse(version);
            updateJournal = new(Path.Combine(directory, "update-attempt.json"));
            updateInstaller = new(
                updateBoundary?.PackageTransport ?? UpdateEffects.Transport(updateHttp),
                updateBoundary?.Restart ?? UpdateEffects.Restart(updateJournal),
                Path.Combine(directory, "staged-updates"), installedVersion);
            updateInstaller.Changed += (_, _) =>
            {
                Interlocked.Increment(ref updateInstallNoticeGeneration);
                if (!updateLifetime.IsCancellationRequested) _ = Dispatcher.BeginInvoke(ShowUpdates);
            };
            var feed = updateBoundary is not null
                ? updateBoundary.CreateFeed(trust)
                : new HttpReleaseFeed(updateHttp, trust.ManifestUrl);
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
        Closed += (_, _) => { updateLifetime.Cancel(); updateHttp.Dispose(); updateLifetime.Dispose(); };
    }

    private async void CheckForUpdates(object sender, RoutedEventArgs e) => await RunUpdateCheck(manual: true);

    private async Task RunUpdateCheck(bool manual)
    {
        if (updates is null || updateCheckPending) return;
        updateCheckPending = true;
        manualUpdateCheck = manual;
        showInstallProgress = false;
        ShowUpdates();
        // HTTP/cryptographic work never owns the Workspace work gate or dispatcher.
        var lifetime = updateLifetime.Token;
        try { await Task.Run(() => updates.CheckAsync(lifetime)); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            updateCheckPending = false;
            updateCheckNoticeGeneration++;
            if (!lifetime.IsCancellationRequested) ShowUpdates();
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
        UpdateGuidance.Text = updateConfigurationError ??
            string.Join("\n", new[] { message, updates?.PreferenceError, updateRecoveryError, updateJournal?.Message }.Where(text => !string.IsNullOrEmpty(text)));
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

        if (updateConfigurationError is { } configError && !dismissedUpdateConfigurationError)
            AddUpdateItem(items, configError, OperationalNoticeSeverity.Warning, dismissible: true,
                OperationalNoticeCategory.UpdateError);

        if (updateRecoveryError is null) dismissedUpdateRecoveryError = null;
        else if (!string.Equals(dismissedUpdateRecoveryError, updateRecoveryError, StringComparison.Ordinal))
            AddUpdateItem(items, updateRecoveryError, OperationalNoticeSeverity.Warning, dismissible: true,
                OperationalNoticeCategory.UpdateError);

        if (updateJournal is not { RequiresAttention: true } || string.IsNullOrEmpty(updateJournal.Message))
            dismissedUpdateJournalAttention = null;
        else if (!string.Equals(dismissedUpdateJournalAttention, updateJournal.Message, StringComparison.Ordinal))
            AddUpdateItem(items, updateJournal.Message, OperationalNoticeSeverity.Warning, dismissible: true,
                OperationalNoticeCategory.UpdateError);

        if (showInstallProgress && updateInstaller is not null && !string.IsNullOrEmpty(updateInstaller.Message))
        {
            var status = updateInstaller.Status;
            var installMessage = updateInstaller.Message;
            var installGen = Volatile.Read(ref updateInstallNoticeGeneration);
            if (status is UpdateInstallStatus.Downloading or UpdateInstallStatus.Verifying or
                UpdateInstallStatus.WaitingForLocalWork or UpdateInstallStatus.Restarting)
            {
                AddUpdateItem(items, installMessage, OperationalNoticeSeverity.Info, dismissible: false,
                    OperationalNoticeCategory.UpdateProgress);
            }
            else if (status is UpdateInstallStatus.DownloadFailed or UpdateInstallStatus.VerificationFailed or
                UpdateInstallStatus.LocalWorkBlocked or UpdateInstallStatus.InstallFailed)
            {
                var dismissed = dismissedUpdateInstallFailure is { } d &&
                    d.Generation == installGen &&
                    string.Equals(d.Message, installMessage, StringComparison.Ordinal);
                if (!dismissed)
                    AddUpdateItem(items, installMessage, OperationalNoticeSeverity.Warning, dismissible: true,
                        OperationalNoticeCategory.UpdateError);
            }
            return;
        }

        if (!updateCheckPending && updates is not null)
        {
            var result = updates.Result;
            if (result.Status is ReleaseCheckStatus.VerificationFailed or ReleaseCheckStatus.NotConfigured or
                ReleaseCheckStatus.Failed && !string.IsNullOrEmpty(result.Message))
            {
                var dismissed = dismissedUpdateCheckFailure is { } d &&
                    d.Generation == updateCheckNoticeGeneration &&
                    string.Equals(d.Message, result.Message, StringComparison.Ordinal);
                if (!dismissed)
                    AddUpdateItem(items, result.Message, OperationalNoticeSeverity.Warning, dismissible: true,
                        OperationalNoticeCategory.UpdateError);
            }
            else
            {
                dismissedUpdateCheckFailure = null;
            }
        }
    }

    private void DismissUpdateNotices()
    {
        if (updateConfigurationError is not null)
            dismissedUpdateConfigurationError = true;
        if (updateRecoveryError is not null)
            dismissedUpdateRecoveryError = updateRecoveryError;
        if (updateJournal is { RequiresAttention: true } && !string.IsNullOrEmpty(updateJournal.Message))
            dismissedUpdateJournalAttention = updateJournal.Message;
        if (showInstallProgress && updateInstaller is not null && !string.IsNullOrEmpty(updateInstaller.Message) &&
            updateInstaller.Status is UpdateInstallStatus.DownloadFailed or UpdateInstallStatus.VerificationFailed or
            UpdateInstallStatus.LocalWorkBlocked or UpdateInstallStatus.InstallFailed)
            dismissedUpdateInstallFailure = (Volatile.Read(ref updateInstallNoticeGeneration), updateInstaller.Message);
        if (!updateCheckPending && updates is not null &&
            updates.Result.Status is ReleaseCheckStatus.VerificationFailed or ReleaseCheckStatus.NotConfigured or
            ReleaseCheckStatus.Failed && !string.IsNullOrEmpty(updates.Result.Message))
            dismissedUpdateCheckFailure = (updateCheckNoticeGeneration, updates.Result.Message);
    }
}
