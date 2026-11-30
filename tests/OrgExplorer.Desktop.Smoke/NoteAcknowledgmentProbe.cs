using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void DiagnoseNoteAcknowledgment(Type windowType, string root)
    {
        var mode = Environment.GetEnvironmentVariable("ORG_NOTE_PROBE_MODE") ?? "continuous";
        if (mode is not ("continuous" or "after-input" or "pre-commit" or "post-return" or "queued-feedback"))
            throw new ArgumentException("Unknown ORG_NOTE_PROBE_MODE.");
        var workspace = Path.Combine(root, "note-acknowledgment");
        using var barrier = new NoteAcknowledgmentCommitBarrier();
        var createTrace = windowType.Assembly.GetType("OrgExplorer.Desktop.NativeNoteChronology", throwOnError: true)!
            .GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic)!;
        var traceInitializationStarted = Stopwatch.GetTimestamp();
        var nativeTrace = (INoteSaveObserver?)createTrace.Invoke(null, null);
        var traceInitializationMs = Stopwatch.GetElapsedTime(traceInitializationStarted).TotalMilliseconds;
        using var store = ApplicationWorkflow.CreateFileBacked(fileObserver: nativeTrace is null
            ? barrier : new NoteProbeObservedFiles(barrier, nativeTrace));
        if (!store.OpenWorkspace(workspace) ||
            !store.ApplyImport(store.PreviewImport("""
                {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000103",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
                """).Id))
            throw new InvalidOperationException(store.Status);
        var note = store.CreateTeamNote("owner@example.com", "Continuous exact request", "# Before")!;
        var proxy = DispatchProxy.Create<IApplicationWorkflow, NoteAcknowledgmentReturnBoundary>();
        var boundary = (NoteAcknowledgmentReturnBoundary)proxy;
        boundary.Inner = store;
        using var returned = new ManualResetEventSlim();
        using var releaseReturn = new ManualResetEventSlim();
        var heldReturn = 0;
        boundary.AfterSave = () =>
        {
            if (mode != "post-return" || Interlocked.Exchange(ref heldReturn, 1) != 0) return;
            returned.Set();
            releaseReturn.Wait();
        };
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [proxy, (Func<Window, string?>)(_ => workspace)], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        Invoke("OpenSettingsButton");
        Invoke("OpenWorkspaceButton");
        PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
        Control<TreeView>("PeopleList").RaiseEvent(new RoutedPropertyChangedEventArgs<object>(
            null!, model.ReportingRoots.Single(), TreeView.SelectedItemChangedEvent));
        var surface = Control<UserControl>("TeamNotes");
        T Team<T>(string name) where T : FrameworkElement => (T)surface.FindName(name);
        Invoke("OpenSettingsButton");
        Team<TabControl>("Views").SelectedItem = Team<TabItem>("EditTab");
        var body = (IValueProvider)UIElementAutomationPeer.CreatePeerForElement(
            Team<TextBox>("MarkdownEditor"))!.GetPattern(PatternInterface.Value)!;
        const string prefix = "# Exact first request";
        var observation = new NoteCommitAcknowledgment(NoteScope.Team, note.Id, note.OwnerEmail, note.Title, prefix);
        var context = SynchronizationContext.Current
            ?? throw new InvalidOperationException("The actual invisible window requires a dispatcher context.");
        var notifications = new NoteAcknowledgmentNotificationBoundary(context) { Held = mode == "queued-feedback" };
        var timer = Stopwatch.StartNew();
        var trace = new List<object>();
        double? durablePrefixAt = null;
        double? acknowledgedAt = null;
        bool Observe()
        {
            var frame = new NoteEditorFrame(AutomationProperties.GetHelpText(Team<TextBlock>("NoteHeading")),
                Team<TextBox>("NoteTitle").Text, body.Value, Team<TextBox>("MarkdownEditor").IsEnabled,
                Team<TabControl>("Views").SelectedItem == Team<TabItem>("EditTab"), false, false, 5);
            var accepted = observation.Observe(frame, Control<TextBlock>("Email").Text,
                AutomationProperties.GetItemStatus(surface), inputReturned: true);
            if (accepted) acknowledgedAt ??= timer.Elapsed.TotalMilliseconds;
            return accepted;
        }
        bool Read(string boundaryName, string? final = null)
        {
            using var reader = ApplicationWorkflow.CreateFileBacked();
            if (!reader.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly))
                throw new InvalidOperationException("Independent public read refused: " + reader.Status);
            var actual = reader.BeginNoteDraft(NoteScope.Team, note.OwnerEmail, note.Id)
                ?? throw new InvalidOperationException("Independent public read lost the exact note.");
            var matches = actual.Id == note.Id && actual.OwnerEmail == note.OwnerEmail &&
                actual.Title == note.Title && actual.Markdown.StartsWith(prefix, StringComparison.Ordinal);
            if (matches) durablePrefixAt ??= timer.Elapsed.TotalMilliseconds;
            var feedback = AutomationProperties.GetItemStatus(surface);
            trace.Add(new
            {
                boundary = boundaryName, elapsedMs = timer.Elapsed.TotalMilliseconds, matches,
                finalMatches = final is not null && actual.Markdown == final,
                retained = model.GetRetainedNoteDraft(NoteScope.Team, note.Id) is not null,
                feedback, accepted = Observe()
            });
            return final is null ? matches : matches && actual.Markdown == final;
        }
        var inputs = new List<object>();
        double typingCompleted = 0;
        long typingCompletedTimestamp = 0;
        double firstRequestMs;
        string finalWriting = prefix;
        try
        {
            barrier.Armed = mode == "pre-commit";
            SynchronizationContext.SetSynchronizationContext(notifications);
            timer.Restart();
            try { body.SetValue(prefix); }
            finally { SynchronizationContext.SetSynchronizationContext(context); }
            firstRequestMs = timer.Elapsed.TotalMilliseconds;
            for (var input = 0; input < 6; input++)
            {
                var due = input * 250d;
                PumpUntil(() =>
                {
                    if (mode != "after-input") Observe();
                    return timer.Elapsed.TotalMilliseconds >= due;
                });
                finalWriting = prefix + string.Concat(Enumerable.Range(0, input + 1).Select(
                    index => $"\ncontinued input {index}"));
                var started = timer.Elapsed.TotalMilliseconds;
                body.SetValue(finalWriting);
                typingCompletedTimestamp = Stopwatch.GetTimestamp();
                var completed = timer.Elapsed.TotalMilliseconds;
                typingCompleted = completed;
                inputs.Add(new { input, startedMs = started, completedMs = completed });
                Read("continued-" + input);
            }
            if (mode == "pre-commit")
            {
                if (!barrier.Entered.IsSet || durablePrefixAt is not null || acknowledgedAt is not null)
                    throw new InvalidOperationException("The held real pre-Commit variant did not stay uncommitted.");
            }
            if (mode == "post-return" && (!returned.IsSet || durablePrefixAt is null || acknowledgedAt is not null))
                throw new InvalidOperationException("The real post-return variant did not distinguish durable writing from feedback.");
            if (mode == "after-input" && (durablePrefixAt is null || durablePrefixAt >= typingCompleted || acknowledgedAt is not null))
                throw new InvalidOperationException("After-input sampling did not reproduce retained-generation masking.");
            if (mode == "continuous" && (acknowledgedAt is null || acknowledgedAt >= typingCompleted))
                throw new InvalidOperationException("Continuous observation did not acknowledge the actual first request during typing.");
        }
        finally
        {
            barrier.Armed = false;
            barrier.Release.Set();
            releaseReturn.Set();
        }
        PumpUntil(() => model.GetRetainedNoteDraft(NoteScope.Team, note.Id) is null);
        if (!Read("all-generations-returned", finalWriting))
            throw new InvalidOperationException("The latest exact generation did not independently reopen.");
        var cleanButPending = mode == "queued-feedback" && acknowledgedAt is null &&
            AutomationProperties.GetItemStatus(surface).StartsWith("Pending private note edits", StringComparison.Ordinal);
        if (mode == "queued-feedback" && !cleanButPending)
            throw new InvalidOperationException("Held WPF posts did not isolate clean storage/model from Pending surface feedback.");
        notifications.Release();
        PumpUntil(Observe);
        if (mode != "continuous" && acknowledgedAt < typingCompleted)
            throw new InvalidOperationException("The controlled negative did not preserve the original during-typing refusal.");
        if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
            throw new InvalidOperationException("The note probe cannot create a native window.");
        JsonElement? chronology = null;
        double? snapshotReadMs = null;
        if (nativeTrace is not null)
        {
            var snapshotReadStarted = Stopwatch.GetTimestamp();
            chronology = (noteChronology ?? throw new InvalidOperationException("Missing actual chronology collector."))
                .Read(Environment.ProcessId, invisible: true).GetAwaiter().GetResult();
            snapshotReadMs = Stopwatch.GetElapsedTime(snapshotReadStarted).TotalMilliseconds;
            File.WriteAllText(Path.Combine(".ci-results", "investigation",
                $"note-chronology-control-{Environment.ProcessId}-{Guid.NewGuid():N}.json"), chronology.Value.GetRawText());
            var captured = chronology.Value.GetProperty("events").EnumerateArray()
                .Select(row => row.Deserialize<NoteSaveObservation>()!).ToArray();
            var commits = captured.Where(row => row.Phase == "commit-end").ToArray();
            var submitted = captured.Where(row => row.Phase == "submitted").ToArray();
            if (!chronology.Value.GetProperty("complete").GetBoolean() || commits.Length == 0 ||
                commits.Any(commit => !commit.CoveredSubmission || !submitted.Any(request =>
                    request.SubmissionId == commit.SubmissionId && request.SubmittedGeneration == commit.SubmittedGeneration &&
                    request.Id == commit.Id && request.Owner == commit.Owner && request.Scope == commit.Scope &&
                    request.TitleSha256 == commit.TitleSha256 && request.WritingSha256 == commit.WritingSha256)) ||
                !captured.Any(row => row.Phase == "edit" && row.Id == note.Id &&
                    row.WritingSha256 == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix)))))
                throw new InvalidOperationException("Actual Commit did not bind its exact submitted generation and first request hash.");
            if ((mode == "pre-commit") != (commits[0].Timestamp > typingCompletedTimestamp))
                throw new InvalidOperationException("The actual Commit chronology did not distinguish the controlled first-write timing.");
        }
        var result = new
        {
            mode, nativeWindow = false, accepting = false, note.Id, owner = note.OwnerEmail, title = note.Title,
            requestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))),
            inputs, firstRequestMs, nominalIntervalMs = 250, durablePrefixAtMs = durablePrefixAt,
            acknowledgedAtMs = acknowledgedAt, typingCompletedMs = typingCompleted,
            committedDuringTyping = acknowledgedAt < typingCompleted, cleanButPending,
            queuedPosts = notifications.QueuedCount, finalIndependentlyVerified = true, trace,
            typingCompletedTimestamp, chronology, traceInitializationMs, snapshotReadMs
        };
        Console.WriteLine("NOTE-ACK-DISCRIMINATOR " + JsonSerializer.Serialize(result));
        var output = Path.GetFullPath(Path.Combine(".ci-results", "investigation", "note-acknowledgment"));
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, mode + "-" + Guid.NewGuid().ToString("N") + ".json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        ClosePublishedCompiledWindow(window);
        if (acknowledgedAt >= typingCompleted)
            throw new InvalidOperationException("NOTE-ACK-DISCRIMINATOR RED: unchanged acknowledgment was not observed during typing.");
    }

    private sealed class NoteProbeObservedFiles(NoteAcknowledgmentCommitBarrier barrier, INoteSaveObserver trace) : INoteSaveObserver
    {
        public NoteSaveObservation? CurrentNotification => trace.CurrentNotification;
        public void Observe(WorkspaceFileEffect effect) => barrier.Observe(effect);
        public void ObserveNoteSave(NoteSaveObservation observation) => trace.ObserveNoteSave(observation);
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            trace.ObservePhase(phase);
            barrier.ObservePhase(phase);
        }
    }

    public class NoteAcknowledgmentReturnBoundary : DispatchProxy
    {
        public IApplicationWorkflow Inner { get; set; } = null!;
        public Action? AfterSave { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod ?? throw new ArgumentNullException(nameof(targetMethod));
            object? result;
            try { result = method.Invoke(Inner, args); }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            if (method.Name == nameof(IApplicationWorkflow.SaveNoteDraft) && result is NoteDraft)
                AfterSave?.Invoke();
            return result;
        }
    }

    private sealed class NoteAcknowledgmentNotificationBoundary(SynchronizationContext inner) : SynchronizationContext
    {
        private readonly object gate = new();
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> pending = new();
        private bool held;
        internal bool Held { get { lock (gate) return held; } set { lock (gate) held = value; } }
        internal int QueuedCount { get; private set; }
        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (gate)
            {
                if (held)
                {
                    pending.Enqueue((callback, state));
                    return;
                }
            }
            inner.Post(callback, state);
        }
        public override void Send(SendOrPostCallback callback, object? state) => inner.Send(callback, state);
        internal void Release()
        {
            lock (gate)
            {
                held = false;
                QueuedCount = pending.Count;
            }
            while (pending.TryDequeue(out var work)) inner.Post(work.Callback, work.State);
        }
    }
}
