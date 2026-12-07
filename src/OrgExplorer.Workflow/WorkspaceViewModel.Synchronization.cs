namespace OrgExplorer.Workflow;

public enum WorkspaceSynchronizationTrigger { None, Automatic, Explicit }

public sealed partial class WorkspaceViewModel
{
    private readonly object synchronizationLifecycle = new();
    private readonly TimeProvider synchronizationClock;
    private ITimer? synchronizationTimer;
    private string? scheduledWorkspace, scheduledFolder;
    private Task<bool>? synchronizationTask;
    private WorkspaceSynchronizationTrigger synchronizationTrigger;
    private bool synchronizationRequested, synchronizationStopped;
    private int periodicSynchronizationSuppressions;
    private long synchronizationSchedule, synchronizationRun;
    private string? synchronizationWorkerError;
    private long synchronizationWorkerErrorGeneration;

    public WorkspaceSynchronization Synchronization => Volatile.Read(ref synchronizationWorkerError) is { } error
        ? workflow.Synchronization with { Error = error, ErrorGeneration = Volatile.Read(ref synchronizationWorkerErrorGeneration) }
        : workflow.Synchronization;
    public bool IsSynchronizing { get { lock (synchronizationLifecycle) return synchronizationTask is not null; } }
    public WorkspaceSynchronizationTrigger SynchronizationTrigger { get { lock (synchronizationLifecycle) return synchronizationTrigger; } }
    public bool ConfigureSynchronizationFolder(string folder, bool joinExistingWorkspace = false,
        string? expectedWorkspacePath = null, Guid? expectedWorkspaceId = null) =>
        Observe(() => workflow.ConfigureSynchronizationFolder(folder, joinExistingWorkspace,
            expectedWorkspacePath, expectedWorkspaceId));
    public bool SyncNow() => SynchronizeAsync().GetAwaiter().GetResult();
    public IDisposable DeferSnapshotAdoption() => workflow.DeferSnapshotAdoption();

    public Task<bool> SynchronizeAsync()
    {
        Task<bool> task;
        bool promoted;
        lock (synchronizationLifecycle)
        {
            ObjectDisposedException.ThrowIf(synchronizationStopped, this);
            task = RequestSynchronization(WorkspaceSynchronizationTrigger.Explicit, out promoted);
        }
        if (promoted) NotifySynchronization(statusOnly: true);
        return task;
    }

    private Task<bool> RequestSynchronization(WorkspaceSynchronizationTrigger trigger, out bool promoted)
    {
        promoted = false;
        if (synchronizationTask is not null)
        {
            synchronizationRequested = true;
            if (trigger == WorkspaceSynchronizationTrigger.Explicit &&
                synchronizationTrigger != WorkspaceSynchronizationTrigger.Explicit)
            {
                synchronizationTrigger = WorkspaceSynchronizationTrigger.Explicit;
                promoted = true;
            }
            return synchronizationTask;
        }
        synchronizationRequested = false;
        synchronizationTrigger = trigger;
        var run = ++synchronizationRun;
        var task = synchronizationTask = Task.Run(RunSynchronization);
        _ = task.ContinueWith(failed =>
        {
            var error = failed.Exception!.GetBaseException();
            lock (synchronizationLifecycle)
            {
                if (run != synchronizationRun) return;
                Volatile.Write(ref synchronizationWorkerErrorGeneration, WorkspaceSynchronization.NextErrorGeneration());
                Volatile.Write(ref synchronizationWorkerError, $"Synchronization worker failed ({error.GetType().Name}): {error.Message}");
            }
            NotifySynchronization();
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return task;
    }

    private bool RunSynchronization()
    {
        var ended = false;
        var selectionChanged = false;
        try
        {
            while (true)
            {
                Volatile.Write(ref synchronizationWorkerError, null);
                Volatile.Write(ref synchronizationWorkerErrorGeneration, 0);
                NotifySynchronization(statusOnly: true);
                bool result;
                // VM requests/generations can outlive the core commit and its return.
                try
                {
                    using (LocalSave.HasUnresolvedOutcome ? workflow.DeferSnapshotAdoption() : null)
                        result = Observe(() =>
                        {
                            var synchronized = workflow.SyncNow();
                            var previousSelection = PeopleNavigation.SelectedEmail;
                            if (synchronized) EnsurePeopleSelection();
                            if (!string.Equals(previousSelection, PeopleNavigation.SelectedEmail, StringComparison.OrdinalIgnoreCase))
                                selectionChanged = true;
                            return synchronized;
                        });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    Volatile.Write(ref synchronizationWorkerErrorGeneration, WorkspaceSynchronization.NextErrorGeneration());
                    Volatile.Write(ref synchronizationWorkerError, $"Synchronization failed ({error.GetType().Name}): {error.Message}");
                    result = false;
                }
                lock (synchronizationLifecycle)
                {
                    if (synchronizationRequested && !synchronizationStopped)
                    {
                        synchronizationRequested = false;
                        continue;
                    }
                    synchronizationTask = null;
                    synchronizationTrigger = WorkspaceSynchronizationTrigger.None;
                    ended = true;
                    return result;
                }
            }
        }
        finally
        {
            if (!ended)
                lock (synchronizationLifecycle)
                {
                    synchronizationTask = null;
                    synchronizationTrigger = WorkspaceSynchronizationTrigger.None;
                }
            NotifySynchronization(statusOnly: !selectionChanged);
        }
    }

    private void UpdateSynchronizationSchedule()
    {
        var state = Synchronization;
        var path = IsWorkspaceCurrent && state.Supported ? Compatibility.WorkspacePath : null;
        var folder = path is not null ? state.Folder : null;
        lock (synchronizationLifecycle)
        {
            if (synchronizationStopped || path == scheduledWorkspace && folder == scheduledFolder) return;
            synchronizationTimer?.Dispose();
            synchronizationTimer = null;
            scheduledWorkspace = path;
            scheduledFolder = folder;
            Volatile.Write(ref synchronizationWorkerError, null);
            Volatile.Write(ref synchronizationWorkerErrorGeneration, 0);
            var schedule = ++synchronizationSchedule;
            if (folder is null) return;
            synchronizationTimer = synchronizationClock.CreateTimer(state =>
            {
                // Periodic ticks share active work and stay suppressed during exit preparation;
                // explicit requests retain follow-up demand.
                lock (synchronizationLifecycle)
                    if (!synchronizationStopped && schedule == synchronizationSchedule &&
                        periodicSynchronizationSuppressions == 0 && synchronizationTask is null)
                        _ = RequestSynchronization(WorkspaceSynchronizationTrigger.Automatic, out _);
            }, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        }
    }

    public IDisposable SuppressPeriodicSynchronization()
    {
        lock (synchronizationLifecycle)
            periodicSynchronizationSuppressions++;
        return new PeriodicSynchronizationSuppression(this);
    }

    private sealed class PeriodicSynchronizationSuppression(WorkspaceViewModel owner) : IDisposable
    {
        private WorkspaceViewModel? owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref owner, null) is not { } current) return;
            lock (current.synchronizationLifecycle)
                current.periodicSynchronizationSuppressions--;
        }
    }

    private void NotifySynchronization(bool statusOnly = true)
    {
        if (noteAutosaveStopped) return;
        Notify();
        WorkspaceChanged?.Invoke(this, statusOnly
            ? WorkspaceChangedEventArgs.SynchronizationStatus
            : WorkspaceChangedEventArgs.Workspace);
    }

    private Task<bool>? StopSynchronization()
    {
        lock (synchronizationLifecycle)
        {
            synchronizationStopped = true;
            synchronizationRequested = false;
            synchronizationTimer?.Dispose();
            synchronizationTimer = null;
            return synchronizationTask;
        }
    }
}
