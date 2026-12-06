using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private readonly TimeProvider openingClock;
    private ITimer? openingTimer;
    private bool openingViewPending;
    private WorkspaceOpening? plannedOpening;
    private long plannedOpeningStarted;
    private Guid? previousOpeningAttempt;

    private void InitializeOpeningPresentation()
    {
        workflow.WorkspaceOpeningChanged += OpeningChanged;
        Closed += (_, _) =>
        {
            openingTimer?.Dispose();
            openingTimer = null;
            workflow.WorkspaceOpeningChanged -= OpeningChanged;
        };
        if ((updateJournal?.PendingWorkspace ?? workspaceSettings.LastWorkspacePath) is { } path)
            BeginOpeningView(path, WorkspaceOpenMode.ExistingOnly);
        else
        {
            SettingsPanel.Visibility = Visibility.Visible;
            ShowStatus();
            FocusSettingsOpen();
        }
    }

    private void OpeningChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (openingViewPending) ShowOpeningProgress();
        });

    private void BeginOpeningView(string path, WorkspaceOpenMode mode)
    {
        openingViewPending = true;
        previousOpeningAttempt = workflow.Opening?.AttemptId;
        plannedOpening = new(Guid.Empty, path, mode, WorkspaceOpeningStep.Checking, []);
        plannedOpeningStarted = openingClock.GetTimestamp();
        OpeningDetails.IsExpanded = false;
        OpeningCopyFeedback.Text = "";
        SettingsPanel.Visibility = Visibility.Collapsed;
        WorkspaceChrome.Visibility = ExplorerChrome.Visibility = Visibility.Collapsed;
        WorkspaceChrome.IsEnabled = ExplorerChrome.IsEnabled = false;
        SettingsPanel.IsEnabled = false;
        ExplorerPanel.IsEnabled = ImportPanel.IsEnabled = PersonNotes.IsEnabled = TeamNotes.IsEnabled = false;
        OpenWorkspaceButton.IsEnabled = CreateLocalSqliteWorkspaceButton.IsEnabled = false;
        OpeningPanel.Visibility = Visibility.Visible;
        ShowWorkspaceStartup();
        Keyboard.ClearFocus();
        FocusManager.SetFocusedElement(this, CopyOpeningDiagnosticsButton);
        ShowOpeningProgress();
        openingTimer?.Dispose();
        openingTimer = openingClock.CreateTimer(_ => Dispatcher.BeginInvoke(() =>
        {
            if (openingViewPending) ShowOpeningProgress();
        }), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        Dispatcher.BeginInvoke(() =>
        {
            if (openingViewPending && IsVisible) CopyOpeningDiagnosticsButton.Focus();
        }, DispatcherPriority.Input);
    }

    private void ShowOpeningProgress()
    {
        if (plannedOpening is not { } planned) return;
        var presentation = workflow.OpeningPresentation;
        OpeningPanel.DataContext = presentation is not null &&
            presentation.Attempt.AttemptId != previousOpeningAttempt &&
            string.Equals(presentation.Attempt.Path, planned.Path, StringComparison.OrdinalIgnoreCase)
            ? presentation : new WorkspaceOpeningPresentation(planned, openingClock.GetElapsedTime(plannedOpeningStarted));
    }

    private void EndOpeningView()
    {
        openingTimer?.Dispose();
        openingTimer = null;
        openingViewPending = false;
        OpeningPanel.Visibility = Visibility.Collapsed;
        WorkspaceChrome.IsEnabled = ExplorerChrome.IsEnabled = true;
        SettingsPanel.IsEnabled = true;
        ExplorerPanel.IsEnabled = ImportPanel.IsEnabled = !updateHandoffPending;
        PersonNotes.IsEnabled = TeamNotes.IsEnabled = !workPending;
        OpenWorkspaceButton.IsEnabled = CreateLocalSqliteWorkspaceButton.IsEnabled = !workPending;
        WorkspaceChrome.Visibility = ExplorerChrome.Visibility = Visibility.Visible;
        if (!workflow.IsWorkspaceCurrent) SettingsPanel.Visibility = Visibility.Visible;
        UpdateMainViews();
        ShowStatus();
        if (SettingsPanel.Visibility == Visibility.Visible) FocusSettingsOpen();
        else Dispatcher.BeginInvoke(() =>
        {
            if (!openingViewPending && SettingsPanel.Visibility != Visibility.Visible)
            {
                FocusManager.SetFocusedElement(this, SearchQuery);
                if (IsVisible) SearchQuery.Focus();
            }
        }, DispatcherPriority.Input);
    }

    private void FocusSettingsOpen() => Dispatcher.BeginInvoke(() =>
    {
        if (openingViewPending || SettingsPanel.Visibility != Visibility.Visible || !OpenWorkspaceButton.IsEnabled) return;
        var target = failedWorkspaceOpen is not null && RetryStartupWorkspaceButton.IsEnabled
            ? RetryStartupWorkspaceButton : OpenWorkspaceButton;
        FocusManager.SetFocusedElement(this, target);
        if (IsVisible) target.Focus();
    }, DispatcherPriority.Input);

    private void CopyOpeningDiagnostics(object sender, RoutedEventArgs e)
    {
        ShowOpeningProgress();
        if (OpeningPanel.DataContext is not WorkspaceOpeningPresentation presentation) return;
        try
        {
            writeClipboard(presentation.Diagnostics);
            OpeningCopyFeedback.Text = "Opening diagnostics copied.";
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException)
        {
            OpeningCopyFeedback.Text = "Opening diagnostics could not be copied: " + error.Message;
        }

    }

    private void CancelWorkspaceOpening(object sender, RoutedEventArgs e)
    {
        if (!openingViewPending || OpeningPanel.DataContext is not WorkspaceOpeningPresentation presentation) return;
        if (!workflow.CancelWorkspaceOpening(presentation.Attempt.AttemptId)) return;
        ShowOpeningProgress();
        FocusManager.SetFocusedElement(this, CopyOpeningDiagnosticsButton);
        if (IsVisible) CopyOpeningDiagnosticsButton.Focus();
    }
}
