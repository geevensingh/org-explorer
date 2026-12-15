using System.Reflection;
using Microsoft.Extensions.Time.Testing;
using OrgExplorer.Workflow;
using Xunit;
using Xunit.Abstractions;
using static OrgExplorer.Core.Tests.SearchFavoriteTests;

namespace OrgExplorer.Core.Tests;

public sealed class NoteSaveCleanupTimeoutAcceptedTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("accepted", "cleanup")]
    [InlineData("accepted", "setup")]
    public Task Note_save_cleanup_timeout_retains_backend_until_the_actual_admitted_save_returns(
        string outcome, string? failurePoint = null) =>
        VerifyNoteSaveCleanupTimeoutAsync(output, outcome, failurePoint);
}

public sealed class NoteSaveCleanupTimeoutOutcomeTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("accepted")]
    [InlineData("refused")]
    public Task Note_save_cleanup_timeout_retains_backend_until_the_actual_admitted_save_returns(
        string outcome, string? failurePoint = null) =>
        VerifyNoteSaveCleanupTimeoutAsync(output, outcome, failurePoint);
}

public sealed class NoteSaveCleanupTimeoutFaultReportTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("faulted")]
    [InlineData("accepted", "report")]
    public Task Note_save_cleanup_timeout_retains_backend_until_the_actual_admitted_save_returns(
        string outcome, string? failurePoint = null) =>
        VerifyNoteSaveCleanupTimeoutAsync(output, outcome, failurePoint);
}

public sealed class NoteSaveRejectedFixtureTests
{
    [Theory]
    [InlineData(NoteScope.Person, false)]
    [InlineData(NoteScope.Team, false)]
    [InlineData(NoteScope.Person, true)]
    [InlineData(NoteScope.Team, true)]
    public async Task Rejected_save_fixture_preserves_primary_assertion_before_admission_or_after_unexpected_success(
        NoteScope scope, bool requestSave)
    {
        var clock = new FakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, NoteSaveDisposalBoundary>();
        var boundary = (NoteSaveDisposalBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateInMemory(timeProvider: clock);
        var admitted = 0;
        boundary.BeforeSave = () => Interlocked.Increment(ref admitted);
        using var fixture = new NoteSaveFixtureLifetime(new WorkspaceViewModel(proxy, timeProvider: clock), boundary);
        var app = fixture.App;
        OpenSearchWorkspace(app);
        var owner = scope == NoteScope.Person ? "avery@example.com" : "morgan@example.com";
        var noteId = scope == NoteScope.Person
            ? app.CreatePersonNote(owner, "Saved title", "Saved writing")!.Id
            : app.CreateTeamNote(owner, "Saved title", "Saved writing")!.Id;
        Assert.True(app.NavigatePerson(owner));
        Assert.True(app.OpenOwnedNote(scope, noteId, editing: true));
        var (completed, submitted) = ObserveNoteSaveCompletion(app, scope, noteId);
        Exception? primary = null;
        var reports = new List<string>();
        var observed = await Record.ExceptionAsync(async () =>
        {
            try
            {
                if (!requestSave)
                    Assert.True(Volatile.Read(ref admitted) != 0, "The actual note save was not admitted.");
                app.UpdateNoteDraft(scope, noteId, "Unexpected accepted title", "Actually saved writing");
                submitted();
                Assert.False(await app.FlushNoteDraftsAsync());
            }
            catch (Exception error) { primary = error; throw; }
            finally { await DrainNoteSave(fixture, completed, primary, reports.Add); }
        });
        Assert.NotNull(primary);
        Assert.Same(primary, observed);
        if (requestSave)
        {
            Assert.Equal(1, admitted);
            Assert.Null(app.GetRetainedNoteDraft(scope, noteId));
            Assert.Equal("Actually saved writing", app.BeginNoteDraft(scope, owner, noteId)!.Markdown);
            Assert.Empty(reports);
            Assert.False(primary.Data.Contains("NOTE-SAVE-CLEANUP-FAULT"));
        }
        else
        {
            Assert.Equal(0, admitted);
            Assert.IsType<TimeoutException>(primary.Data["NOTE-SAVE-CLEANUP-FAULT"]);
            Assert.Contains("NOTE-SAVE-CLEANUP-FAULT", Assert.Single(reports));
        }
        fixture.Dispose();
        Assert.True(fixture.Disposed.IsCompletedSuccessfully);
        Assert.Equal(1, boundary.Disposals);
        Assert.Equal(requestSave ? 1 : 0, boundary.SaveCalls);
        Assert.Equal(0, boundary.DisposedWhileActive);
        Assert.Equal(requestSave, boundary.Returned.Task.IsCompleted);
    }
}

public sealed class PeopleTreeNoteRetentionTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(NoteScope.Person, PeopleTreeAction.CollapseSubtree)]
    [InlineData(NoteScope.Team, PeopleTreeAction.CollapseSubtree)]
    [InlineData(NoteScope.Person, PeopleTreeAction.CollapseOtherBranches)]
    [InlineData(NoteScope.Team, PeopleTreeAction.CollapseOtherBranches)]
    [InlineData(NoteScope.Person, PeopleTreeAction.ExpandSubtree)]
    [InlineData(NoteScope.Team, PeopleTreeAction.ExpandSubtree)]
    public async Task Tree_actions_retain_the_open_profile_independent_writing_and_existing_errors(
        NoteScope scope, PeopleTreeAction action)
    {
        var clock = new FakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, NoteSaveDisposalBoundary>();
        var boundary = (NoteSaveDisposalBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateInMemory(timeProvider: clock);
        using var fixture = new NoteSaveFixtureLifetime(new WorkspaceViewModel(proxy, timeProvider: clock), boundary);
        var app = fixture.App;
        OpenSearchWorkspace(app);
        var owner = scope == NoteScope.Person ? "avery@example.com" : "morgan@example.com";
        var noteId = scope == NoteScope.Person
            ? app.CreatePersonNote(owner, "Saved title", "Saved writing")!.Id
            : app.CreateTeamNote(owner, "Saved title", "Saved writing")!.Id;
        Assert.True(app.NavigatePerson(owner));
        Assert.True(app.OpenOwnedNote(scope, noteId, editing: true));
        var (completed, submitted) = ObserveNoteSaveCompletion(app, scope, noteId);
        Exception? primary = null;
        try
        {
            app.UpdateNoteDraft(scope, noteId, "", "  Exact failed owner writing\r\n");
            submitted();
            Assert.False(await app.FlushNoteDraftsAsync());
            var failure = Assert.IsType<RetainedNoteDraft>(app.GetRetainedNoteDraft(scope, noteId));
            Assert.False(failure.IsSaving);
            Assert.NotNull(failure.Error);
            Assert.True(app.NavigatePerson("avery@example.com"));
            Assert.True(app.BeginProfileEdit("avery@example.com"));
            Assert.True(app.StageProfileText(PersonTextField.OfficeNumber, "  Independent profile writing\r\n"));
            Assert.False(app.NavigatePerson("unavailable@example.com"));
            var error = app.OperationError;
            var status = app.Status;
            var profile = app.ProfileEdit;
            var retained = app.GetRetainedNoteDraft(scope, noteId);
            var savedPerson = app.GetRelationships("avery@example.com")!.Person;
            app.RememberPeopleBrowsing(action == PeopleTreeAction.ExpandSubtree
                ? ["alex@example.com"] : ["morgan@example.com", "alex@example.com"], 9);
            app.ShowPeopleOverlay(true);

            Assert.True(app.ExecutePeopleTreeAction(action == PeopleTreeAction.CollapseOtherBranches
                ? "alex@example.com" : "morgan@example.com", action));
            while (app.PeopleTreeExpansion is { IsRunning: true }) app.ContinuePeopleTreeExpansion();

            Assert.Equal("avery@example.com", app.PeopleNavigation.SelectedEmail);
            Assert.True(app.PeopleNavigation.OverlayOpen);
            Assert.Equal(action == PeopleTreeAction.ExpandSubtree ? ["alex@example.com", "morgan@example.com"] :
                ["alex@example.com"], app.PeopleNavigation.ExpandedPeople);
            Assert.Same(profile, app.ProfileEdit);
            Assert.Equal(retained, app.GetRetainedNoteDraft(scope, noteId));
            Assert.Same(retained!.Basis, app.GetRetainedNoteDraft(scope, noteId)!.Basis);
            Assert.Equal(savedPerson, app.GetRelationships("avery@example.com")!.Person);
            Assert.Equal("Saved writing", app.BeginNoteDraft(scope, owner, noteId)!.Markdown);
            Assert.Equal(error, app.OperationError);
            Assert.Equal(status, app.Status);
            Assert.False(app.CanSafelyClose);
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DrainNoteSave(fixture, completed, primary, output.WriteLine); }
    }
}

public sealed class LocalSaveStallTimerTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1000)]
    [InlineData(250)]
    public async Task Early_firing_stall_timer_rearms_local_save_requests_and_unblocks_FlushNoteDraftsAsync_at_threshold(
        int earlyMicroseconds)
    {
        var earlyBy = TimeSpan.FromMicroseconds(earlyMicroseconds);
        var stallClock = new EarlyFiringFakeTimeProvider(earlyBy);
        var autosaveClock = new SignalFakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, NoteSaveDisposalBoundary>();
        var boundary = (NoteSaveDisposalBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateInMemory(timeProvider: stallClock);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holdSave = false;
        boundary.BeforeSave = () =>
        {
            if (!Volatile.Read(ref holdSave)) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Controlled in-memory note save was not released.");
        };
        using var fixture = new NoteSaveFixtureLifetime(
            new WorkspaceViewModel(proxy, timeProvider: stallClock, noteAutosaveTimeProvider: autosaveClock), boundary);
        var app = fixture.App;
        OpenSearchWorkspace(app);
        var noteId = app.CreatePersonNote("avery@example.com", "Saved title", "Saved writing")!.Id;
        Assert.True(app.NavigatePerson("avery@example.com"));
        Assert.True(app.OpenOwnedNote(NoteScope.Person, noteId, editing: true));
        var (completed, submitted) = ObserveNoteSaveCompletion(app, NoteScope.Person, noteId);
        Exception? primary = null;
        try
        {
            stallClock.ResetObservedTimers();
            Volatile.Write(ref holdSave, true);
            app.UpdateNoteDraft(NoteScope.Person, noteId, "Stalled title", "Stalled writing");
            submitted();
            autosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)), "Controlled note save did not start.");

            var fallbackArmed = autosaveClock.CaptureNextTimer();
            var flushing = app.FlushNoteDraftsAsync();
            await fallbackArmed.WaitAsync(TimeSpan.FromSeconds(15));

            stallClock.Advance(TimeSpan.FromSeconds(3) - earlyBy);
            Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(1)], stallClock.RequestedDueTimes);
            Assert.Equal(LocalSavePhase.Pending, app.LocalSave.Phase);
            Assert.False(app.LocalSave.EditsPaused);
            Assert.False(flushing.IsCompleted);

            stallClock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.False(await flushing.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.True(app.LocalSave.EditsPaused);
            Assert.Equal(LocalSavePhase.Stalled, app.LocalSave.Phase);
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DrainNoteSave(fixture, completed, primary, output.WriteLine, release.Set); }
    }

    [Fact]
    public async Task FlushNoteDraftsAsync_clocked_fallback_tick_observes_stalled_save_without_stall_timer_signal()
    {
        var silentClock = new SilentTimerFakeTimeProvider();
        var autosaveClock = new SignalFakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, NoteSaveDisposalBoundary>();
        var boundary = (NoteSaveDisposalBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateInMemory(timeProvider: silentClock);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holdSave = false;
        boundary.BeforeSave = () =>
        {
            if (!Volatile.Read(ref holdSave)) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Controlled in-memory note save was not released.");
        };
        using var fixture = new NoteSaveFixtureLifetime(
            new WorkspaceViewModel(proxy, timeProvider: silentClock, noteAutosaveTimeProvider: autosaveClock), boundary);
        var app = fixture.App;
        OpenSearchWorkspace(app);
        var noteId = app.CreatePersonNote("avery@example.com", "Saved title", "Saved writing")!.Id;
        Assert.True(app.NavigatePerson("avery@example.com"));
        Assert.True(app.OpenOwnedNote(NoteScope.Person, noteId, editing: true));
        var (completed, submitted) = ObserveNoteSaveCompletion(app, NoteScope.Person, noteId);
        Exception? primary = null;
        try
        {
            Volatile.Write(ref holdSave, true);
            app.UpdateNoteDraft(NoteScope.Person, noteId, "Stalled title", "Stalled writing");
            submitted();
            autosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)), "Controlled note save did not start.");

            var fallbackArmed = autosaveClock.CaptureNextTimer();
            var flushing = app.FlushNoteDraftsAsync();
            await fallbackArmed.WaitAsync(TimeSpan.FromSeconds(15));

            silentClock.Advance(TimeSpan.FromSeconds(3));
            Assert.True(app.LocalSave.EditsPaused);
            Assert.False(flushing.IsCompleted);

            autosaveClock.Advance(TimeSpan.FromMilliseconds(50));
            Assert.False(await flushing.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(LocalSavePhase.Stalled, app.LocalSave.Phase);
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DrainNoteSave(fixture, completed, primary, output.WriteLine, release.Set); }
    }

    private sealed class EarlyFiringFakeTimeProvider(TimeSpan earlyBy) : FakeTimeProvider
    {
        private readonly object gate = new();
        private readonly List<TimeSpan> requestedDueTimes = [];
        private bool firedEarly;

        internal TimeSpan[] RequestedDueTimes { get { lock (gate) return [.. requestedDueTimes]; } }

        internal void ResetObservedTimers()
        {
            lock (gate)
            {
                requestedDueTimes.Clear();
                firedEarly = false;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var scheduled = dueTime;
            lock (gate)
            {
                requestedDueTimes.Add(dueTime);
                if (!firedEarly && dueTime >= TimeSpan.FromSeconds(3))
                {
                    firedEarly = true;
                    scheduled = dueTime - earlyBy;
                }
            }
            return base.CreateTimer(callback, state, scheduled, period);
        }
    }

    private sealed class SignalFakeTimeProvider : FakeTimeProvider
    {
        private TaskCompletionSource nextTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task CaptureNextTimer() => Volatile.Read(ref nextTimer).Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Exchange(ref nextTimer, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return timer;
        }
    }

    private sealed class SilentTimerFakeTimeProvider : FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new NoOpTimer();

        private sealed class NoOpTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
