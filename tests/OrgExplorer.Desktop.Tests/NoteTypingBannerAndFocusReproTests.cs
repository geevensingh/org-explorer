using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Time.Testing;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class NoteTypingBannerAndFocusReproTests(WpfStaFixture sta)
{
    private sealed class AttachedInputSource : PresentationSource
    {
        private Visual? root;
        public override Visual RootVisual { get => root!; set => root = value; }
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;

        public void Attach(Visual visual)
        {
            var previous = root;
            root = visual;
            RootChanged(previous, visual);
        }

        public void Detach()
        {
            var previous = root;
            root = null;
            RootChanged(previous, null);
        }
    }

    private sealed class RecordingPhaseGateObserver : IWorkspaceFileObserver, IDisposable
    {
        private readonly object gate = new();
        private string? phaseToHold;
        private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new(initialState: true);

        public ConcurrentQueue<string> CompletedPhases { get; } = new();
        public Task EnteredTask { get { lock (gate) return entered.Task; } }

        public void Hold(string phaseName)
        {
            lock (gate)
            {
                entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                release.Reset();
                phaseToHold = phaseName;
            }
        }

        public void Release()
        {
            lock (gate) phaseToHold = null;
            release.Set();
        }

        public void Observe(WorkspaceFileEffect effect) { }

        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Kind != WorkspaceStoragePhaseKind.Begin)
            {
                CompletedPhases.Enqueue(phase.Name);
                return;
            }
            TaskCompletionSource? signal = null;
            lock (gate)
            {
                if (phaseToHold is null || phase.Name != phaseToHold) return;
                signal = entered;
            }
            signal.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException($"Phase '{phase.Name}' was not released.");
        }

        public void Dispose()
        {
            Release();
            release.Dispose();
        }
    }

    public class HeldSaveNoteDraftProxy : DispatchProxy
    {
        private readonly object gate = new();
        private bool armed;
        public IApplicationWorkflow Inner = null!;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release = null!;

        public bool HoldAfterReturn { get; set; }
        public void Arm() { lock (gate) armed = true; }
        public void DisarmAndRelease() { lock (gate) armed = false; Release.Set(); }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var hold = false;
            if (method!.Name == nameof(IApplicationWorkflow.SaveNoteDraft))
            {
                lock (gate)
                {
                    if (armed)
                    {
                        armed = false;
                        hold = true;
                    }
                }
            }
            if (hold && !HoldAfterReturn)
            {
                Entered.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("HeldSaveNoteDraftProxy was not released.");
            }
            object? result;
            try { result = method.Invoke(Inner, arguments); }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            if (hold && HoldAfterReturn)
            {
                Entered.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("HeldSaveNoteDraftProxy return was not released.");
            }
            return result;
        }
    }

    private static (string Workspace, string SyncFolder) SeedNoteWorkspace(string root, TimeProvider clock)
    {
        var workspace = Path.Combine(root, "workspace");
        var syncFolder = Path.Combine(root, "sync");
        Directory.CreateDirectory(syncFolder);
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"95000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """, seed =>
        {
            Assert.NotNull(seed.CreatePersonNote("avery@example.com", "Daily note", "Initial text"));
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
        }, timeProvider: clock);
        return (workspace, syncFolder);
    }

    [Fact]
    public Task SyncNow_publishing_older_revision_preserves_newer_concurrent_note_commit_as_unpublished() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-sync-rev");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var (workspace, _) = SeedNoteWorkspace(host.Root, host.WorkflowClock);

        var holdPublish = false;
        using var publisher = new SnapshotPublicationGate(() => Volatile.Read(ref holdPublish));
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock, filePublisher: publisher),
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);

            // Commit revision A so SyncNow has work to publish.
            window.PersonNotes.MarkdownEditor.Text = "Revision A";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose && model.Synchronization.HasUnpublishedChanges);
            var revisionA = model.Synchronization.LocalRevision!.Value;

            // Hold SyncNow during artifact publication of revision A (after SetSynchronizationPhase(Publishing))
            // and commit a newer note edit B concurrently.
            publisher.Reset();
            Volatile.Write(ref holdPublish, true);
            Task<bool> syncTask;
            Guid revisionB;
            try
            {
                syncTask = model.SynchronizeAsync();
                await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);

                window.PersonNotes.MarkdownEditor.Text = "Revision B during publish";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.CanSafelyClose && model.Synchronization.LocalRevision != revisionA);
                revisionB = model.Synchronization.LocalRevision!.Value;
            }
            finally
            {
                Volatile.Write(ref holdPublish, false);
                publisher.Release();
            }

            Assert.True(await syncTask.WaitAsync(WpfTestHost.DefaultTimeout));
            Assert.Equal(revisionB, model.Synchronization.LocalRevision);
            Assert.Equal(revisionA, model.Synchronization.PublishedRevision);
            Assert.True(model.Synchronization.HasUnpublishedChanges);
        }
        finally
        {
            Volatile.Write(ref holdPublish, false);
            publisher.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Moving_focus_from_Person_blank_title_directly_into_Team_note_editor_surfaces_error_immediately_on_transfer() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-scope-xfer");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"95000000-0000-4000-8000-000000000002",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """, seed =>
        {
            Assert.NotNull(seed.CreatePersonNote("casey@example.com", "Person title", "Person body"));
            Assert.NotNull(seed.CreateTeamNote("casey@example.com", "Team title", "Team body"));
        }, timeProvider: host.WorkflowClock);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock),
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "casey@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            window.TeamNotes.Views.SelectedItem = window.TeamNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);
            var personNoteId = model.PersonNotesView.SelectedNote!.Id;

            FocusManager.SetFocusedElement(window, window.PersonNotes.NoteTitle);
            window.PersonNotes.NoteTitle.Text = "";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, personNoteId) is { IsSaving: false, Error: not null } &&
                window.PersonNotes.NoteStatus.Visibility == Visibility.Visible);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // Transferring focus directly from Person editor into Team editor must surface the Person error immediately,
            // before any Team keystroke can shift the Team editor mid-typing.
            FocusManager.SetFocusedElement(window, window.TeamNotes.MarkdownEditor);
            await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
            WpfTestHost.Layout(window, 1100, 900);

            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Contains("must be nonblank", window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);

            var root = (FrameworkElement)window.Content;
            var teamTopBeforeTyping = WpfTestHost.BoundsIn(root, window.TeamNotes.MarkdownEditor).Top;
            window.TeamNotes.MarkdownEditor.Text = "Team body + typing";
            WpfTestHost.Layout(window, 1100, 900);
            var teamTopDuringTyping = WpfTestHost.BoundsIn(root, window.TeamNotes.MarkdownEditor).Top;
            Assert.True(Math.Abs(teamTopDuringTyping - teamTopBeforeTyping) <= 1);

            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () => !model.HasPendingLocalNoteDrafts);
            model.DiscardUnsavedChanges(personNoteId);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task SyncNow_on_unchanged_local_revision_must_not_block_note_typing_behind_full_sqlite_reloads() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-sync-stall");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var (workspace, _) = SeedNoteWorkspace(host.Root, host.WorkflowClock);

        using var observer = new RecordingPhaseGateObserver();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock, fileObserver: observer),
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);

            // Commit one local note edit so SyncNow has an unpublished revision to publish.
            window.PersonNotes.MarkdownEditor.Text = "Initial text + unpublished edit";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose && model.Synchronization.HasUnpublishedChanges);

            // Count how many full SQLite read-reloads SyncNow performs on an unchanged local revision,
            // AND verify note typing during SyncNow's local-read check does not stall at 3 seconds.
            observer.CompletedPhases.Clear();
            observer.Hold("snapshot.local-read");
            Task<bool> syncTask;
            try
            {
                syncTask = model.SynchronizeAsync();
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);

                // User types a note while SyncNow is held inside snapshot.local-read:
                // the note save must commit durably without blocking on SyncNow or stalling.
                window.PersonNotes.MarkdownEditor.Text = "Initial text + typing during sync";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
                host.WorkflowClock.Advance(TimeSpan.FromSeconds(3));
                await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);

                Assert.NotEqual(LocalSavePhase.Stalled, model.LocalSave.Phase);
                Assert.True(window.PersonNotes.MarkdownEditor.IsEnabled);
                Assert.False(window.PersonNotes.MarkdownEditor.IsReadOnly);
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
                using (var check = ApplicationWorkflow.CreateFileBacked())
                {
                    Assert.True(check.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
                    Assert.Equal("Initial text + typing during sync",
                        check.GetPersonNotes("avery@example.com").Single().Markdown);
                }
            }
            finally
            {
                observer.Release();
            }
            Assert.True(await syncTask.WaitAsync(WpfTestHost.DefaultTimeout));
            Assert.Single(observer.CompletedPhases, p => p == "local-sqlite-read-snapshot");
        }
        finally
        {
            observer.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Stalled_local_save_must_not_disable_editor_or_allow_bare_s_to_open_Settings() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-stall-focus");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var (workspace, _) = SeedNoteWorkspace(host.Root, host.WorkflowClock);

        using var observer = new PhaseGateObserver();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock, fileObserver: observer),
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        var inputSource = new AttachedInputSource();
        try
        {
            var content = (FrameworkElement)window.Content;
            inputSource.Attach(content);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);
            FocusManager.SetFocusedElement(window, window.PersonNotes.MarkdownEditor);

            observer.Hold("local-sqlite-commit");
            try
            {
                window.PersonNotes.MarkdownEditor.Text = "Initial text + typing";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                host.WorkflowClock.Advance(TimeSpan.FromSeconds(3));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.LocalSave.Phase == LocalSavePhase.Stalled &&
                    window.OperationalNotice.Visibility == Visibility.Visible);
                await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);

                // In WPF, disabling a focused TextBox drops keyboard focus, and with
                // IsAltKeyRequiredInAccessKeyDefaultScope == false, typing bare 's' invokes _Settings.
                var bareSAllowedWithoutAlt = !CoreCompatibilityPreferences.IsAltKeyRequiredInAccessKeyDefaultScope &&
                    AccessKeyManager.IsKeyRegistered(inputSource, "s");
                if (bareSAllowedWithoutAlt)
                {
                    AccessKeyManager.ProcessKey(inputSource, "s", isMultiple: false);
                    await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
                }

                Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
                Assert.True(CoreCompatibilityPreferences.IsAltKeyRequiredInAccessKeyDefaultScope);
                Assert.True(window.PersonNotes.MarkdownEditor.IsEnabled);
                Assert.True(window.PersonNotes.MarkdownEditor.IsReadOnly);
                Assert.Same(window.PersonNotes.MarkdownEditor, FocusManager.GetFocusedElement(window));
            }
            finally
            {
                observer.Release();
            }
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && !window.PersonNotes.MarkdownEditor.IsReadOnly);
            Assert.Same(window.PersonNotes.MarkdownEditor, FocusManager.GetFocusedElement(window));
        }
        finally
        {
            observer.Release();
            inputSource.Detach();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Failed_note_save_with_concurrent_keystroke_must_not_strand_request_into_false_stall() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-stranded-req");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var (workspace, _) = SeedNoteWorkspace(host.Root, host.WorkflowClock);

        using var release = new ManualResetEventSlim(false);
        var proxy = DispatchProxy.Create<IApplicationWorkflow, HeldSaveNoteDraftProxy>();
        var held = (HeldSaveNoteDraftProxy)(object)proxy;
        held.Inner = ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock);
        held.Release = release;

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: proxy,
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);
            var noteId = model.PersonNotesView.SelectedNote!.Id;

            held.Arm();
            try
            {
                // User clears title (causing validation failure) and types another keystroke while that save is in flight.
                window.PersonNotes.NoteTitle.Text = "";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await held.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);

                window.PersonNotes.MarkdownEditor.Text = "Initial text + keystroke during failed save";
            }
            finally
            {
                held.DisarmAndRelease();
            }

            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, noteId) is { IsSaving: false, Error: not null });

            // With NO save in flight, advancing 3 seconds must never trip LocalSavePhase.Stalled or disable editors.
            host.WorkflowClock.Advance(TimeSpan.FromSeconds(3));
            await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);

            var outstanding = model.LocalSave.OutstandingRequests;
            var phase = model.LocalSave.Phase;
            var titleEnabled = window.PersonNotes.NoteTitle.IsEnabled;
            var editorEnabled = window.PersonNotes.MarkdownEditor.IsEnabled;
            model.DiscardUnsavedChanges(noteId);

            Assert.Equal(0, outstanding);
            Assert.NotEqual(LocalSavePhase.Stalled, phase);
            Assert.True(titleEnabled);
            Assert.True(editorEnabled);
        }
        finally
        {
            held.DisarmAndRelease();
            var model = WpfTestHost.ModelOf(window);
            if (model.HasFailedLocalNoteDrafts) model.DiscardUnsavedChanges();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Blank_title_while_focused_in_note_editor_stays_inline_without_popping_OperationalNotice_until_focus_leaves() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-blank-title");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var (workspace, _) = SeedNoteWorkspace(host.Root, host.WorkflowClock);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock),
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);
            var noteId = model.PersonNotesView.SelectedNote!.Id;

            var root = (FrameworkElement)window.Content;
            var topBefore = WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top;

            // Clearing title while focused in NoteTitle keeps feedback inline and avoids popping OperationalNotice.
            FocusManager.SetFocusedElement(window, window.PersonNotes.NoteTitle);
            window.PersonNotes.NoteTitle.Text = "";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, noteId) is { IsSaving: false, Error: not null } &&
                window.PersonNotes.NoteStatus.Visibility == Visibility.Visible &&
                System.Windows.Automation.AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus) == "Warning");
            WpfTestHost.Layout(window, 1100, 900);

            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Visible, window.PersonNotes.NoteStatus.Visibility);
            Assert.Equal("Warning", System.Windows.Automation.AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus));
            Assert.False(model.CanSafelyClose);
            Assert.True(Math.Abs(WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top - topBefore) <= 1);

            // Moving focus between NoteTitle and MarkdownEditor on the same note stays quiet.
            FocusManager.SetFocusedElement(window, window.PersonNotes.MarkdownEditor);
            await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // Leaving the note editor surfaces the unresolved blank-title error in OperationalNotice.
            FocusManager.SetFocusedElement(window, window.SearchQuery);
            await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Contains("must be nonblank", window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);

            // Restoring a nonblank title clears both inline and global error cleanly.
            FocusManager.SetFocusedElement(window, window.PersonNotes.NoteTitle);
            window.PersonNotes.NoteTitle.Text = "Updated title";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PersonNotes.NoteStatus.Visibility);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Blank_title_stays_quiet_during_failed_save_return_gap_and_continued_typing_before_recommit() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-blank-gaps");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var (workspace, _) = SeedNoteWorkspace(host.Root, host.WorkflowClock);

        using var release = new ManualResetEventSlim(false);
        using var retryObserver = new PhaseGateObserver();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, HeldSaveNoteDraftProxy>();
        var held = (HeldSaveNoteDraftProxy)(object)proxy;
        held.Inner = ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock, fileObserver: retryObserver);
        held.Release = release;
        held.HoldAfterReturn = true;

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: proxy,
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);
            var noteId = model.PersonNotesView.SelectedNote!.Id;

            var root = (FrameworkElement)window.Content;
            var topBefore = WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top;
            FocusManager.SetFocusedElement(window, window.PersonNotes.NoteTitle);

            // Gap 1: SaveFailed has already populated LocalSaveError, but SaveNoteDraft has not yet returned to the worker
            // so LocalNoteDraft.Error is still null. A UI refresh during this gap must keep OperationalNotice collapsed.
            held.Arm();
            try
            {
                window.PersonNotes.NoteTitle.Text = "";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await held.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);

                Assert.Contains("must be nonblank", model.LocalSaveError ?? "", StringComparison.OrdinalIgnoreCase);
                Assert.Null(model.GetRetainedNoteDraft(NoteScope.Person, noteId)?.Error);

                window.ShowViewPreferenceStatus();
                await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
                WpfTestHost.Layout(window, 1100, 900);

                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
                Assert.True(Math.Abs(WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top - topBefore) <= 1);
            }
            finally
            {
                held.DisarmAndRelease();
            }

            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, noteId) is { IsSaving: false, Error: not null } &&
                window.PersonNotes.NoteStatus.Visibility == Visibility.Visible);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // Gap 2: Continued typing after inline validation clears LocalNoteDraft.Error to null while
            // workflow.LocalSaveError still holds the blank-title failure until the next 250 ms commit.
            window.PersonNotes.NoteTitle.Text = "N";
            await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
            WpfTestHost.Layout(window, 1100, 900);

            Assert.Contains("must be nonblank", model.LocalSaveError ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Null(model.GetRetainedNoteDraft(NoteScope.Person, noteId)?.Error);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.True(Math.Abs(WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top - topBefore) <= 1);

            // Gap 3: Successful retry after blank-title validation must keep error text and ownership in one
            // immutable snapshot across receipt retirement, AcceptNoteSave, and Status refresh so a concurrent
            // UI refresh never opens OperationalNotice mid-retry.
            var preRetrySnapshot = model.CaptureLocalSaveErrors();
            Assert.Contains("must be nonblank", preRetrySnapshot.Summary ?? "", StringComparison.OrdinalIgnoreCase);
            retryObserver.Hold("local-write-retire", WorkspaceStoragePhaseKind.End);
            try
            {
                window.PersonNotes.NoteTitle.Text = "New title";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await retryObserver.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);

                window.ShowViewPreferenceStatus();
                await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
                WpfTestHost.Layout(window, 1100, 900);

                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
                Assert.True(Math.Abs(WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top - topBefore) <= 1);
            }
            finally
            {
                retryObserver.Release();
            }

            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
            // Even after AcceptNoteSave and Status cleared live failedSaves, the pre-commit snapshot stays self-consistent.
            Assert.Null(model.LocalSaveError);
            Assert.True(preRetrySnapshot.IsSoleBlankTitleNoteError(NoteScope.Person, noteId, preRetrySnapshot.Summary!));
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PersonNotes.NoteStatus.Visibility);
        }
        finally
        {
            retryObserver.Release();
            held.DisarmAndRelease();
            var model = WpfTestHost.ModelOf(window);
            if (model.HasFailedLocalNoteDrafts) model.DiscardUnsavedChanges();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Background_sync_error_defers_from_OperationalNotice_while_focused_in_note_editor_and_flushes_on_blur() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("repro-bg-defer");
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        host.WorkflowClock.SetUtcNow(now);
        host.NoteAutosaveClock.SetUtcNow(now);
        var (workspace, syncFolder) = SeedNoteWorkspace(host.Root, host.WorkflowClock);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(timeProvider: host.WorkflowClock),
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);

            var root = (FrameworkElement)window.Content;
            var topBefore = WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top;
            FocusManager.SetFocusedElement(window, window.PersonNotes.MarkdownEditor);

            // Corrupt an incoming snapshot so periodic SyncNow produces a non-diverged synchronization error.
            File.WriteAllText(Path.Combine(syncFolder, "corrupt.oesnapshot"), "{not-valid-snapshot");
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.IsSynchronizing &&
                model.Synchronization.Error is not null &&
                System.Windows.Automation.AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Warning");
            await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
            WpfTestHost.Layout(window, 1100, 900);

            // Toolbar sync icon warns immediately with zero layout shift; OperationalNotice stays quiet while typing.
            Assert.Equal("Warning", System.Windows.Automation.AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus));
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.True(Math.Abs(WpfTestHost.BoundsIn(root, window.PersonNotes.MarkdownEditor).Top - topBefore) <= 1);
            Assert.Same(window.PersonNotes.MarkdownEditor, FocusManager.GetFocusedElement(window));

            // Leaving the note editor flushes the deferred sync error into OperationalNotice.
            FocusManager.SetFocusedElement(window, window.SearchQuery);
            await WpfTestHost.SettleAsync(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Contains("Synchronization failed", window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Visibility.Visible, window.DismissNoticeButton.Visibility);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
