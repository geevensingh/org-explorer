using OrgExplorer.Workflow;
using OrgExplorer.TestFixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace OrgExplorer.Persistence.Tests;

public sealed class WorkspaceOpeningTests : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        ".test-workspaces", "opening-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public void Create_reports_real_completed_work_and_ready_local_browsing()
    {
        var folder = Path.Combine(root, "created");
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        var observed = new List<WorkspaceOpening>();
        app.WorkspaceOpeningChanged += (_, _) => observed.Add(app.Opening!);

        Assert.True(app.OpenWorkspace(folder), app.Status);

        Assert.Contains(observed, state => state.Step == WorkspaceOpeningStep.Creating &&
            state.Outcome == WorkspaceOpeningOutcome.Opening);
        var ready = Assert.IsType<WorkspaceOpening>(app.Opening);
        Assert.Equal(WorkspaceOpeningOutcome.Ready, ready.Outcome);
        Assert.Equal(folder, ready.Path);
        Assert.Equal(new[] { WorkspaceOpeningStep.Checking, WorkspaceOpeningStep.Creating,
            WorkspaceOpeningStep.Reading, WorkspaceOpeningStep.Preparing }, ready.CompletedSteps);
        Assert.Single(observed, state => state.Outcome == WorkspaceOpeningOutcome.Ready);
        Assert.True(app.IsWorkspaceCurrent);
        Assert.Null(app.PeopleNavigation.SelectedEmail);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Empty(reopened.People);
    }

    [Theory]
    [InlineData(9999, false)]
    [InlineData(10000, true)]
    [InlineData(10001, true)]
    public async Task Pending_real_read_reports_elapsed_time_without_inventing_completion_or_admitting_another_open(
        int milliseconds, bool slow)
    {
        var folder = Path.Combine(root, "saved");
        using (var seed = ApplicationWorkflow.CreateFileBacked()) Assert.True(seed.OpenWorkspace(folder), seed.Status);
        using var held = new HeldRead();
        var clock = new OpeningClock();
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held),
            openingTimeProvider: clock);
        var open = Task.Run(() => app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
            var presentation = app.OpeningPresentation!;
            Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), presentation.Elapsed);
            Assert.Equal(slow, presentation.IsTakingLonger);
            Assert.Equal(WorkspaceOpeningStep.Reading, presentation.Attempt.Step);
            Assert.Equal(new[] { WorkspaceOpeningStep.Checking }, presentation.Attempt.CompletedSteps);
            Assert.False(app.OpenWorkspace(Path.Combine(root, "competing")));
            Assert.Contains("already in progress", app.Status);
            Assert.Equal(presentation.Attempt.AttemptId, app.Opening!.AttemptId);
            Assert.False(Directory.Exists(Path.Combine(root, "competing")));
            Assert.False(open.IsCompleted);
        }
        finally
        {
            held.Release.Set();
            await open;
        }
        Assert.True(await open, app.Status);
        Assert.Equal(WorkspaceOpeningOutcome.Ready, app.Opening!.Outcome);
        Assert.Null(app.OperationError);
        Assert.False(app.OpeningPresentation!.IsTakingLonger);
        Assert.DoesNotContain(WorkspaceOpeningStep.Creating, app.Opening.CompletedSteps);
    }

    private sealed class OpeningClock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public void Advance(TimeSpan elapsed) => timestamp += elapsed.Ticks;
    }

    [Theory]
    [InlineData(WorkspaceOpenMode.ExistingOnly)]
    [InlineData(WorkspaceOpenMode.OpenOrCreate)]
    public async Task Cancelled_existing_switch_waits_for_real_read_cleanup_and_preserves_saved_data_and_preferences(
        WorkspaceOpenMode mode)
    {
        var saved = Path.Combine(root, "previous");
        var attempted = Path.Combine(root, "attempted");
        WorkspaceFixtures.CopyCurrent(saved);
        WorkspaceFixtures.CopyCurrent(attempted);
        var settings = new WorkspaceSettings(Path.Combine(root, "settings.json"));
        string expected;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(settings.OpenWorkspace(seed, saved), seed.Status);
            expected = WorkspacePublicState.Hash(seed);
        }
        using var held = new HeldRead(holdCleanup: true) { Enabled = false };
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held), settings);
        Assert.True(settings.OpenWorkspace(app, saved), app.Status);
        Assert.Equal("casey@example.com", app.PeopleNavigation.SelectedEmail);
        var preferences = File.ReadAllBytes(settingsPath());
        held.Enabled = true;
        var terminal = new List<WorkspaceOpening>();
        app.WorkspaceOpeningChanged += (_, _) =>
        {
            if (app.Opening is { Outcome: not WorkspaceOpeningOutcome.Opening } result) terminal.Add(result);
        };
        var open = Task.Run(() => settings.OpenWorkspace(app, attempted, mode));
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var attempt = app.Opening!;
            Assert.True(app.CancelWorkspaceOpening(attempt.AttemptId));
            Assert.True(app.Opening!.CancellationRequested);
            Assert.False(app.CancelWorkspaceOpening(attempt.AttemptId));
            Assert.False(app.OpenWorkspace(saved));
            held.Release.Set();
            await held.CleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(open.IsCompleted);
            Assert.Empty(terminal);
            Assert.Equal(WorkspaceOpeningOutcome.Opening, app.Opening.Outcome);
            Assert.False(app.OpenWorkspace(saved));
            using var exclusive = new FileStream(Path.Combine(attempted, "workspace.sqlite"),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            held.Release.Set();
            held.CleanupRelease.Set();
            await open;
        }
        Assert.False(await open);
        Assert.Equal(WorkspaceOpeningOutcome.Cancelled, Assert.Single(terminal).Outcome);
        Assert.False(app.IsWorkspaceCurrent);
        Assert.Empty(app.People);
        Assert.Null(app.PeopleNavigation.SelectedEmail);
        Assert.Null(app.OperationError);
        Assert.Equal(preferences, File.ReadAllBytes(settingsPath()));
        Assert.False(app.CancelWorkspaceOpening(app.Opening!.AttemptId));
        using (var independent = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(independent.OpenWorkspace(attempted, WorkspaceOpenMode.ExistingOnly), independent.Status);
            Assert.Equal(expected, WorkspacePublicState.Hash(independent));
        }
        var old = app.Opening;
        Assert.True(settings.OpenWorkspace(app, attempted, WorkspaceOpenMode.ExistingOnly), app.Status);
        Assert.False(app.CancelWorkspaceOpening(old.AttemptId));
        Assert.Equal(WorkspaceOpeningOutcome.Ready, app.Opening!.Outcome);
        Assert.Equal("casey@example.com", app.PeopleNavigation.SelectedEmail);
        Assert.Equal(attempted, new WorkspaceSettings(settingsPath()).LastWorkspacePath);

        string settingsPath() => Path.Combine(root, "settings.json");
    }

    [Theory]
    [InlineData(WorkspaceOpenMode.ExistingOnly)]
    [InlineData(WorkspaceOpenMode.OpenOrCreate)]
    public void Failed_switch_retains_real_read_failure_after_later_feedback_and_requires_explicit_recovery(
        WorkspaceOpenMode mode)
    {
        var saved = Path.Combine(root, "saved");
        WorkspaceFixtures.CopyCurrent(saved);
        var preferences = Path.Combine(root, "settings.json");
        var settings = new WorkspaceSettings(preferences);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(), settings);
        Assert.True(settings.OpenWorkspace(app, saved), app.Status);
        Assert.True(app.SavePaneProportions(28, 38));
        var before = File.ReadAllBytes(preferences);
        var broken = Path.Combine(root, "interrupted-creation");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "local-workspace.format"), "OrgExplorer local SQLite Workspace");
        var writing = WorkspaceFixtures.Bytes(broken);

        Assert.False(settings.OpenWorkspace(app, broken, mode));

        var failure = app.Opening!;
        Assert.Equal(WorkspaceOpeningOutcome.Failed, failure.Outcome);
        Assert.Equal(WorkspaceOpeningStep.Reading, failure.Step);
        Assert.Equal(new[] { WorkspaceOpeningStep.Checking }, failure.CompletedSteps);
        Assert.Equal(broken, failure.Path);
        Assert.Equal(mode, failure.Mode);
        Assert.Equal(app.OperationError, failure.FailureReason);
        Assert.Contains("unable to open database file", failure.FailureReason);
        Assert.Contains("SqliteException", failure.TechnicalDetails);
        Assert.False(app.IsWorkspaceCurrent);
        Assert.Empty(app.People);
        Assert.Null(app.PeopleNavigation.SelectedEmail);
        Assert.Equal(before, File.ReadAllBytes(preferences));
        AssertWorkspaceBytes(broken, writing);
        Assert.False(app.NavigatePerson("casey@example.com"));
        Assert.Equal(failure, app.Opening);

        Assert.True(settings.OpenWorkspace(app, saved, WorkspaceOpenMode.ExistingOnly), app.Status);
        Assert.NotEqual(failure.AttemptId, app.Opening!.AttemptId);
        Assert.Equal(WorkspaceOpeningOutcome.Ready, app.Opening.Outcome);
        Assert.Null(app.Opening.FailureReason);
        Assert.Null(app.Opening.TechnicalDetails);
        Assert.Equal("casey@example.com", app.PeopleNavigation.SelectedEmail);
        Assert.Equal(new PaneProportions(28, 38), app.PaneProportions);
        AssertWorkspaceBytes(broken, writing);
    }

    private static void AssertWorkspaceBytes(string path, Dictionary<string, byte[]> expected)
    {
        var actual = WorkspaceFixtures.Bytes(path);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (file, bytes) in expected) Assert.Equal(bytes, actual[file]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_cancel_waits_for_WAL_and_keeps_real_access_failure_distinct(bool blockAccess)
    {
        var folder = Path.Combine(root, "wal");
        WorkspaceFixtures.CopyCurrent(folder);
        using (var fixture = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False"))
        {
            fixture.Open();
            using var command = fixture.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE;";
            Assert.Equal("delete", command.ExecuteScalar());
        }
        using var held = new HeldPhase("local-sqlite-wal",
            blockAccess ? WorkspaceStoragePhaseKind.Begin : WorkspaceStoragePhaseKind.End);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held));
        var open = Task.Run(() => app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        SqliteConnection? blocker = null;
        SqliteTransaction? reader = null;
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(app.CancelWorkspaceOpening(app.Opening!.AttemptId));
            if (blockAccess)
            {
                blocker = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False");
                blocker.Open();
                reader = blocker.BeginTransaction(deferred: true);
                using var command = blocker.CreateCommand();
                command.Transaction = reader;
                command.CommandText = "SELECT revision FROM workspace;";
                Assert.IsType<string>(command.ExecuteScalar());
            }
            Assert.Throws<IOException>(() => new FileStream(Path.Combine(folder, "workspace.sqlite"),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            Assert.False(open.IsCompleted);
            Assert.Equal(WorkspaceOpeningStep.Preparing, app.Opening.Step);
            Assert.False(app.OpenWorkspace(Path.Combine(root, "competing")));
            held.Release.Set();
            Assert.False(await open);
            Assert.Equal(blockAccess ? WorkspaceOpeningOutcome.Failed : WorkspaceOpeningOutcome.Cancelled,
                app.Opening!.Outcome);
            if (blockAccess)
            {
                Assert.Contains("could not be opened", app.Opening.FailureReason);
                Assert.NotNull(app.Opening.TechnicalDetails);
            }
        }
        finally
        {
            held.Release.Set();
            await open;
            reader?.Dispose();
            blocker?.Dispose();
        }
        using (var exclusive = new FileStream(Path.Combine(folder, "workspace.sqlite"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        using (var inspection = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Mode=ReadOnly;Pooling=False"))
        {
            inspection.Open();
            using var command = inspection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            Assert.Equal(blockAccess ? "delete" : "wal", command.ExecuteScalar());
        }
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(5, reopened.People.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_during_write_receipt_reconciliation_preserves_prior_WAL_setup_failure(bool walSetupFailed)
    {
        var folder = Path.Combine(root, walSetupFailed ? "wal-reconcile-cancel-failed" : "wal-reconcile-cancel-clean");
        WorkspaceFixtures.CopyCurrent(folder);
        string currentRevision;
        using (var fixture = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False"))
        {
            fixture.Open();
            using var command = fixture.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE;";
            Assert.Equal("delete", command.ExecuteScalar());
            command.CommandText = "SELECT revision FROM workspace WHERE singleton=1;";
            currentRevision = Assert.IsType<string>(command.ExecuteScalar());
        }
        for (var i = 0; i < 2; i++)
        {
            var id = Guid.NewGuid();
            var receipt = System.Text.Json.JsonSerializer.Serialize(new
            {
                format = 1,
                id,
                baseRevision = currentRevision,
                nextRevision = Guid.NewGuid().ToString("D")
            });
            File.WriteAllText(Path.Combine(folder, $"local-write-{id:N}.json"), receipt);
        }

        using var held = new HeldPhase("local-write-reconcile", WorkspaceStoragePhaseKind.Begin);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held));
        SqliteConnection? blocker = null;
        SqliteTransaction? reader = null;
        if (walSetupFailed)
        {
            blocker = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False");
            blocker.Open();
            reader = blocker.BeginTransaction(deferred: true);
            using var command = blocker.CreateCommand();
            command.Transaction = reader;
            command.CommandText = "SELECT revision FROM workspace;";
            Assert.Equal(currentRevision, command.ExecuteScalar());
        }

        var open = Task.Run(() => app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(WorkspaceOpeningStep.Preparing, app.Opening!.Step);
            Assert.True(app.CancelWorkspaceOpening(app.Opening.AttemptId));
            held.Release.Set();
            Assert.False(await open);
            Assert.Equal(walSetupFailed ? WorkspaceOpeningOutcome.Failed : WorkspaceOpeningOutcome.Cancelled,
                app.Opening!.Outcome);
            if (walSetupFailed)
            {
                Assert.Contains("could not be opened", app.Opening.FailureReason);
                Assert.NotNull(app.Opening.TechnicalDetails);
            }
            Assert.True(app.CanSafelyClose);
            Assert.Null(app.LocalSaveError);
            Assert.Single(Directory.GetFiles(folder, "local-write-*.json"));
        }
        finally
        {
            held.Release.Set();
            await open;
            reader?.Dispose();
            blocker?.Dispose();
        }

        Assert.True(app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), app.Status);
        Assert.Equal(WorkspaceOpeningOutcome.Ready, app.Opening!.Outcome);
        Assert.True(app.IsWorkspaceCurrent);
        Assert.True(app.CanEditLocalWorkspace);
        Assert.Equal(5, app.People.Count);
        Assert.Empty(Directory.GetFiles(folder, "local-write-*.json"));
    }

    [Fact]
    public async Task Cancel_after_receipt_reconciliation_failure_with_healthy_WAL_preserves_failure_and_allows_retry()
    {
        var folder = Path.Combine(root, "receipt-fail-then-cancel");
        WorkspaceFixtures.CopyCurrent(folder);
        string currentRevision;
        using (var fixture = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False"))
        {
            fixture.Open();
            using var command = fixture.CreateCommand();
            command.CommandText = "SELECT revision FROM workspace WHERE singleton=1;";
            currentRevision = Assert.IsType<string>(command.ExecuteScalar());
        }
        var corruptReceipt = Path.Combine(folder, "local-write-ffffffffffffffffffffffffffffffff.json");
        File.WriteAllText(corruptReceipt, "corrupt local write receipt");
        var validId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var validReceipt = Path.Combine(folder, $"local-write-{validId:N}.json");
        var validJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            format = 1,
            id = validId,
            baseRevision = currentRevision,
            nextRevision = Guid.NewGuid().ToString("D")
        });

        using var observer = new ReconcileFailureThenCancelObserver(validReceipt, validJson);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: observer));
        var open = Task.Run(() => app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        try
        {
            await observer.SecondPassEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(WorkspaceOpeningStep.Preparing, app.Opening!.Step);
            Assert.True(app.CancelWorkspaceOpening(app.Opening.AttemptId));
            observer.Release.Set();
            Assert.False(await open);
            Assert.Equal(WorkspaceOpeningOutcome.Failed, app.Opening!.Outcome);
            Assert.Contains("could not be opened", app.Opening.FailureReason);
            Assert.NotNull(app.Opening.TechnicalDetails);
            Assert.True(app.CanSafelyClose);
            Assert.Null(app.LocalSaveError);
        }
        finally
        {
            observer.Release.Set();
            await open;
        }

        File.Delete(corruptReceipt);
        Assert.True(app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), app.Status);
        Assert.Equal(WorkspaceOpeningOutcome.Ready, app.Opening!.Outcome);
        Assert.True(app.IsWorkspaceCurrent);
        Assert.True(app.CanEditLocalWorkspace);
        Assert.Equal(5, app.People.Count);
        Assert.Empty(Directory.GetFiles(folder, "local-write-*.json"));
    }

    private sealed class ReconcileFailureThenCancelObserver(string validReceiptPath, string validReceiptJson)
        : IWorkspaceFileObserver, IDisposable
    {
        private bool firstFailureSeen;
        public TaskCompletionSource SecondPassEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-write-reconcile") return;
            if (!firstFailureSeen && phase.Kind == WorkspaceStoragePhaseKind.Failed)
            {
                firstFailureSeen = true;
                File.WriteAllText(validReceiptPath, validReceiptJson);
                return;
            }
            if (firstFailureSeen && phase.Kind == WorkspaceStoragePhaseKind.Begin)
            {
                SecondPassEntered.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("Second reconciliation pass was not released.");
            }
        }
        public void Dispose() => Release.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_pending_across_creation_retains_committed_store_after_resources_settle(bool holdCommit)
    {
        var saved = Path.Combine(root, "remembered");
        WorkspaceFixtures.CopyCurrent(saved);
        var folder = Path.Combine(root, "retained");
        var preferencesPath = Path.Combine(root, "settings.json");
        var settings = new WorkspaceSettings(preferencesPath);
        using (var seed = ApplicationWorkflow.CreateFileBacked()) Assert.True(settings.OpenWorkspace(seed, saved));
        var preferences = File.ReadAllBytes(preferencesPath);
        using var held = new HeldCreation(holdCommit);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held), settings);
        var terminals = new List<WorkspaceOpening>();
        app.WorkspaceOpeningChanged += (_, _) =>
        {
            if (app.Opening is { Outcome: not WorkspaceOpeningOutcome.Opening } result) terminals.Add(result);
        };
        var open = Task.Run(() => settings.OpenWorkspace(app, folder));
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(File.Exists(Path.Combine(folder, "local-workspace.format")));
            Assert.Equal(holdCommit, File.Exists(Path.Combine(folder, "workspace.sqlite")));
            if (holdCommit)
                Assert.Throws<IOException>(() => new FileStream(Path.Combine(folder, "workspace.sqlite"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            Assert.True(app.CancelWorkspaceOpening(app.Opening!.AttemptId));
            Assert.False(app.CancelWorkspaceOpening(app.Opening.AttemptId));
            Assert.Equal("Cancelling...", app.OpeningPresentation!.Heading);
            Assert.Contains("stop safely", app.OpeningPresentation.SafeStopMessage);
            Assert.Equal(WorkspaceOpeningStep.Creating, app.Opening.Step);
            Assert.False(app.Opening.CreatedWorkspace);
            Assert.Empty(terminals);
            Assert.False(open.IsCompleted);
            Assert.False(app.OpenWorkspace(saved));
        }
        finally { held.Release.Set(); await open; }
        Assert.False(await open);
        var cancelled = Assert.Single(terminals);
        Assert.Equal(WorkspaceOpeningOutcome.Cancelled, cancelled.Outcome);
        Assert.True(cancelled.CreatedWorkspace);
        Assert.Contains(WorkspaceOpeningStep.Creating, cancelled.CompletedSteps);
        Assert.False(app.IsWorkspaceCurrent);
        Assert.Empty(app.People);
        Assert.Null(app.OperationError);
        Assert.Equal(preferences, File.ReadAllBytes(preferencesPath));
        using (var exclusive = new FileStream(Path.Combine(folder, "workspace.sqlite"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        using (var inspection = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Mode=ReadOnly;Pooling=False"))
        {
            inspection.Open();
            using var command = inspection.CreateCommand();
            command.CommandText = "SELECT format_version, identity, revision FROM workspace WHERE singleton=1;";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(3, reader.GetInt32(0));
            Assert.NotEqual(Guid.Empty, Guid.Parse(reader.GetString(1)));
            Assert.NotEqual(Guid.Empty, Guid.Parse(reader.GetString(2)));
        }
        using (var independent = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(independent.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), independent.Status);
            Assert.Empty(independent.People);
            var preview = independent.PreviewImport(ScaleFixture.Batch(new[]
            {
                new { email = "retained@example.com", displayName = "Retained creation", managerEmail = (string?)null }
            }, 1));
            Assert.True(independent.ApplyImport(preview.Id), independent.Status);
        }
        Assert.True(settings.OpenWorkspace(app, folder, WorkspaceOpenMode.ExistingOnly), app.Status);
        Assert.Equal("retained@example.com", Assert.Single(app.People).Email);
        Assert.False(app.Opening!.CreatedWorkspace);
        Assert.False(app.CancelWorkspaceOpening(cancelled.AttemptId));
        Assert.Equal(folder, new WorkspaceSettings(preferencesPath).LastWorkspacePath);
    }

    [Fact]
    public async Task Real_creation_failure_wins_over_pending_cancel_without_claiming_a_valid_leftover_folder()
    {
        var saved = Path.Combine(root, "remembered");
        WorkspaceFixtures.CopyCurrent(saved);
        var folder = Path.Combine(root, "failed-create");
        var preferencesPath = Path.Combine(root, "settings.json");
        var settings = new WorkspaceSettings(preferencesPath);
        using (var seed = ApplicationWorkflow.CreateFileBacked()) Assert.True(settings.OpenWorkspace(seed, saved));
        var preferences = File.ReadAllBytes(preferencesPath);
        using var held = new HeldCreation();
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held), settings);
        var terminal = new List<WorkspaceOpening>();
        app.WorkspaceOpeningChanged += (_, _) =>
        {
            if (app.Opening is { Outcome: not WorkspaceOpeningOutcome.Opening } result) terminal.Add(result);
        };
        var open = Task.Run(() => settings.OpenWorkspace(app, folder));
        FileStream? blocked = null;
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(app.CancelWorkspaceOpening(app.Opening!.AttemptId));
            blocked = new FileStream(Path.Combine(folder, "workspace.sqlite"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            held.Release.Set();
            await open;
            blocked?.Dispose();
        }
        Assert.False(await open);
        var failure = Assert.Single(terminal);
        Assert.Equal(WorkspaceOpeningOutcome.Failed, failure.Outcome);
        Assert.Equal(WorkspaceOpeningStep.Creating, failure.Step);
        Assert.True(failure.CancellationRequested);
        Assert.False(failure.CreatedWorkspace);
        Assert.Contains("could not be opened", failure.FailureReason);
        Assert.Contains("SqliteException", failure.TechnicalDetails);
        Assert.False(app.IsWorkspaceCurrent);
        Assert.Empty(app.People);
        Assert.Equal(preferences, File.ReadAllBytes(preferencesPath));
        Assert.True(File.Exists(Path.Combine(folder, "local-workspace.format")));
        using var independent = ApplicationWorkflow.CreateFileBacked();
        Assert.False(independent.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        Assert.Equal(WorkspaceOpeningOutcome.Failed, independent.Opening!.Outcome);
        Assert.False(independent.Opening.CreatedWorkspace);
    }

    private sealed class HeldCreation(bool holdCommit = false) : IWorkspaceFileObserver, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Observe(WorkspaceFileEffect effect)
        {
            if (holdCommit || effect.Kind != WorkspaceFileEffectKind.Flush ||
                Path.GetFileName(effect.Path) != "local-workspace.format") return;
            Hold();
        }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (holdCommit && phase.Name == "local-sqlite-commit" && phase.Kind == WorkspaceStoragePhaseKind.End) Hold();
        }
        private void Hold()
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Creation was not released.");
        }
        public void Dispose() => Release.Dispose();
    }

    private sealed class HeldPhase(string name, WorkspaceStoragePhaseKind kind) : IWorkspaceFileObserver, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != name || phase.Kind != kind) return;
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Real storage phase was not released.");
        }
        public void Dispose() => Release.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completed_local_open_beats_unobserved_cancel_and_remembers_success_without_accepting_stale_actions(bool create)
    {
        var saved = Path.Combine(root, "previous");
        var attempted = Path.Combine(root, "attempted");
        WorkspaceFixtures.CopyCurrent(saved);
        if (!create) WorkspaceFixtures.CopyCurrent(attempted);
        var settings = new WorkspaceSettings(Path.Combine(root, "settings.json"));
        using (var seed = ApplicationWorkflow.CreateFileBacked()) Assert.True(settings.OpenWorkspace(seed, saved));
        using var held = new HeldPhase("local-sqlite-open", WorkspaceStoragePhaseKind.End);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held), settings);
        var open = Task.Run(() => settings.OpenWorkspace(app, attempted,
            create ? WorkspaceOpenMode.OpenOrCreate : WorkspaceOpenMode.ExistingOnly));
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(app.CancelWorkspaceOpening(app.Opening!.AttemptId));
            Assert.True(app.Opening.CancellationRequested);
            Assert.False(open.IsCompleted);
        }
        finally { held.Release.Set(); await open; }
        Assert.True(await open, app.Status);
        Assert.Equal(WorkspaceOpeningOutcome.Ready, app.Opening!.Outcome);
        Assert.Equal(create, app.Opening.CreatedWorkspace);
        Assert.True(app.IsWorkspaceCurrent);
        Assert.False(app.CancelWorkspaceOpening(app.Opening.AttemptId));
        Assert.Equal(attempted, new WorkspaceSettings(Path.Combine(root, "settings.json")).LastWorkspacePath);
    }

    [Theory]
    [InlineData(true, WorkspaceOpeningOutcome.Failed)]
    [InlineData(false, WorkspaceOpeningOutcome.Cancelled)]
    public async Task Read_checkpoint_stops_a_long_population_but_does_not_hide_the_current_record_failure(
        bool invalidFirst, WorkspaceOpeningOutcome expected)
    {
        var folder = Path.Combine(root, "population");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(seed.OpenWorkspace(folder), seed.Status);
            var preview = seed.PreviewImport(ScaleFixture.Batch(Enumerable.Range(0, 512).Select(index => new
            {
                email = $"person{index:D4}@example.com", displayName = $"Person {index:D4}", managerEmail = (string?)null
            }), 1));
            Assert.True(seed.ApplyImport(preview.Id), seed.Status);
        }
        using (var fixture = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False"))
        {
            fixture.Open();
            using var command = fixture.CreateCommand();
            command.CommandText = $"UPDATE people SET profile=json_set(profile, '$.department', '') " +
                $"WHERE rowid=(SELECT {(invalidFirst ? "MIN" : "MAX")}(rowid) FROM people);";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var bytes = WorkspaceFixtures.Bytes(folder);
        using var held = new HeldRead();
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: held));
        var open = Task.Run(() => app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        try
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(app.CancelWorkspaceOpening(app.Opening!.AttemptId));
        }
        finally { held.Release.Set(); await open; }
        Assert.False(await open);
        Assert.Equal(expected, app.Opening!.Outcome);
        Assert.Equal(WorkspaceOpeningStep.Reading, app.Opening.Step);
        AssertWorkspaceBytes(folder, bytes);
        Assert.False(app.IsWorkspaceCurrent);
        Assert.Empty(app.People);
        using var independent = ApplicationWorkflow.CreateFileBacked();
        Assert.False(independent.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        Assert.Contains(".department", independent.Opening!.FailureReason);
    }

    [Theory]
    [InlineData(WorkspaceOpeningStep.Checking)]
    [InlineData(WorkspaceOpeningStep.Creating)]
    public void Cancel_observed_before_durable_creation_prevents_creation(WorkspaceOpeningStep stopAt)
    {
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        var terminals = new List<WorkspaceOpening>();
        app.WorkspaceOpeningChanged += (_, _) =>
        {
            var current = app.Opening!;
            if (current.Outcome != WorkspaceOpeningOutcome.Opening) terminals.Add(current);
            if (current.Step == stopAt && current.CanCancel)
                Assert.True(app.CancelWorkspaceOpening(current.AttemptId));
        };
        var folder = Path.Combine(root, "not-created");
        Assert.False(app.OpenWorkspace(folder));
        Assert.Equal(WorkspaceOpeningOutcome.Cancelled, Assert.Single(terminals).Outcome);
        Assert.False(app.IsWorkspaceCurrent);
        if (stopAt == WorkspaceOpeningStep.Checking) Assert.False(Directory.Exists(folder));
        Assert.Empty(Directory.Exists(folder) ? Directory.GetFileSystemEntries(folder) : []);
        using var independent = ApplicationWorkflow.CreateFileBacked();
        Assert.False(independent.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
        Assert.Equal(WorkspaceOpeningOutcome.Failed, independent.Opening!.Outcome);
    }

    [Fact]
    public void Invalid_saved_values_remain_in_local_failure_evidence_but_not_copied_diagnostics()
    {
        var folder = Path.Combine(root, "invalid-values");
        WorkspaceFixtures.CopyCurrent(folder);
        using (var fixture = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False"))
        {
            fixture.Open();
            using var command = fixture.CreateCommand();
            command.CommandText = "UPDATE people SET profile=json_set(profile, '$.department', '') WHERE email='casey@example.com';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var original = WorkspaceFixtures.Bytes(folder);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());

        Assert.False(app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));

        Assert.Equal(WorkspaceOpeningStep.Reading, app.Opening!.Step);
        Assert.Contains("casey@example.com.department", app.Opening.FailureReason);
        Assert.Contains("casey@example.com.department", app.Opening.TechnicalDetails);
        Assert.DoesNotContain("casey@example.com", app.OpeningPresentation!.Diagnostics);
        Assert.DoesNotContain("Ancestor team", app.OpeningPresentation.Diagnostics);
        AssertWorkspaceBytes(folder, original);
    }

    [Fact]
    public void Failed_existing_only_open_retains_preferences_and_reports_the_failed_step_without_private_records()
    {
        var folder = Path.Combine(root, "saved");
        var preferences = Path.Combine(root, "settings.json");
        var settings = new WorkspaceSettings(preferences);
        WorkspaceFixtures.CopyCurrent(folder);
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(), settings);
        Assert.True(settings.OpenWorkspace(app, folder), app.Status);
        Assert.Equal("casey@example.com", app.PeopleNavigation.SelectedEmail);
        var original = File.ReadAllBytes(preferences);
        var priorAttempt = app.Opening!.AttemptId;
        var missing = Path.Combine(root, "missing");

        Assert.False(settings.RestoreWorkspace(app, missing));

        Assert.NotEqual(priorAttempt, app.Opening!.AttemptId);
        Assert.Equal(WorkspaceOpeningOutcome.Failed, app.Opening.Outcome);
        Assert.Equal(WorkspaceOpeningStep.Checking, app.Opening.Step);
        Assert.Empty(app.Opening.CompletedSteps);
        Assert.Contains("could not be opened", app.Status);
        Assert.False(app.IsWorkspaceCurrent);
        Assert.Null(app.PeopleNavigation.SelectedEmail);
        Assert.False(Directory.Exists(missing));
        Assert.Equal(original, File.ReadAllBytes(preferences));
        Assert.DoesNotContain("casey@example.com", app.OpeningPresentation!.Diagnostics);
        Assert.DoesNotContain("Ancestor team", app.OpeningPresentation.Diagnostics);
        Assert.NotNull(app.Opening.Error);

        Assert.True(settings.RestoreWorkspace(app, folder), app.Status);
        Assert.Equal(WorkspaceOpeningOutcome.Ready, app.Opening.Outcome);
        Assert.Equal("casey@example.com", app.PeopleNavigation.SelectedEmail);
        var ready = app.Opening;
        Assert.True(app.BeginProfileEdit("casey@example.com"));
        Assert.True(app.StageProfileText(PersonTextField.Department, "Keep this draft"));
        Assert.False(settings.OpenWorkspace(app, Path.Combine(root, "refused")));
        Assert.Equal(ready, app.Opening);
        Assert.Equal("Keep this draft", app.ProfileEdit!.Draft.Department);
        Assert.Equal(original, File.ReadAllBytes(preferences));
        Assert.False(Directory.Exists(Path.Combine(root, "refused")));
    }

    private sealed class HeldRead(bool holdCleanup = false) : IWorkspaceFileObserver, IDisposable
    {
        public bool Enabled { get; set; } = true;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CleanupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public ManualResetEventSlim CleanupRelease { get; } = new();
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (!Enabled || phase.Name != "local-sqlite-read-snapshot") return;
            if (phase.Kind != WorkspaceStoragePhaseKind.Begin)
            {
                if (!holdCleanup) return;
                CleanupEntered.TrySetResult();
                if (!CleanupRelease.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Read cleanup was not released.");
                return;
            }
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Opening test did not release its real read.");
        }
        public void Dispose() { Release.Dispose(); CleanupRelease.Dispose(); }
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
