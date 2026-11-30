using OrgExplorer.Desktop.Smoke;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Admission.Diagnostics.Tests;

public sealed class AdmissionControlsTests : IDisposable
{
    private readonly string folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        ".test-workspaces", Guid.NewGuid().ToString("N")));
    private const string Initial = """
        {"schemaVersion":1,"batchId":"41000000-0000-4000-8000-000000000093",
         "observedAt":"2026-11-01T17:00:00Z","people":[
         {"email":"avery@example.com","displayName":"Avery","managerEmail":null},
         {"email":"report@example.com","displayName":"Report","managerEmail":"avery@example.com"}]}
        """;

    [Theory]
    [InlineData("read", "queued", "EnqueuedNotStartedAtWait")]
    [InlineData("read", "begin", "StartedTargetNotObservedAtWait")]
    [InlineData("save", "queued", "EnqueuedNotStartedAtWait")]
    [InlineData("save", "flush", "StartedTargetNotObservedAtWait")]
    [InlineData("save", "blank-title", "ReturnedBeforeTarget")]
    [InlineData("save", "null-draft", "FaultedBeforeTarget")]
    public async Task Passive_admission_distinguishes_actual_five_second_entry_failures(string operation,
        string boundary, string classification)
    {
        var (failure, report, result) = await ControlledAdmission(operation, boundary);
        Assert.IsType<TimeoutException>(failure);
        Assert.True(report.Complete);
        Assert.Equal(classification, report.Classification);
        Assert.True(report.Lifecycle[(int)AdmissionSlot.WaitFailed].Timestamp -
            report.Lifecycle[(int)AdmissionSlot.WaitStarted].Timestamp >= 5 * report.Frequency);
        Assert.Contains(report.Workers, worker => worker?.TaskState is not null);
        Assert.NotNull(report.ExecutedSource);
        if (boundary is "blank-title" or "null-draft") Assert.Null(result);
        else Assert.NotNull(result);
        if (boundary == "null-draft")
        {
            Assert.NotNull(report.Lifecycle[(int)AdmissionSlot.Faulted].ErrorType);
            Assert.True(report.Lifecycle[(int)AdmissionSlot.Faulted].HResult < 0);
            Assert.True(report.Lifecycle[(int)AdmissionSlot.JoinFailed].Timestamp > 0);
        }
        if (boundary == "begin")
            Assert.Contains(report.Phases, phase => phase.Stage == AdmissionStage.ReadSnapshot &&
                phase.Event == (int)WorkspaceStoragePhaseKind.Begin &&
                phase.Timestamp < report.Lifecycle[(int)AdmissionSlot.WaitFailed].Timestamp);
        if (boundary == "flush")
            Assert.Contains(report.Phases, phase => phase.Stage == AdmissionStage.Flush &&
                phase.Timestamp < report.Lifecycle[(int)AdmissionSlot.WaitFailed].Timestamp);
    }

    [Theory]
    [InlineData("overflow")]
    [InlineData("missing-join")]
    [InlineData("output-fault")]
    public async Task Incomplete_passive_admission_preserves_the_real_entry_failure(string damage)
    {
        var (failure, report, _) = await ControlledAdmission("read", "queued", damage);
        Assert.IsType<TimeoutException>(failure);
        Assert.False(report.Complete);
        Assert.Equal("Incomplete", report.Classification);
        if (damage == "output-fault") Assert.True(failure.Data.Contains("AdmissionDiagnosticFailure"));
        if (damage == "overflow") Assert.True(report.Overflow > 0);
    }

    private async Task<(Exception Failure, AdmissionReport Report, object? Result)> ControlledAdmission(
        string operation, string boundary, string? damage = null)
    {
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(seed.OpenWorkspace(folder), seed.Status);
            Assert.True(seed.ApplyImport(seed.PreviewImport(Initial).Id), seed.Status);
            Assert.NotNull(seed.SaveNoteDraft(seed.BeginNoteDraft(NoteScope.Team, "avery@example.com")!,
                "Exact title", "Original prefix"));
        }
        var diagnostic = new AdmissionDiagnostics(operation, Guid.NewGuid());
        var target = operation == "read" ? AdmissionStage.ReadSnapshot : AdmissionStage.Commit;
        var kind = operation == "read" ? WorkspaceStoragePhaseKind.End : WorkspaceStoragePhaseKind.Begin;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new AdmissionControlObserver(diagnostic, phase =>
        {
            if (phase.Stage == target && phase.Event == (int)kind)
            {
                entered.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The controlled target gate was not released.");
            }
            if (boundary == "begin" && phase.Stage == AdmissionStage.ReadSnapshot &&
                phase.Event == (int)WorkspaceStoragePhaseKind.Begin ||
                boundary == "flush" && phase.Stage == AdmissionStage.Flush)
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The controlled prephase gate was not released.");
        });
        var app = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        Assert.True(app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly), app.Status);
        var note = app.BeginNoteDraft(NoteScope.Team, "avery@example.com", app.GetTeamNotes("avery@example.com").Single().Id)!;
        observer.Armed = true;
        AdmissionReport? report = null;
        Exception? failure = null;
        object? result = null;
        using (var lifetime = new AdmissionDiagnostics.Lifetime(app, diagnostic, target, kind, value =>
        {
            report = value;
            if (damage == "output-fault") throw new IOException("Controlled report refusal.");
        }))
        {
            Func<object?> action = operation == "read" ? () => app.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly) :
                () => app.SaveNoteDraft(boundary == "null-draft" ? null! : note,
                    boundary == "blank-title" ? "" : note.Title, "Final generation");
            var task = diagnostic.Start(action, work => Task.Run(() =>
            {
                if (boundary == "queued")
                    Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The controlled queued admission was not released.");
                return work();
            }));
            diagnostic.Mark(AdmissionSlot.WaitStarted);
            try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); diagnostic.Mark(AdmissionSlot.WaitSignaled); }
            catch (Exception error)
            {
                failure = error;
                lifetime.Failure = error;
                diagnostic.Mark(AdmissionSlot.WaitFailed, error);
                diagnostic.Mark(AdmissionSlot.FailureSnapshot);
                diagnostic.Snapshot(task);
            }
            finally
            {
                diagnostic.Mark(AdmissionSlot.ReleaseStarted);
                release.Set();
                diagnostic.Mark(AdmissionSlot.ReleaseEnded);
                diagnostic.Mark(AdmissionSlot.JoinStarted);
                try
                {
                    result = await task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (damage != "missing-join") diagnostic.Mark(AdmissionSlot.JoinEnded);
                    diagnostic.Snapshot(task);
                }
                catch (Exception error) when (boundary == "null-draft") { diagnostic.JoinFailure(task, error); }
                if (damage == "overflow")
                    for (var i = 0; i < 65; i++) diagnostic.Phase(AdmissionStage.Outcome, -2);
            }
        }
        Assert.NotNull(failure);
        Assert.NotNull(report);
        if (damage == "output-fault") report = diagnostic.Report(target, kind);
        return (failure, report, result);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task Held_adoption_separates_late_actions_from_capture_only_expiry(
        bool lateAction, bool lateCapture, bool reportFault)
    {
        string Local(string name) => Path.Combine(folder, name);
        WorkspaceViewModel Open(string name, IWorkspaceFileObserver? observer = null)
        {
            var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: observer));
            Assert.True(app.OpenWorkspace(Local(name), WorkspaceOpenMode.OpenOrCreate), app.Status);
            return app;
        }
        void Deliver()
        {
            Directory.CreateDirectory(Local("incoming"));
            foreach (var file in Directory.GetFiles(Local("outgoing"), "*.oesnapshot"))
                File.Copy(file, Path.Combine(Local("incoming"), Path.GetFileName(file)), true);
        }
        using var first = Open("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver();
        using var control = new SnapshotAdoptionCommitControl();
        using var second = Open("second", control);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(first.EditPreferredName("report@example.com", "Incoming after prepared controls"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver();
        var diagnostic = new AdmissionDiagnostics("controlled-adoption", Guid.NewGuid());
        SnapshotAdoptionObservation? observed = null;
        PersonProfile? draftBasis = null;
        Task<bool>? sync = null;
        Exception? failure = null;
        var synchronized = false;
        var captured = false;
        try
        {
            HeldSnapshotAdoption.Run(control,
                () =>
                {
                    Thread.Sleep(1200);
                    return new(
                        () => { Assert.True(second.BeginProfileEdit("report@example.com"), second.Status); draftBasis = second.ProfileEdit!.Basis; },
                        () => { if (lateAction) Thread.Sleep(1200); second.StageProfileText(PersonTextField.JobTitle, "Exact prepared owner draft"); },
                        () => Assert.True(second.NavigatePerson("avery@example.com"), second.Status),
                        () => Assert.Equal("avery@example.com", second.PeopleNavigation.SelectedEmail));
                },
                () => sync = Task.Run(second.SyncNow),
                () => Assert.True(SpinWait.SpinUntil(() => second.Synchronization.Phase == WorkspaceSynchronizationPhase.Adopting &&
                    control.Read()?.Held == true, TimeSpan.FromSeconds(5))),
                () => { captured = true; if (lateCapture) Thread.Sleep(1200); },
                value => { observed = value; if (reportFault) throw new IOException("Controlled adoption report refusal."); }, diagnostic);
        }
        catch (InvalidOperationException error) { failure = error; }
        finally { if (sync is not null) synchronized = await sync.WaitAsync(TimeSpan.FromSeconds(10)); }
        Assert.NotNull(observed);
        Assert.Equal(!reportFault, observed.DiagnosticsComplete);
        Assert.Equal(!reportFault, observed.PassiveAdmission!.Complete);
        if (reportFault) Assert.True(failure!.Data.Contains("AdoptionObservationFailure"));
        Assert.All(observed.Milestones.Where(value => value.Stage.StartsWith("prepare-controls", StringComparison.Ordinal)),
            value => Assert.False(value.CommitPhaseHeld));
        Assert.True(synchronized, second.Synchronization.Error);
        if (lateAction || lateCapture)
        {
            Assert.Equal("Native browsing/draft admission outlasted the actual held adoption Commit phase.", failure?.Message);
            Assert.Equal("Failed", observed.Outcome);
            Assert.Contains(observed.Milestones, value => value.Stage == "held-verdict" && value.CommitPhaseHeld == lateCapture);
            Assert.Equal(lateCapture, captured);
            if (lateCapture)
            {
                Assert.Contains(observed.Milestones, value => value.Stage == "capture-started" && value.CommitPhaseHeld);
                Assert.Contains(observed.Milestones, value => value.Stage == "capture-completed" && !value.CommitPhaseHeld);
            }
            Assert.True(control.Read() is { Kind: WorkspaceStoragePhaseKind.End, CompletedAt: > 0, HoldExpired: true });
        }
        else
        {
            Assert.Null(failure);
            Assert.Equal("Passed", observed.Outcome);
            Assert.True(captured);
            Assert.True(second.NavigatePerson("report@example.com"), second.Status);
            Assert.Equal("Exact prepared owner draft", second.ProfileEdit!.Draft.JobTitle);
            Assert.Same(draftBasis, second.ProfileEdit.Basis);
            Assert.Equal("Incoming after prepared controls", second.GetRelationships("report@example.com")!.Person.PreferredName);
            var operation = control.Read()!.OperationId;
            var verdict = observed.Milestones.FindIndex(value => value.Stage == "held-verdict");
            var original = observed.Milestones[verdict];
            observed.Milestones[verdict] = original with { OperationId = Guid.NewGuid() };
            Assert.False(HeldSnapshotAdoption.PassiveReport(observed, diagnostic, operation).Complete);
            observed.Milestones[verdict] = original with { State = original.State!.Value with { OperationId = Guid.NewGuid() } };
            Assert.False(HeldSnapshotAdoption.PassiveReport(observed, diagnostic, operation).Complete);
            observed.Milestones[verdict] = original;
            var outcome = observed.Milestones.Single(value => value.Stage == "outcome-observed");
            observed.Milestones.Remove(outcome);
            Assert.Equal("Incomplete", HeldSnapshotAdoption.PassiveReport(observed, diagnostic, operation).Classification);
            observed.Milestones.Add(outcome);
            for (var i = 0; i < 65; i++) diagnostic.Phase(AdmissionStage.CachedRead, -2);
            var overflow = HeldSnapshotAdoption.PassiveReport(observed, diagnostic, operation);
            Assert.False(overflow.Complete);
            Assert.True(overflow.Overflow > 0);
        }
    }

    private sealed class AdmissionControlObserver(AdmissionDiagnostics diagnostic, Action<AdmissionStamp> callback) : IWorkspaceFileObserver
    {
        internal bool Armed;
        public void Observe(WorkspaceFileEffect effect)
        {
            if (!Armed || effect.Kind != WorkspaceFileEffectKind.Flush) return;
            diagnostic.Phase(AdmissionStage.Flush, (int)WorkspaceFileEffectKind.Flush);
            callback(new() { Stage = AdmissionStage.Flush });
        }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (!Armed) return;
            diagnostic.Observe(phase);
            callback(new()
            {
                Stage = phase.Name == "local-sqlite-read-snapshot" ? AdmissionStage.ReadSnapshot :
                    phase.Name == "local-sqlite-commit" ? AdmissionStage.Commit : AdmissionStage.Unknown,
                Event = (int)phase.Kind
            });
        }
    }
    public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
}
