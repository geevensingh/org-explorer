using OrgExplorer.Workflow;
using OrgExplorer.TestFixtures;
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

    private sealed class HeldRead : IWorkspaceFileObserver, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-read-snapshot" || phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Opening test did not release its real read.");
        }
        public void Dispose() => Release.Dispose();
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
