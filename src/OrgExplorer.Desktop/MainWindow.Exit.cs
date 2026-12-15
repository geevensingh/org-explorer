using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using OrgExplorer.Workflow.Updates;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private readonly TimeProvider exitClock;
    private readonly Action<int> terminateProcess;
    private CancellationTokenSource? exitIntent;
    private bool normalExitReady;
    private bool forceCloseForTest;
    private bool windowClosed;
    private ITimer? exitFeedbackTimer;

    private bool HasUnsavedWindowChanges => workPending || HasPreferredNameDraft || HasUnsavedRelationship ||
        PersonNotes.HasUnsavedChanges || TeamNotes.HasUnsavedChanges;
    private bool CanFinishNormalExit => !updateHandoffPending && !synchronizationPending &&
        !HasUnsavedWindowChanges && workflow.ExitStatus.CanClose;

    internal bool IsClosedForTest => windowClosed;
    internal Action? AfterExitPreparationForTest { get; set; }

    internal void ForceCloseForTest()
    {
        forceCloseForTest = true;
        favoriteScrollTimer.Stop();
        if (!windowClosed)
        {
            CancelExitIntent();
            Close();
        }
        DisposeUpdateLifetime();
        if (!updateCheckPending && activeUpdateCheck is not { IsCompleted: false })
            updateInstaller?.Dispose();
    }

    private void InitializeExit()
    {
        Closing += RequestWindowExit;
        Closed += (_, _) =>
        {
            windowClosed = true;
            CancelExitIntent();
            workflow.Dispose();
        };
    }

    private void StartExitFeedbackTimer()
    {
        exitFeedbackTimer?.Dispose();
        exitFeedbackTimer = exitClock.CreateTimer(_ => Dispatcher.BeginInvoke(RefreshExitDecisionIfActive),
            null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
    }

    private void StopExitFeedbackTimer()
    {
        exitFeedbackTimer?.Dispose();
        exitFeedbackTimer = null;
    }

    private void RequestWindowExit(object? sender, CancelEventArgs e)
    {
        if (forceCloseForTest) return;
        // The signed updater retains its own safe-point/restart contract.
        if (updateInstaller?.Status == UpdateInstallStatus.Restarting &&
            !updateHandoffPending && !HasUnsavedWindowChanges && !workflow.Synchronization.Diverged &&
            workflow.CanSafelyClose) return;
        if (normalExitReady && CanFinishNormalExit) return;
        if (!workflow.Synchronization.Supported && CanFinishNormalExit) return;
        e.Cancel = true;
        normalExitReady = false;
        var quietLocalExit = workflow.Synchronization.Folder is null && CanFinishNormalExit;
        if (exitIntent is not null) { ShowExitDecision(); return; }
        var intent = exitIntent = new();
        if (!quietLocalExit)
            ShowExitDecision();
        StartExitFeedbackTimer();
        ContinueExitAsync(intent);
    }

    private async void ContinueExitAsync(CancellationTokenSource intent)
    {
        var token = intent.Token;
        using var periodicSuppression = workflow.SuppressPeriodicSynchronization();
        try
        {
            // Never recursively call Close inside WPF's Closing event.
            await Dispatcher.Yield(DispatcherPriority.Background);
            while (ReferenceEquals(exitIntent, intent))
            {
                token.ThrowIfCancellationRequested();
                while (updateHandoffPending || synchronizationPending)
                    await Task.Delay(TimeSpan.FromMilliseconds(50), exitClock, token);
                var preparation = workflow.PrepareForExitAsync(token);
                await WaitForLocalWork().WaitAsync(token);
                await preparation;
                AfterExitPreparationForTest?.Invoke();
                await Dispatcher.Yield(DispatcherPriority.Background);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(exitIntent, intent)) return;
                if (CanFinishNormalExit)
                {
                    normalExitReady = true;
                    Close();
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(50), exitClock, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            if (ReferenceEquals(exitIntent, intent))
            {
                ShowExitDecision();
                ExitRisk.Text = "Normal exit could not finish: " + error.Message + "\n" + workflow.ExitStatus.Message;
                StopExitFeedbackTimer();
            }
        }
        finally
        {
            if (ReferenceEquals(exitIntent, intent))
            {
                exitIntent = null;
                StopExitFeedbackTimer();
            }
            intent.Dispose();
        }
    }

    private void RefreshExitDecisionIfActive()
    {
        if (exitIntent is not null && (!CanFinishNormalExit || workflow.Synchronization.Folder is not null ||
            ExitDecision.Visibility == Visibility.Visible))
            ShowExitDecision();
    }

    private void ShowExitDecision()
    {
        if (exitIntent is null) return;
        if (ExitDecision.Visibility != Visibility.Visible)
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            UpdateMainViews();
            ExitDecision.Visibility = Visibility.Visible;
            UpdatePeopleNavigation();
        }
        var state = workflow.ExitStatus;
        ExitRisk.Text = (updateHandoffPending ? "Update handoff is pending. Exit anyway stops without waiting for it.\n" : "") +
            (synchronizationConfigurationPending && !state.IsConfiguringSynchronization ? "Synchronization folder configuration is in progress. Browsing remains available.\n" : "") +
            (HasUnsavedWindowChanges && !state.HasUnsavedChanges ? "Local edits or work are not confirmed saved and may be lost if you exit.\n" : "") +
            state.Message;
    }

    private void CancelExit(object sender, RoutedEventArgs e) => CancelExitIntent();

    private void CancelExitIntent()
    {
        var previous = exitIntent;
        exitIntent = null;
        normalExitReady = false;
        StopExitFeedbackTimer();
        ExitDecision.Visibility = Visibility.Collapsed;
        UpdatePeopleNavigation();
        previous?.Cancel();
    }

    private void ExitAnyway(object sender, RoutedEventArgs e)
    {
        // Do not run Closing/owned-window vetoes or wait for workers/Dispose.
        // SQLite rolls back incomplete transactions; committed recovery evidence stays on disk.
        terminateProcess(0);
    }
}
