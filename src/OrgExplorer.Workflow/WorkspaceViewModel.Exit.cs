namespace OrgExplorer.Workflow;

public sealed record WorkspaceExitStatus(bool HasUnsavedChanges, bool HasUnpublishedChanges,
    bool IsSynchronizing, bool HasConflict, string? Error, bool IsConfiguringSynchronization = false)
{
    public bool CanClose => !HasUnsavedChanges && !HasUnpublishedChanges && !IsSynchronizing &&
        !IsConfiguringSynchronization && !HasConflict && Error is null;
    public string Message => string.Join("\n", new[]
    {
        HasUnsavedChanges ? "Local edits are NOT confirmed saved and may be lost if you exit. Explicit profile and Preferred-name drafts require their own Save or Cancel." : null,
        HasUnpublishedChanges ? "Locally committed work remains on this computer, but the latest version is not published and may be missing elsewhere." : null,
        HasConflict ? "Divergent Workspace versions are retained. The conflict is unresolved; exiting does not choose or delete a version." : null,
        IsConfiguringSynchronization ? "Synchronization folder configuration is in progress. Browsing remains available." : null,
        IsSynchronizing && !IsConfiguringSynchronization ? "Publication / incoming checks are in progress. Browsing remains available." : null,
        Error,
        "Normal exit waits for current local commits and the latest publication, not provider delivery elsewhere. Exit anyway stops now; Cancel keeps the app and retained drafts open."
    }.Where(text => !string.IsNullOrEmpty(text)));
}

public sealed partial class WorkspaceViewModel
{
    private readonly TimeProvider exitClock;

    public WorkspaceExitStatus ExitStatus
    {
        get
        {
            var state = Synchronization;
            var unavailable = state.Supported && !IsWorkspaceCurrent;
            var unsaved = !CanSafelyClose || unavailable;
            var configured = state.Supported && state.Folder is not null;
            var unpublished = configured && state.HasUnpublishedChanges;
            var syncError = configured || state.Diverged ? state.Error : null;
            var error = string.Join("\n", new[] { LocalSaveError, syncError, unavailable ? Compatibility.Guidance : null }
                .Where(text => !string.IsNullOrEmpty(text)).Distinct());
            return new(unsaved, unpublished, IsSynchronizing, state.Diverged,
                error.Length == 0 ? null : error, IsConfiguringSynchronization);
        }
    }

    // Return the cancellation promise itself; an async wrapper would need a worker to acknowledge Cancel.
    public Task PrepareForExitAsync(CancellationToken cancellationToken) =>
        PrepareForExitWithSuppressionAsync(cancellationToken).WaitAsync(cancellationToken);

    private async Task PrepareForExitWithSuppressionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var periodicSuppression = SuppressPeriodicSynchronization();
        using var cancellation = cancellationToken.Register(static state => ((IDisposable)state!).Dispose(), periodicSuppression);
        await PrepareForExitCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PrepareForExitCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = Synchronization;
        (Guid? WorkspaceId, string? Folder, Guid? LocalRevision)? attempted = null;
        Task<bool>? publishing = null;
        if (!IsConfiguringSynchronization && state.Supported && state.Folder is not null &&
            (state.HasUnpublishedChanges || state.Error is not null))
        {
            attempted = (state.WorkspaceId, state.Folder, state.LocalRevision);
            publishing = SynchronizeAsync();
        }
        await FlushNoteDraftsAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nextState = CaptureStateSignal();
            if (GetSynchronizationConfigurationTask() is { } configuring)
            {
                await configuring.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (publishing is not null)
            {
                await publishing.WaitAsync(cancellationToken).ConfigureAwait(false);
                publishing = null;
                cancellationToken.ThrowIfCancellationRequested();
            }
            var before = (Compatibility.WorkspacePath, Synchronization.WorkspaceId,
                Synchronization.Folder, Synchronization.LocalRevision, Synchronization.PublishedRevision);
            long epoch, order;
            lock (noteDraftGate) { epoch = noteAutosaveEpoch; order = noteDraftOrder; }
            var verified = ExitStatus.CanClose &&
                await Task.Run(workflow.VerifyExitPublication).WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            bool sameDrafts;
            lock (noteDraftGate)
                sameDrafts = epoch == noteAutosaveEpoch && order == noteDraftOrder && localNoteDrafts.Count == 0;
            var after = (Compatibility.WorkspacePath, Synchronization.WorkspaceId,
                Synchronization.Folder, Synchronization.LocalRevision, Synchronization.PublishedRevision);
            if (verified && before == after && sameDrafts && Volatile.Read(ref explicitLocalSaves) == 0 &&
                localSaveRequests.Status.OutstandingRequests == 0 && !LocalSave.HasUnresolvedOutcome && ExitStatus.CanClose) return;
            state = Synchronization;
            var current = (state.WorkspaceId, state.Folder, state.LocalRevision);
            // A successful shared task may have exported an older revision.
            if (!verified && !IsSynchronizing && state.Supported && state.Folder is not null && !state.Diverged && IsWorkspaceCurrent &&
                workflow.CanSafelyClose && !LocalSave.EditsPaused && current != attempted)
            {
                attempted = current;
                publishing = SynchronizeAsync();
            }
            if (GetSynchronizationConfigurationTask() is null && publishing is null)
            {
                using var fallback = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var tick = Task.Delay(TimeSpan.FromMilliseconds(50), exitClock, fallback.Token);
                var winner = await Task.WhenAny(nextState, tick).ConfigureAwait(false);
                fallback.Cancel();
                if (ReferenceEquals(winner, tick))
                    await tick.ConfigureAwait(false);
                else
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }
}
