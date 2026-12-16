using System.ComponentModel;

namespace OrgExplorer.Workflow;

public sealed record RetainedPersonTextDraft(PersonProfile Basis, PersonTextField Field, string? Value, string? Error = null)
{
    internal bool Submitted { get; init; }
}

public sealed partial class WorkspaceViewModel : IApplicationWorkflow, INotifyPropertyChanged
{
    private readonly IApplicationWorkflow workflow;
    private readonly WorkspaceSettings? settings;
    private string? navigationErrorField;
    private long navigationErrorGeneration;
    private string? navigationError
    {
        get => navigationErrorField;
        set
        {
            navigationErrorField = value;
            navigationErrorGeneration = value is null ? 0 : ApplicationWorkflow.NextOperationErrorGeneration();
        }
    }
    private readonly object personTextDraftGate = new();
    private readonly Dictionary<(string Email, PersonTextField Field), RetainedPersonTextDraft> personTextDrafts = [];
    private readonly Dictionary<(string Email, PersonTextField Field), int> personTextSaveRequests = [];
    private bool HasLocalPersonTextDrafts { get { lock (personTextDraftGate) return personTextDrafts.Count != 0; } }
    public bool HasUnsubmittedPersonTextDrafts { get { lock (personTextDraftGate) return personTextDrafts.Values.Any(draft => draft.Error is null && !draft.Submitted); } }
    public bool HasFailedPersonTextDrafts { get { lock (personTextDraftGate) return personTextDrafts.Values.Any(draft => draft.Error is not null); } }
    private TaskCompletionSource stateSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void SignalStateChanged() =>
        Interlocked.Exchange(ref stateSignal, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    private Task CaptureStateSignal() => Volatile.Read(ref stateSignal).Task;

    public WorkspaceViewModel(IApplicationWorkflow workflow, WorkspaceSettings? settings = null, TimeProvider? timeProvider = null,
        TimeProvider? synchronizationTimeProvider = null, TimeProvider? openingTimeProvider = null,
        TimeProvider? noteAutosaveTimeProvider = null)
    {
        this.workflow = workflow;
        this.settings = settings;
        openingClock = openingTimeProvider ?? TimeProvider.System;
        synchronizationClock = synchronizationTimeProvider ?? timeProvider ?? TimeProvider.System;
        noteAutosaveClock = noteAutosaveTimeProvider ?? timeProvider ?? TimeProvider.System;
        exitClock = timeProvider ?? TimeProvider.System;
        localSaveRequests = new(timeProvider ?? TimeProvider.System, OnLocalSaveRequestsChanged);
        workflow.WorkspaceChanged += ForwardWorkspaceChange;
        workflow.WorkspaceOpeningChanged += ForwardOpeningChange;
        UpdateSynchronizationSchedule();
    }
    public event EventHandler? WorkspaceChanged;
    public bool IsWorkspaceCurrent => workflow.IsWorkspaceCurrent;
    public WorkspaceCompatibility Compatibility => workflow.Compatibility;
    public bool CanSafelyClose => !LocalSave.EditsPaused && localSaveRequests.Status.OutstandingRequests == 0 &&
        !HasLocalNoteDrafts && !HasLocalPersonTextDrafts && workflow.CanSafelyClose;
    public bool CanNavigatePeople => workflow.CanNavigatePeople;
    public bool CanEnterImport => !LocalSave.HasUnresolvedOutcome && !HasLocalNoteDrafts &&
        !HasLocalPersonTextDrafts && workflow.CanEnterImport;
    public bool HasFailedImport => workflow.HasFailedImport;
    public Guid? PendingImportPreviewId => workflow.PendingImportPreviewId;
    public bool LastWorkspaceOpenWasRejected { get; private set; }
    public bool RestartWhenSafe(Action<string?> restart) => Observe(() =>
    {
        if (CanSafelyClose) return workflow.RestartWhenSafe(restart);
        navigationError = "Restart blocked: private edits are not confirmed saved locally.";
        return false;
    });
    public string? LocalSaveError => LocalSave.EditsPaused
        ? LocalSave.Message + (workflow.LocalSaveError is { } error ? "\n" + error : "") : workflow.LocalSaveError;
    public void DiscardUnsavedChanges(Guid? noteId = null) => Observe(() =>
    {
        if (!DiscardLocalNoteDrafts(noteId)) return false;
        workflow.DiscardUnsavedChanges(noteId);
        return true;
    });
    public void DiscardImportChanges() => Observe(() => { workflow.DiscardImportChanges(); return true; });
    private void ForwardWorkspaceChange(object? sender, EventArgs e)
    {
        if (e is not WorkspaceChangedEventArgs { StatusOnly: true })
        {
            Interlocked.Increment(ref peopleSearchRequest);
            NormalizeArchivedPeopleVisibility();
        }
        SignalStateChanged();
        Notify();
        WorkspaceChanged?.Invoke(this, e);
    }
    public bool RefreshWorkspace() => Observe(() =>
    {
        var refreshed = workflow.RefreshWorkspace();
        if (refreshed)
        {
            NormalizeArchivedPeopleVisibility();
            EnsurePeopleSelection();
        }
        return refreshed;
    });
    public void Dispose()
    {
        var synchronizing = StopSynchronization();
        TaskCompletionSource? cancelledAutosave;
        lock (noteDraftGate)
        {
            noteAutosaveStopped = true;
            cancelledAutosave = CancelPendingNoteAutosaveLocked();
            foreach (var draft in localNoteDrafts.Values) draft.AdoptionDeferral.Dispose();
        }
        cancelledAutosave?.TrySetResult();
        SignalStateChanged();
        localSaveRequests.Dispose();
        workflow.WorkspaceChanged -= ForwardWorkspaceChange;
        workflow.WorkspaceOpeningChanged -= ForwardOpeningChange;
        void DisposeWorkflow()
        {
            lock (noteDraftGate)
            {
                unknownSaveAdoptionDeferral?.Dispose();
                unknownSaveAdoptionDeferral = null;
            }
            workflow.Dispose();
        }
        if (synchronizing is null) DisposeWorkflow();
        else _ = synchronizing.ContinueWith(_ => DisposeWorkflow(), TaskScheduler.Default);
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<PersonProfile> People => workflow.People;
    public IReadOnlyList<SearchResult> Search(string query) => workflow.Search(query);
    public IReadOnlyList<PersonSearchResult> SearchPeople(string query) => workflow.SearchPeople(query);
    public IReadOnlyList<PersonProfile> FavoritePeople => workflow.FavoritePeople;
    public bool EditFavorite(string email, bool isFavorite) =>
        CanSubmitLocalSave() && ObserveLocalSave(() => workflow.EditFavorite(email, isFavorite), mayReloadPopulation: true);
    public bool ReorderFavorite(string email, string? beforeEmail) =>
        CanSubmitLocalSave() && ObserveLocalSave(() => workflow.ReorderFavorite(email, beforeEmail), mayReloadPopulation: true);
    public IReadOnlyList<PersonProfile> ArchivedPeople => workflow.ArchivedPeople;
    public IReadOnlyList<ReportingNode> ReportingRoots => workflow.ReportingRoots;
    public PersonRelationships? GetRelationships(string email) => workflow.GetRelationships(email);
    public ProfileTimeline? GetProfileTimeline(string email) => workflow.GetProfileTimeline(email);
    public IReadOnlyList<HistoricalTeamContext> GetHistoricalTeamContexts(string email) => workflow.GetHistoricalTeamContexts(email);
    public string Status => navigationError ?? (LocalSave.EditsPaused ? LocalSave.Message : HasLocalNoteDrafts || HasLocalPersonTextDrafts
        ? (HasLocalNoteDrafts ? "Pending private note edits - not yet saved." :
            "Pending Preferred-name drafts - not yet saved. Choose explicit Save or Cancel on the owner.") +
            (workflow.LocalSaveError is { } error ? "\n" + error : "") : workflow.Status);
    public string? OperationError => navigationError ?? workflow.OperationError;
    public long OperationErrorGeneration => navigationError is not null ? navigationErrorGeneration : workflow.OperationErrorGeneration;
    public bool IsImportOpen { get; private set; }
    public bool TryOpenImport() => Observe(() =>
    {
        if (LocalSave.HasUnresolvedOutcome)
        {
            navigationError = "Import cannot start while a local save outcome is unresolved. Person browsing remains available.";
            return false;
        }
        if (!workflow.TryLeaveProfileEdit(ProfileLeaveDecision.Stay)) return false;
        if (!CanEnterImport)
        {
            navigationError = "Import navigation blocked: local writing is pending or was NOT saved. " +
                "Retry or discard the independent changes before leaving. " + (workflow.LocalSaveError ?? workflow.Status);
            return false;
        }
        IsImportOpen = true;
        return true;
    });
    public void ShowPeople() => Observe(() =>
    {
        IsImportOpen = false;
        return true;
    });
    public bool OpenWorkspace(string path) => OpenWorkspace(path, WorkspaceOpenMode.OpenOrCreate);
    public bool OpenWorkspace(string path, WorkspaceOpenMode mode)
    {
        if (Interlocked.CompareExchange(ref openingRequest, 1, 0) != 0)
        {
            LastWorkspaceOpenWasRejected = true;
            navigationError = "Workspace opening is already in progress. Wait for the current attempt to finish.";
            PropertyChanged?.Invoke(this, new(nameof(Status)));
            return false;
        }
        try
        {
            return Observe(() =>
            {
                LastWorkspaceOpenWasRejected = false;
                if (LocalSave.HasUnresolvedOutcome || HasLocalPersonTextDrafts ||
                    !workflow.CanSafelyClose && workflow.ProfileEdit is not { IsDirty: true })
                {
                    LastWorkspaceOpenWasRejected = true;
                    navigationError = "Workspace navigation blocked: local writing is pending or was NOT saved. " +
                        "Save, retry or discard the independent draft before reopening a Workspace. " +
                        (workflow.LocalSaveError ?? workflow.Status);
                    return false;
                }
                // Invalidate ranking before I/O and again when the replacement is published.
                lock (destinationGate) destinationGeneration++;
                var opened = workflow.OpenWorkspace(path, mode);
                navigationError = null;
                LastWorkspaceOpenWasRejected = false;
                lock (destinationGate)
                {
                    if (opened || !IsWorkspaceCurrent)
                    {
                        destinationGeneration++;
                        IsImportOpen = false;
                        noteViews.Clear();
                        retainedNoteViews.Clear();
                        ongoingPreferenceError = null;
                        ResetPeopleSearch();
                        UpdatePeopleNavigation(_ => new("", false, null, null, [], 0));
                        personVisits.Clear();
                        personVisitPosition = -1;
                        LayoutPreferenceFeedback = null;
                        ViewPreferenceFeedback = null;
                        ViewRecoveryFeedback = null;
                        if (opened && IsWorkspaceCurrent)
                        {
                            ResetPeopleTreeExpansion();
                            RestoreRememberedView();
                            EnsurePeopleSelection();
                        }
                    }
                }
                return opened;
            });
        }
        finally
        {
            if (workflow.Opening is { } attempt && attempt.AttemptId == Opening?.AttemptId &&
                attempt.Outcome != WorkspaceOpeningOutcome.Opening && Opening?.Outcome == WorkspaceOpeningOutcome.Opening)
                AcceptOpening(attempt);
            Volatile.Write(ref openingRequest, 0);
        }
    }
    public ImportPreview PreviewImport(string json) => Observe(() => workflow.PreviewImport(json));
    public ImportPreview PreviewImportFile(string path) => Observe(() => workflow.PreviewImportFile(path));
    public bool ApplyImport(Guid previewId) => Observe(() =>
    {
        var applied = workflow.ApplyImport(previewId);
        if (applied)
        {
            NormalizeArchivedPeopleVisibility();
            EnsurePeopleSelection();
        }
        return applied;
    });
    public bool EditPreferredName(string email, string? preferredName) => CanSubmitLocalSave() && ObserveLocalSave(() => workflow.EditPreferredName(email, preferredName));
    public bool EditPersonArchived(string email, bool archived, bool confirmed = true,
        ProfileLeaveDecision profileDecision = ProfileLeaveDecision.Stay) =>
        CanSubmitLocalSave() && ObserveLocalSave(
            () => workflow.EditPersonArchived(email, archived, confirmed, profileDecision),
            mayReloadPopulation: true);
    public bool EditPersonManager(string email, string? managerEmail) => CanSubmitLocalSave() && ObserveLocalSave(() => workflow.EditPersonManager(email, managerEmail));
    public PersonPhoto? GetPhoto(string email) => workflow.GetPhoto(email);
    public bool EditPhoto(string email, string? localPath) => CanSubmitLocalSave() && ObserveLocalSave(() => workflow.EditPhoto(email, localPath));
    public bool EditPersonText(string email, PersonTextField field, string? value) => CanSubmitLocalSave() && ObserveLocalSave(() => workflow.EditPersonText(email, field, value));
    public void RetainPersonTextDraft(PersonProfile basis, PersonTextField field, string? value) =>
        RetainPersonTextDraftCore(basis, field, value, submitted: false);
    public void RetainPersonTextSubmission(PersonProfile basis, PersonTextField field, string? value) =>
        RetainPersonTextDraftCore(basis, field, value, submitted: true);

    private void RetainPersonTextDraftCore(PersonProfile basis, PersonTextField field, string? value, bool submitted)
    {
        if (!AllowLocalDraftEdit()) return;
        if (field != PersonTextField.PreferredName)
            throw new ArgumentException("Ordinary fields belong to the complete profile draft.", nameof(field));
        lock (personTextDraftGate)
        {
            var key = (basis.Email.ToLowerInvariant(), field);
            var error = personTextDrafts.GetValueOrDefault(key)?.Error;
            if (!submitted && value == basis.PreferredName && error is null && localSaveRequests.Status.OutstandingRequests == 0 &&
                !personTextSaveRequests.ContainsKey(key) &&
                workflow.GetRelationships(basis.Email)?.Person is { } current && current.PreferredName == basis.PreferredName)
                personTextDrafts.Remove(key);
            else personTextDrafts[key] = new(basis, field, value, error) { Submitted = submitted };
            workflow.RetainPersonTextDraft(basis, field, value);
        }
        Notify();
    }

    public RetainedPersonTextDraft? GetPersonTextDraft(string email, PersonTextField field)
    {
        lock (personTextDraftGate) return personTextDrafts.GetValueOrDefault((email.ToLowerInvariant(), field));
    }

    public PersonProfile? SavePersonTextDraft(PersonProfile basis, PersonTextField field, string? value) => ObserveLocalSave(() =>
    {
        if (!CanSubmitLocalSave()) return null;
        var key = (basis.Email.ToLowerInvariant(), field);
        lock (personTextDraftGate)
        {
            personTextSaveRequests[key] = personTextSaveRequests.GetValueOrDefault(key) + 1;
            if (field == PersonTextField.PreferredName)
                personTextDrafts.TryAdd(key, new(basis, field, value) { Submitted = true });
        }
        try
        {
            var accepted = workflow.SavePersonTextDraft(basis, field, value);
            lock (personTextDraftGate)
            {
                if (personTextDrafts.TryGetValue(key, out var latest))
                {
                    if (accepted is not null && latest.Value == value && personTextSaveRequests[key] == 1)
                        personTextDrafts.Remove(key);
                    else
                    {
                        personTextDrafts[key] = latest with
                        {
                            Basis = accepted ?? latest.Basis,
                            Error = accepted is null ? workflow.LocalSaveError ?? workflow.Status : null,
                            Submitted = accepted is null && latest.Submitted
                        };
                        if (accepted is not null) workflow.RetainPersonTextDraft(accepted, field, latest.Value);
                    }
                }
            }
            return accepted;
        }
        finally
        {
            lock (personTextDraftGate)
                if (--personTextSaveRequests[key] == 0) personTextSaveRequests.Remove(key);
        }
    }, mayReloadPopulation: true);
    public void DiscardPersonTextDraft(PersonProfile basis, PersonTextField field) =>
        Observe(() =>
        {
            lock (personTextDraftGate) personTextDrafts.Remove((basis.Email.ToLowerInvariant(), field));
            workflow.DiscardPersonTextDraft(basis, field);
            return true;
        });
    public bool OpenLinkedInProfile(string email) => Observe(() => workflow.OpenLinkedInProfile(email));

    private T Observe<T>(Func<T> operation)
    {
        // Observed work can publish a new graph; never hold the destination gate across its I/O.
        lock (destinationGate)
        {
            reportingChangeGeneration++;
            reportingChanges++;
        }
        try
        {
            navigationError = null;
            var result = operation();
            Notify();
            return result;
        }
        finally
        {
            lock (destinationGate)
            {
                reportingChangeGeneration++;
                reportingChanges--;
            }
        }
    }

    private void NormalizeArchivedPeopleVisibility()
    {
        Interlocked.MemoryBarrier();
        UpdatePeopleNavigation(current =>
            current.ArchivedPeopleVisible && workflow.ArchivedPeople.Count == 0
                ? current with { ArchivedPeopleVisible = false }
                : current);
    }

    private void Notify()
    {
        if (noteAutosaveStopped) return;
        SignalStateChanged();
        lock (personTextDraftGate)
        {
            if (personTextDrafts.Count != 0 && personTextSaveRequests.Count == 0 &&
                localSaveRequests.Status.OutstandingRequests == 0 && !LocalSave.EditsPaused)
                foreach (var (key, draft) in personTextDrafts.ToArray())
                    if (!draft.Submitted && draft.Error is null && draft.Value == draft.Basis.PreferredName &&
                        workflow.GetRelationships(draft.Basis.Email)?.Person is { } current &&
                        current.PreferredName == draft.Basis.PreferredName)
                    {
                        workflow.RetainPersonTextDraft(draft.Basis, draft.Field, draft.Value);
                        personTextDrafts.Remove(key);
                    }
        }
        UpdateSynchronizationSchedule();
        PropertyChanged?.Invoke(this, new(nameof(LocalSave)));
        PropertyChanged?.Invoke(this, new(nameof(CanEditLocalWorkspace)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(People)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArchivedPeople)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FavoritePeople)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReportingRoots)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OperationError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsWorkspaceCurrent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Compatibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSafelyClose)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanNavigatePeople)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanEnterImport)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasFailedImport)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PendingImportPreviewId)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastWorkspaceOpenWasRejected)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalSaveError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Synchronization)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsConfiguringSynchronization)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSynchronizing)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SynchronizationTrigger)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExitStatus)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProfileEdit)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsImportOpen)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PersonNotesView)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TeamNotesView)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PeopleNavigation)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanNavigateBack)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanNavigateForward)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PaneProportions)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LayoutPreferenceFeedback)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ViewPreferenceFeedback)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ViewRecoveryFeedback)));
    }
}
