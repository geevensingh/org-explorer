using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using OrgExplorer.Workflow;
using OrgExplorer.Workflow.Updates;

namespace OrgExplorer.Desktop;

public partial class MainWindow : Window
{
    private readonly WorkspaceViewModel workflow;
    private bool CanEditCurrentWorkspace => workflow.CanEditLocalWorkspace && workflow.Compatibility.SupportsOrdinaryEdits;
    private readonly Func<Window, string?> chooseWorkspaceFolder;
    private readonly Action<string> writeClipboard;
    private readonly TimeProvider synchronizationClock;
    private Guid? preview;
    private string? selectedEmail;
    private bool loading;
    private LocalSavePhase lastNoteControlLocalSavePhase;
    private bool syncingNoteControls;
    private readonly HashSet<string> expandedPeople = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TreeViewItem, object> treeRestorers = new();

    static MainWindow() => App.RequireAltForAccessKeys();

    public MainWindow() : this(ApplicationWorkflow.CreateFileBacked(new BrowserProfileLinkOpener())) { }

    internal MainWindow(IApplicationWorkflow application) : this(application, ChooseWorkspaceFolder) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder)
        : this(application, chooseWorkspaceFolder, System.Windows.Clipboard.SetText) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder, Action<string> writeClipboard)
        : this(application, chooseWorkspaceFolder, writeClipboard, TimeProvider.System) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder,
        Action<string> writeClipboard, TimeProvider synchronizationClock)
        : this(application, chooseWorkspaceFolder, writeClipboard, synchronizationClock, TimeProvider.System) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder,
        Action<string> writeClipboard, TimeProvider synchronizationClock, TimeProvider openingClock)
        : this(application, chooseWorkspaceFolder, writeClipboard, synchronizationClock, openingClock, TimeProvider.System) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder,
        Action<string> writeClipboard, TimeProvider synchronizationClock, TimeProvider openingClock,
        TimeProvider copyFeedbackClock)
        : this(application, chooseWorkspaceFolder, writeClipboard, synchronizationClock, openingClock,
            copyFeedbackClock, TimeProvider.System) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder,
        Action<string> writeClipboard, TimeProvider synchronizationClock, TimeProvider openingClock,
        TimeProvider copyFeedbackClock, TimeProvider treeSizingClock)
        : this(application, chooseWorkspaceFolder, writeClipboard, synchronizationClock, openingClock,
            copyFeedbackClock, treeSizingClock, TimeProvider.System) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder,
        Action<string> writeClipboard, TimeProvider synchronizationClock, TimeProvider openingClock,
        TimeProvider copyFeedbackClock, TimeProvider treeSizingClock, TimeProvider exitClock)
        : this(application, chooseWorkspaceFolder, writeClipboard, synchronizationClock, openingClock,
            copyFeedbackClock, treeSizingClock, exitClock, null, null, null, null, null, null) { }

    internal MainWindow(IApplicationWorkflow application, Func<Window, string?> chooseWorkspaceFolder,
        Action<string> writeClipboard, TimeProvider synchronizationClock, TimeProvider openingClock,
        TimeProvider copyFeedbackClock, TimeProvider treeSizingClock, TimeProvider exitClock,
        TimeProvider? workflowClock, TimeProvider? noteAutosaveClock,
        Func<UpdateTrust>? loadUpdateTrust,
        Func<HttpClient, UpdateTrust, IReleaseFeed>? createReleaseFeed,
        Func<HttpClient, IReleasePackageTransport>? createUpdateTransport,
        Func<UpdateRestartJournal, IUpdateRestart>? createUpdateRestart,
        Action<int>? terminateProcess = null,
        IWindowPlacementNative? placementNative = null,
        Action<string>? placementDiagnostic = null)
    {
        this.chooseWorkspaceFolder = chooseWorkspaceFolder;
        this.writeClipboard = writeClipboard;
        this.synchronizationClock = synchronizationClock;
        this.openingClock = openingClock;
        this.copyFeedbackClock = copyFeedbackClock;
        this.treeSizingClock = treeSizingClock;
        this.exitClock = exitClock;
        this.terminateProcess = terminateProcess ?? Environment.Exit;
        workflow = new(application, workspaceSettings, timeProvider: workflowClock,
            synchronizationTimeProvider: synchronizationClock, openingTimeProvider: openingClock,
            noteAutosaveTimeProvider: noteAutosaveClock);
        InitializeComponent();
        InitializeProfileCopyFeedback();
        InitializeOperationalNotices();
        PeopleList.DataContext = workflow;
        InitializeTreeExpansion();
        InitializeTreeSizing();
        InitializeSelectionRevealScrollTracking();
        InitializeDirectTreeInteraction();
        PreviewKeyDown += HandleWindowPreviewKeyDown;
        InitializeUpdates(loadUpdateTrust, createReleaseFeed, createUpdateTransport, createUpdateRestart);
        SettingsGuidance.Text = workflow.Compatibility.Guidance;
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        ApplicationVersion.Text = $"Org explorer {version} (Windows x64 / win)";
        PersonNotes.Attach(workflow, () =>
        {
            if (syncingNoteControls) return;
            SyncImportPreviewState();
            ShowStatus();
        });
        AttachTeamNotes();
        Photo.PhotoEdited += EditPersonPhoto;
        workflow.WorkspaceChanged += (_, e) => Dispatcher.BeginInvoke(() =>
        {
            if (e is WorkspaceChangedEventArgs { StatusOnly: true })
            {
                SyncImportPreviewState();
                if (workPending) ShowSynchronizationStatus();
                else ShowStatus();
                return;
            }
            if (workPending)
            {
                externalRefreshPending = true;
                if (workflow.LocalSave.EditsPaused)
                {
                    RefreshNoteControlsForLocalSave();
                    ShowStatus();
                }
            }
            else RefreshExternalWorkspace();
        });
        InitializeExit();
        InitializeOpeningPresentation();
        InitializePlacement(placementNative ?? new WindowPlacementNative(),
            placementDiagnostic ?? (message => System.Diagnostics.Trace.TraceWarning(message)));
    }
    private static string? ChooseWorkspaceFolder(Window owner)
    {
        var dialog = new OpenFolderDialog { Title = "Open Workspace" };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }
    private void ChooseImport(object sender, RoutedEventArgs e)
    {
        if (!TryLeaveLocalEdits(forImport: true)) return;
        ClearTransientNotice(OperationalNoticeCategory.BlockedAction);
        var dialog = new OpenFileDialog { Filter = "Import JSON|*.json", Title = "Choose an Import batch" };
        if (dialog.ShowDialog(this) == true) ImportPath.Text = dialog.FileName;
    }
    private void OpenImportView(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        UpdateMainViews();
        if (workflow.IsImportOpen || !TryLeaveLocalEdits(forImport: true)) return;
        if (!workflow.TryOpenImport())
        {
            ShowNavigationBlocked("Navigation blocked: " + workflow.Status, category: OperationalNoticeCategory.BlockedAction);
            return;
        }
        ClearTransientNotice(OperationalNoticeCategory.BlockedAction, OperationalNoticeCategory.NavigationOrTarget);
        ShowStatus();
    }
    private void ShowPeopleView(object sender, RoutedEventArgs e)
    {
        if (!TryLeaveLocalEdits(browsing: true)) return;
        workflow.ShowPeople();
        ClearImportPreview();
        ClearTransientNotice(OperationalNoticeCategory.BlockedAction, OperationalNoticeCategory.NavigationOrTarget);
        RefreshPeople();
        ShowStatus();
    }
    private void ChangeImportPath(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        ClearImportPreview();
        StatusText.Text = "Import file selection changed. Preview again before Apply. No data changes until Apply.";
    }
    private void ShowImportPreviewValidating()
    {
        const string message = "Validating Import preview...";
        ImportPreviewStatus.Text = message;
        ImportPreviewStatus.Visibility = Visibility.Visible;
        ImportDiagnostics.Text = "";
        ImportDiagnostics.Visibility = ImportImpactText.Visibility = ImportActionsText.Visibility =
            ImportObservationText.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(ImportDiagnostics, "");
        ImportImpactText.Text = ImportActionsText.Text = ImportObservationText.Text = "";
        PreviewText.ItemsSource = Array.Empty<object>();
        System.Windows.Automation.AutomationProperties.SetName(PreviewText, message);
    }

    private void ClearImportPreviewStatus()
    {
        ImportPreviewStatus.Text = "";
        ImportPreviewStatus.Visibility = Visibility.Collapsed;
    }

    private void ClearImportPreview()
    {
        preview = null;
        ApplyButton.IsEnabled = false;
        ClearImportPreviewStatus();
        ImportDiagnostics.Text = "";
        ImportDiagnostics.Visibility = ImportImpactText.Visibility = ImportActionsText.Visibility =
            ImportObservationText.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(ImportDiagnostics, "");
        ImportImpactText.Text = ImportActionsText.Text = ImportObservationText.Text = "";
        const string guidance = "Choose an Import batch and preview again. No data changes until Apply.";
        PreviewText.ItemsSource = new[] { guidance };
        System.Windows.Automation.AutomationProperties.SetName(PreviewText, guidance);
    }

    private void ShowImportReadError(string message)
    {
        preview = null;
        ApplyButton.IsEnabled = false;
        ClearImportPreviewStatus();
        ImportDiagnostics.Text = message;
        ImportDiagnostics.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(ImportDiagnostics, message);
        ImportImpactText.Visibility = ImportActionsText.Visibility = ImportObservationText.Visibility = Visibility.Collapsed;
        ImportImpactText.Text = ImportActionsText.Text = ImportObservationText.Text = "";
        PreviewText.ItemsSource = Array.Empty<object>();
        System.Windows.Automation.AutomationProperties.SetName(PreviewText, message);
    }

    private bool IsCurrentImportPreviewValid() =>
        preview is { } id && workflow.IsWorkspaceCurrent &&
        CanEditCurrentWorkspace && workflow.CanEnterImport &&
        workflow.PendingImportPreviewId == id;

    private string GetStaleImportPreviewMessage() =>
        !workflow.IsWorkspaceCurrent
            ? "Workspace became unavailable. Validate or reopen the Workspace and preview again before Apply. No data changes until Apply."
            : workflow.Synchronization.Diverged
                ? "Workspace versions diverged. Resolve versions in Settings and preview again before Apply. No data changes until Apply."
                : workflow.LocalSave.EditsPaused
                    ? "Local saving is paused. Reconcile local storage and preview again before Apply. No data changes until Apply."
                    : "Workspace changed since this preview was generated. Preview again before Apply. No data changes until Apply.";

    private void InvalidateStaleImportPreview(string message)
    {
        preview = null;
        ApplyButton.IsEnabled = false;
        ClearImportPreviewStatus();
        ImportDiagnostics.Text = message;
        ImportDiagnostics.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(ImportDiagnostics, message);
        ImportImpactText.Visibility = ImportActionsText.Visibility = ImportObservationText.Visibility = Visibility.Collapsed;
        ImportImpactText.Text = ImportActionsText.Text = ImportObservationText.Text = "";
        PreviewText.ItemsSource = new[] { message };
        System.Windows.Automation.AutomationProperties.SetName(PreviewText, message);
    }

    private void SyncImportPreviewState()
    {
        if (preview is null)
        {
            ApplyButton.IsEnabled = false;
            return;
        }
        if (IsCurrentImportPreviewValid())
        {
            ApplyButton.IsEnabled = !workPending;
            return;
        }
        InvalidateStaleImportPreview(GetStaleImportPreviewMessage());
    }
    private void DiscardImportChanges(object sender, RoutedEventArgs e)
    {
        if (workPending)
        {
            ShowNavigationBlocked("Import discard blocked: local work is in progress. Please wait for it to finish.",
                category: OperationalNoticeCategory.BlockedAction);
            return;
        }
        workflow.DiscardImportChanges();
        ClearImportPreview();
        ClearTransientNotice(OperationalNoticeCategory.BlockedAction);
        ShowStatus();
    }
    private async void OpenWorkspace(object sender, RoutedEventArgs e)
    {
        if (workPending) return;
        if (chooseWorkspaceFolder(this) is not { } path) return;
        await OpenWorkspaceAtPathAsync(path);
    }

    private void ConfirmImportPath(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || e.IsRepeat || !PreviewButton.IsEnabled) return;
        e.Handled = true;
        PreviewImport(sender, e);
    }

    private void PresentWorkspaceOpen()
    {
        ResetTreeSizing();
        ResetTransientNoticesForWorkspaceOpen();
        var destination = workflow.PeopleNavigation;
        if (destination.SelectedEmail is null)
        {
            PersonNotes.OpenPerson(null);
            TeamNotes.OpenPerson(null);
        }
        ClearImportPreview();
        failedProfileEdits.Clear();
        selectedEmail = null;
        ResetSelectedPersonStructuralPosition();
        ClearSearchContext(clearSelection: false);
        FavoriteButton.IsEnabled = false;
        FavoriteStatus.Text = "Select a Person.";
        expandedPeople.Clear();
        reportingRows.Clear();
        CancelPendingPeopleReveal();
        ShowTreeExpansion();
        loading = true;
        SearchQuery.Text = destination.Query;
        loading = false;
        queryDirty = true;
        ArrangeWorkspace();
        ClearPersonEditors();
        ClearPersonArchival();
        ShowProfileTimeline(null);
        ProfileHeading.Text = DirectoryName.Text = Email.Text = "";
        ShowPersonCategory(null);
        ShowReportingSummary(null);
        Manager.Content = "No Person selected";
        Manager.Tag = null;
        Manager.IsEnabled = false;
        ReportsList.ItemsSource = null;
        ReportCount.Text = "Imported reports (not a full-company count)";
        Photo.Show(null);
        Photo.CanEdit = false;
        RefreshPeople();
        if (destination.SelectedEmail is { } email && workflow.GetRelationships(email) is { } restored)
        {
            OpenPerson(restored.Person, navigation: false);
            PersonNotes.RefreshExternalWorkspace();
            TeamNotes.RefreshExternalWorkspace();
            if (destination.SelectedResult is { } result) ShowSearchContext(result);
        }
        ShowStatus();
        FrameworkElement? surface = destination.LastValidView?.Source switch
        {
            SearchSource.PersonNote => PersonNotes.NoteReading,
            SearchSource.OwnedTeamNote => TeamNotes.NoteReading,
            _ => null
        };
        if (surface is not null)
            Dispatcher.BeginInvoke(() =>
            {
                if (selectedEmail == destination.SelectedEmail &&
                    workflow.PeopleNavigation.LastValidView == destination.LastValidView &&
                    !workflow.IsImportOpen && SettingsPanel.Visibility != Visibility.Visible)
                    surface.BringIntoView(new Rect(0, 0, surface.ActualWidth, Math.Min(40, surface.ActualHeight)));
            }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private async void PreviewImport(object sender, RoutedEventArgs e)
    {
        if (!TryLeaveLocalEdits(forImport: true)) return;
        ClearTransientNotice(OperationalNoticeCategory.BlockedAction);
        preview = null;
        ApplyButton.IsEnabled = false;
        ShowImportPreviewValidating();
        try
        {
            var path = ImportPath.Text;
            var result = await RunWorkflowCoreAsync(() => workflow.PreviewImportFile(path), "Validating Import preview…",
                WorkflowSpinnerKind.ValidatingImportPreview, isImport: true,
                beforeCompletionRefresh: previewResult =>
                {
                    if (previewResult.IsFileReadError && workflow.OperationError is { } readError)
                        handledInlineImportReadError = (workflow.OperationErrorGeneration, readError);
                });
            ClearImportPreviewStatus();
            if (result.CanApply && (!workflow.IsWorkspaceCurrent || !CanEditCurrentWorkspace ||
                !workflow.CanEnterImport || workflow.PendingImportPreviewId != result.Id))
            {
                InvalidateStaleImportPreview(GetStaleImportPreviewMessage());
            }
            else
            {
                ShowImportReview(result);
                preview = result.CanApply ? result.Id : null;
                ApplyButton.IsEnabled = result.CanApply;
            }
            ShowStatus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowImportReadError("Import file could not be read: " + ex.Message);
            ShowOperationalNotice();
        }
        finally
        {
            ClearImportPreviewStatus();
        }
    }
    private async void ApplyImport(object sender, RoutedEventArgs e)
    {
        if (!TryLeaveLocalEdits(forImport: true)) return;
        ClearTransientNotice(OperationalNoticeCategory.BlockedAction);
        var id = preview;
        preview = null;
        ApplyButton.IsEnabled = false;
        if (id is { } previewId) await RunWorkflowAsync(() => workflow.ApplyImport(previewId), "Applying reviewed Import…", isImport: true);
        var prepared = RefreshPeople();
        PresentPreparedContext(prepared);
        ShowStatus();
    }
    private void SelectPerson(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (loading || changingTreePresentation || PeopleList.IsCollapsingItem || e.NewValue is not ReportingNode node) return;
        // Realizing the tree can echo a Person already accepted by search.
        if (string.Equals(selectedEmail, node.Person.Email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(workflow.PeopleNavigation.SelectedEmail, node.Person.Email, StringComparison.OrdinalIgnoreCase))
            return;
        var overlay = workflow.PeopleNavigation.OverlayOpen;
        RememberPeopleBrowsing();
        if (!OpenPerson(node.Person)) RestorePersonSelection();
        else
        {
            if (!wideWorkspace) SchedulePeopleReveal(node.Person.Email, PeopleRevealFocus.Preserve);
            if (overlay) FocusPersonAfterOverlay();
        }
    }
    private void RestorePersonSelection()
    {
        loading = true;
        try
        {
            var parents = new Stack<ItemsControl>();
            parents.Push(PeopleList);
            while (parents.TryPop(out var parent))
                foreach (var item in parent.Items)
                    if (parent.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem container)
                    {
                        if (container.DataContext is ReportingNode node &&
                            string.Equals(node.Person.Email, selectedEmail, StringComparison.OrdinalIgnoreCase))
                        {
                            // Keep the invoking automation peer alive while rejecting navigation.
                            container.IsSelected = true;
                            return;
                        }
                        container.IsSelected = false;
                        parents.Push(container);
                    }
        }
        finally { loading = false; }
    }
    private bool OpenPerson(PersonProfile person, bool navigation = true, double? preservedScrollOffset = null)
    {
        if ((workPending || !string.Equals(selectedEmail, person.Email, StringComparison.OrdinalIgnoreCase)) &&
            !TryLeaveLocalEdits(browsing: true))
            return false;
        if (navigation && !workflow.NavigatePerson(person.Email))
        {
            CancelPendingPeopleReveal();
            ShowNavigationBlocked(workflow.Status);
            return false;
        }
        var currentPerson = workflow.GetRelationships(person.Email)?.Person ?? person;
        var changedPerson = !string.Equals(selectedEmail, currentPerson.Email, StringComparison.OrdinalIgnoreCase);
        var structuralMove = UpdateSelectedPersonStructuralPosition(currentPerson, changedPerson);
        if (navigation || structuralMove) CancelOutstandingTreeExpansion();
        if (changedPerson)
        {
            CancelPendingPeopleReveal();
            HistoryAccess.IsExpanded = false;
            PersonScroll.ScrollToTop();
        }
        selectedEmail = currentPerson.Email;
        if (navigation) ClearSearchContext();
        LoadPersonEditors(currentPerson);
        ShowPerson(currentPerson);
        PersonNotes.OpenPerson(currentPerson.Email);
        TeamNotes.OpenPerson(currentPerson.Email);
        if (navigation || changedPerson || structuralMove) ExpandPersonPath(currentPerson.Email);
        if (structuralMove)
            SchedulePeopleReveal(currentPerson.Email, PeopleRevealFocus.Preserve,
                preservedScrollOffset: preservedScrollOffset);
        UpdateStartView();
        RefreshSearchAndFavorites();
        RefreshArchivedPeople();
        UpdatePeopleNavigation();
        if (navigation)
        {
            ClearTransientNotice(OperationalNoticeCategory.NavigationOrTarget);
            ShowOperationalNotice();
        }
        return true;
    }
    private bool RefreshPeople()
    {
        var presentContext = false;
        var offsetBeforeRefresh = CanRevealPeopleNow ? FindScrollViewer(PeopleList)?.VerticalOffset : null;
        loading = true;
        var roots = workflow.ReportingRoots;
        var reportingChanged = !ReferenceEquals(PeopleList.ItemsSource, roots);
        if (reportingChanged) PeopleList.ItemsSource = roots;
        RefreshArchivedPeople();
        loading = false;
        if (workflow.IsWorkspaceCurrent && workflow.PeopleNavigation.SelectedEmail is { } prepared &&
            !string.Equals(prepared, selectedEmail, StringComparison.OrdinalIgnoreCase) &&
            workflow.GetRelationships(prepared) is { } preparedContext)
        {
            if (OpenPerson(preparedContext.Person, navigation: false))
            {
                // Opening owns focus even when the restored row is realized later.
                SchedulePeopleReveal(prepared, openingViewPending
                    ? PeopleRevealFocus.Preserve
                    : PeopleRevealFocus.FocusRevealedRow);
                presentContext = true;
            }
        }
        else if (selectedEmail is not null && workflow.GetRelationships(selectedEmail) is { } context)
            OpenPerson(context.Person, navigation: false,
                preservedScrollOffset: reportingChanged ? offsetBeforeRefresh : null);
        else if (selectedEmail is not null && workflow.CanSafelyClose && !HasPreferredNameDraft)
        {
            selectedEmail = null;
            ResetSelectedPersonStructuralPosition();
            CancelPendingPeopleReveal();
            ClearSearchContext();
            FavoriteButton.IsEnabled = false;
            FavoriteStatus.Text = "Person unavailable.";
            ClearPersonEditors();
            ClearPersonArchival();
            RefreshArchivedPeople();
            ProfileHeading.Text = "Selected Person unavailable in the current Workspace.";
            ShowPersonCategory(null);
            ShowReportingSummary(null);
            DirectoryName.Text = Email.Text = "";
            Manager.IsEnabled = false;
            Manager.Content = "Person unavailable";
            ReportsList.ItemsSource = null;
            Photo.Show(null);
            Photo.CanEdit = false;
            PersonNotes.OpenPerson(null);
            TeamNotes.OpenPerson(null);
            ShowProfileTimeline(null);
        }
        UpdatePreferredNameActions();
        if (pendingPeopleReveal is not null) RevealSelectedPerson();
        else if (reportingChanged && offsetBeforeRefresh is { } preservedOffset)
            PreserveReportingScrollOffset(preservedOffset);
        if (reportingChanged) QueueTreeSizing();
        return presentContext;
    }
    private void ShowPerson(PersonProfile person)
    {
        var context = workflow.GetRelationships(person.Email)!;
        person = context.Person;
        ProfileHeading.Text = person.Heading;
        ShowPersonCategory(context.Category);
        ShowReportingSummary(context.ReportingSummary);
        DirectoryName.Text = person.DirectoryName ?? "—";
        Email.Text = person.Email;
        ShowFavorite(person);
        ShowPersonArchival(person);
        Photo.Show(workflow.GetPhoto(person.Email), person);
        Photo.ToolTip = person.PhotoPath is { } path ? $"Local photo: {path}" : "No local photo";
        UpdateProfileMode();
        Manager.Content = (person.Archived ? "Last stored: " : "") +
            (context.Manager is { } manager ? manager.Heading + (manager.Archived ? " — Archived" : "") : "—");
        Manager.ToolTip = context.Manager is { } known
            ? $"{Manager.Content} ({known.Email})"
            : "No stored Manager relationship.";
        Manager.Tag = context.Manager?.Email;
        Manager.IsEnabled = context.Manager is not null;
        ReportsList.ItemsSource = context.ImportedReports;
        ReportCount.Text = $"Imported reports: {context.ImportedReports.Count} (selected population, not a full-company count)";
        ShowProfileTimeline(person.Email);
    }
    private void ShowPersonCategory(PersonCategory? category)
    {
        var show = category is { IsDefault: false };
        PersonCategoryLabel.Text = show ? category!.DisplayName : "";
        System.Windows.Automation.AutomationProperties.SetName(PersonCategoryLabel,
            show ? $"Person category: {category!.DisplayName}" : "");
        PersonCategoryLabel.Focusable = show;
        System.Windows.Input.KeyboardNavigation.SetIsTabStop(PersonCategoryLabel, show);
        PersonCategoryLabel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PersonCategoryBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        // Detaching the collapsed pill also omits its raw UIA peer and guarantees zero header reservation.
        if (!show) ProfileHeadingRow.Children.Remove(PersonCategoryBadge);
        else if (!ProfileHeadingRow.Children.Contains(PersonCategoryBadge))
            ProfileHeadingRow.Children.Insert(1, PersonCategoryBadge);
    }
    private void ShowReportingSummary(ReportingSummary? summary)
    {
        if (summary is null) ReportingStructureValue.Text = "";
        else
        {
            var categories = summary.Categories.Where(count => count.Count > 0).ToArray();
            var values = categories.Select(count =>
                $"{count.Count} {(count.Count == 1 ? count.Category.DisplayName : count.Category.PluralDisplayName).ToLowerInvariant()}");
            ReportingStructureValue.Text = string.Join(", ", categories.Length > 1
                ? new[] { $"{summary.Total} total" }.Concat(values) : values);
        }
        ReportingStructureSlot.Visibility = summary is null ? Visibility.Collapsed : Visibility.Visible;
        // WrapPanel's fixed ItemWidth reserves space even for a collapsed child.
        if (summary is null) FactsGrid.Children.Remove(ReportingStructureSlot);
        else if (!FactsGrid.Children.Contains(ReportingStructureSlot)) FactsGrid.Children.Insert(1, ReportingStructureSlot);
    }
    private void NavigateManager(object sender, RoutedEventArgs e)
    {
        if (Manager.Tag is string email) NavigateIndirectPerson(email);
    }
    private void NavigateReport(object sender, SelectionChangedEventArgs e)
    {
        if (loading || ReportsList.SelectedItem is not PersonProfile report) return;
        if (!NavigateIndirectPerson(report.Email))
        {
            var wasLoading = loading;
            loading = true;
            ReportsList.SelectedItem = null;
            loading = wasLoading;
        }
    }
    private bool NavigateTo(string email, bool searchNavigation = false)
    {
        var context = workflow.GetRelationships(email);
        if (context is null)
        {
            if (!searchNavigation && !workflow.NavigatePerson(email))
                ShowNavigationBlocked(workflow.Status);
            return false;
        }
        var samePerson = string.Equals(selectedEmail, context.Person.Email, StringComparison.OrdinalIgnoreCase);
        if (!OpenPerson(context.Person, navigation: !searchNavigation))
        {
            RefreshPeople();
            return false;
        }
        if (searchNavigation)
        {
            CancelOutstandingTreeExpansion();
            if (samePerson) ExpandPersonPath(email);
            ClearTransientNotice(OperationalNoticeCategory.NavigationOrTarget);
        }
        RefreshPeople();
        RestoreRealizedTreeState(PeopleList);
        return true;
    }
    private void ExpandPersonPath(string email)
    {
        var previousExpansionCount = expandedPeople.Count;
        expandedPeople.UnionWith(workflow.PeopleNavigation.ExpandedPeople);
        var context = workflow.GetRelationships(email);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (context is not null && visited.Add(context.Person.Email))
        {
            if (context.ImportedReports.Count > 0) expandedPeople.Add(context.Person.Email);
            context = context.Manager is { } manager ? workflow.GetRelationships(manager.Email) : null;
        }
        RestoreRealizedTreeState(PeopleList);
        RememberPeopleBrowsing();
        if (expandedPeople.Count != previousExpansionCount) QueueTreeSizing();
    }
    private void RestoreRealizedTreeState(ItemsControl parent)
    {
        var parents = new Stack<ItemsControl>();
        parents.Push(parent);
        while (parents.TryPop(out var current))
            foreach (var item in current.Items)
                if (current.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem container)
                {
                    RestoreTreeItem(container, null!);
                    parents.Push(container);
                }
    }
    private void RestoreTreeItem(object sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem item && item.IsDescendantOf(PeopleList))
            RestoreTreeItem(item, restoreSelection: true);
    }
    private void RestoreTreeItem(TreeViewItem item, bool restoreSelection)
    {
        if (item.DataContext is not ReportingNode node) return;
        var expanded = expandedPeople.Contains(node.Person.Email);
        // WPF reapplies saved values, or discards uncached local values, during preparation.
        if (ItemsControl.ItemsControlFromItemContainer(item) is IContainItemStorage storage)
            storage.StoreItemValue(node, TreeViewItem.IsExpandedProperty, expanded);
        if (!treeRestorers.TryGetValue(item, out _))
        {
            treeRestorers.Add(item, new object());
            item.DataContextChanged += (_, changed) =>
            {
                if (changed.OldValue is ReportingNode previous) ForgetReportingItem(item, previous.Person.Email);
                RestoreTreeItem(item, null!);
            };
            item.Unloaded += (_, _) =>
            {
                if (item.DataContext is ReportingNode previous) ForgetReportingItem(item, previous.Person.Email);
            };
        }
        reportingRows[node.Person.Email] = new(item);
        var wasLoading = loading;
        loading = true;
        try
        {
            item.IsExpanded = expanded;
            if (restoreSelection)
                item.IsSelected = string.Equals(node.Person.Email, selectedEmail, StringComparison.OrdinalIgnoreCase);
        }
        finally { loading = wasLoading; }
    }
    private void ForgetReportingItem(TreeViewItem item, string email)
    {
        if (reportingRows.TryGetValue(email, out var reference) &&
            reference.TryGetTarget(out var current) && ReferenceEquals(current, item))
            reportingRows.Remove(email);
    }
    private void ExpandPerson(object sender, RoutedEventArgs e)
    {
        if (!loading && ReferenceEquals(sender, e.OriginalSource) &&
            e.OriginalSource is TreeViewItem { DataContext: ReportingNode node } item &&
            item.IsDescendantOf(PeopleList))
        {
            CancelOutstandingTreeExpansion();
            expandedPeople.Add(node.Person.Email);
            RestoreRealizedTreeState(item);
            RememberPeopleBrowsing();
            QueueTreeSizing();
        }
    }
    private void CollapsePerson(object sender, RoutedEventArgs e)
    {
        if (!loading && ReferenceEquals(sender, e.OriginalSource) &&
            e.OriginalSource is TreeViewItem { DataContext: ReportingNode node } item &&
            item.IsDescendantOf(PeopleList))
        {
            CancelOutstandingTreeExpansion();
            expandedPeople.Remove(node.Person.Email);
            CancelPendingPeopleReveal();
            var wasLoading = loading;
            loading = true;
            try
            {
                item.IsSelected = string.Equals(node.Person.Email, selectedEmail, StringComparison.OrdinalIgnoreCase);
            }
            finally { loading = wasLoading; }
            RememberPeopleBrowsing();
            QueueTreeSizing();
        }
    }
    private void EditPersonPhoto(string? localPath)
    {
        if (workPending || selectedEmail is null || workflow.ProfileEdit is null) return;
        workflow.StageProfilePhoto(localPath);
        MarkDraftPending();
        ApplyButton.IsEnabled = false;
        preview = null;
        ShowStatus();
    }
    private void RefreshNoteControlsForLocalSave()
    {
        syncingNoteControls = true;
        try
        {
            lastNoteControlLocalSavePhase = workflow.LocalSave.Phase;
            PersonNotes.RefreshExternalWorkspace();
            TeamNotes.RefreshExternalWorkspace();
        }
        finally { syncingNoteControls = false; }
    }

    private void SyncNoteControlsForLocalSaveTransition(LocalSaveStatus? observed = null)
    {
        if (syncingNoteControls) return;
        var localSave = observed ?? workflow.LocalSave;
        var phase = localSave.Phase;
        var previous = lastNoteControlLocalSavePhase;
        if (phase == previous) return;
        lastNoteControlLocalSavePhase = phase;
        var previousRequiredRefresh = previous is LocalSavePhase.Stalled or LocalSavePhase.Failed or
            LocalSavePhase.Indeterminate or LocalSavePhase.Recovered;
        if (localSave.EditsPaused || phase == LocalSavePhase.Recovered || previousRequiredRefresh)
            RefreshNoteControlsForLocalSave();
    }

    private void RefreshExternalWorkspace()
    {
        queryDirty = true;
        var prepared = workflow.IsWorkspaceCurrent && RefreshPeople();
        SyncImportPreviewState();
        UpdateProfileMode();
        RefreshNoteControlsForLocalSave();
        PresentPreparedContext(prepared);
        ShowStatus();
    }

    private void PresentPreparedContext(bool prepared)
    {
        if (!prepared) return;
        if (selectedMatch is { Source: SearchSource.InheritedTeamNote or SearchSource.HistoricalTeamNote } result)
            ShowSearchContext(result, deferUntilBrowsing: true);
    }

    private void ShowStatus()
    {
        SyncNoteControlsForLocalSaveTransition();
        ShowWorkspaceStartup();
        var path = workflow.Compatibility.WorkspacePath;
        System.Windows.Automation.AutomationProperties.SetHelpText(WorkspaceChrome, path ?? "");
        WorkspacePath.Text = path ?? "No Workspace open";
        WorkspacePathLabel.Text = workflow.IsWorkspaceCurrent || path is null
            ? "Current Workspace folder" : "Workspace folder (unavailable)";
        System.Windows.Automation.AutomationProperties.SetName(WorkspacePath, WorkspacePath.Text);
        UpdateMainViews();
        RefreshSearchAndFavorites();
        if (transientActionNotice is { } retained && retained.Message == retainedWritingNavigationFeedback &&
            workflow.LocalSaveError is null)
        {
            transientActionNotice = null;
            retainedWritingNavigationFeedback = null;
        }
        StatusText.Text = workflow.Status;
        System.Windows.Automation.AutomationProperties.SetItemStatus(OperationalNotice,
            $"Local save: {workflow.LocalSave.Phase}; outcome: {workflow.LocalSave.Outcome}");
        if (workflow.LocalSave.EditsPaused) WorkflowActivity.Text = workflow.LocalSave.Message;
        else if (!workPending && !openingViewPending)
            WorkflowActivity.Text = HasPreferredNameDraft || HasUnsavedRelationship || !workflow.CanSafelyClose
                ? "Pending local edits — not yet saved" : "Ready";
        ShowSynchronizationStatus();
        SettingsGuidance.Text = workflow.Compatibility.Guidance;
        WorkspaceFreshness.Text = workflow.IsWorkspaceCurrent
            ? "Current validated local Workspace."
            : workflow.Compatibility.State == WorkspaceCompatibilityState.NotOpened || startupRestorePath is not null
                ? "No Workspace is open. Choose a folder or retry the previous Workspace."
                : "STALE / unavailable — displayed information is the last valid local state, not current data.";
        var hasFailedProfileOrQuickAction = HasUnsavedRelationship ||
            workflow.ProfileEdit is not null && selectedEmail is not null &&
            (workflow.HasFailedProfileEdit(selectedEmail) || failedProfileEdits.Contains(selectedEmail));
        RetryProfileButton.Visibility = DiscardProfileButton.Visibility =
            hasFailedProfileOrQuickAction ? Visibility.Visible : Visibility.Collapsed;
        RetryProfileButton.IsEnabled = DiscardProfileButton.IsEnabled =
            !workPending && hasFailedProfileOrQuickAction;
        DiscardImportButton.Visibility = workflow.HasFailedImport ? Visibility.Visible : Visibility.Collapsed;
        DiscardImportButton.IsEnabled = !workPending && workflow.HasFailedImport;
        UpdateProfileMode();
        if (!CanEditCurrentWorkspace)
        {
            PersonMoreMenu.IsEnabled = ManagerEditor.IsEnabled = false;
            AttributeEditors.IsEnabled = false;
            PreferredNameContext.IsEnabled = false;
            Photo.CanEdit = false;
            FavoriteButton.IsEnabled = false;
        }
        ShowOperationalNotice();
    }

    internal void ShowViewPreferenceStatus()
    {
        ShowWorkspaceStartup();
        ShowOperationalNotice();
    }

    private void UpdateMainViews()
    {
        WorkspaceChrome.Visibility = ExplorerChrome.Visibility = openingViewPending ? Visibility.Collapsed : Visibility.Visible;
        var settingsOpen = SettingsPanel.Visibility == Visibility.Visible;
        ImportPanel.Visibility = !settingsOpen && workflow.IsImportOpen ? Visibility.Visible : Visibility.Collapsed;
        ExplorerPanel.Visibility = !settingsOpen && !workflow.IsImportOpen ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceSurface.Visibility = ExplorerPanel.Visibility;
        UpdateStartView();
        UpdatePeopleNavigation();
    }

    private void UpdateStartView()
    {
        var selected = selectedEmail is not null;
        WorkspaceStartPanel.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        PersonIdentity.Visibility = PersonBody.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceStartGuidance.Text = workflow.IsWorkspaceCurrent
            ? "Search local information, open Favorites or browse People to choose a Person. No replacement writing has been opened."
            : "Open Settings to choose a Workspace, or use the recovery actions above. No Person or note has been restored.";
    }

    private void FindPersonFromStart(object sender, RoutedEventArgs e)
    {
        if (!wideWorkspace) workflow.ShowPeopleOverlay(true);
        UpdatePeopleNavigation();
        SearchQuery.Focus();
    }

    private bool TryLeaveLocalEdits(bool browsing = false, bool forImport = false)
    {
        if (browsing) return true;
        if (workPending)
        {
            ShowNavigationBlocked("Navigation blocked: local work is in progress. Please wait for it to finish.",
                category: OperationalNoticeCategory.BlockedAction);
            return false;
        }
        if (workflow.ProfileEdit is { IsDirty: true } && !DecideProfileLeave()) return false;
        if (workflow.LocalSaveError is { } independentError && !(forImport && workflow.CanEnterImport))
        {
            ShowNavigationBlocked("Navigation blocked: " + independentError +
                " Retry or discard the independent unsaved writing before leaving.", retainedFailure: true);
            return false;
        }
        if (!HasPreferredNameDraft && !HasUnsavedRelationship)
        {
            if (!DecideProfileLeave()) return false;
            return true;
        }
        ShowNavigationBlocked(workflow.LocalSaveError is null
            ? "Navigation blocked: choose Save or Cancel for the Preferred name, or resolve pending quick changes before leaving."
            : "Navigation blocked: profile edits were NOT saved. Retry or discard unsaved profile edits before leaving.");
        return false;
    }

    private void ShowNavigationBlocked(string message, bool retainedFailure = false,
        OperationalNoticeCategory category = OperationalNoticeCategory.NavigationOrTarget)
    {
        retainedWritingNavigationFeedback = retainedFailure ? message : null;
        ShowActionNotice(message, category);
    }
}
