using System.IO;
using System.Reflection;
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
    private static void VerifyHostedAcknowledgmentContract(Type windowType, string root)
    {
        VerifyCommittedReceiptRefresh(windowType, root);
        VerifyRequestScopedNoteReceipt(windowType, root);
        var workspace = Path.Combine(root, "acknowledgment-workspace");
        var transport = Path.Combine(root, "acknowledgment-snapshots");
        using var barrier = new NoteAcknowledgmentCommitBarrier();
        using var store = ApplicationWorkflow.CreateFileBacked(fileObserver: barrier);
        if (!store.OpenWorkspace(workspace) ||
            !store.ApplyImport(store.PreviewImport("""
                {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000102",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
                """).Id))
            throw new InvalidOperationException(store.Status);
        var note = store.CreateTeamNote("owner@example.com", "Exact owner note", "# Before export")!;
        if (!store.ConfigureSynchronizationFolder(transport))
            throw new InvalidOperationException(store.Status);
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [store, (Func<Window, string?>)(_ => workspace)], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        Invoke("OpenSettingsButton");
        Invoke("OpenWorkspaceButton");
        PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
        var owner = model.ReportingRoots.Single();
        Control<TreeView>("PeopleList").RaiseEvent(
            new RoutedPropertyChangedEventArgs<object>(null!, owner, TreeView.SelectedItemChangedEvent));
        var surface = Control<UserControl>("TeamNotes");
        T Team<T>(string name) where T : FrameworkElement => (T)surface.FindName(name);
        Invoke("OpenSettingsButton");
        Invoke("SyncNowButton");
        PumpUntil(() => !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges);
        var afterExport = AutomationProperties.GetItemStatus(surface);
        if (!model.CanSafelyClose || afterExport != "Locally saved and published. Provider delivery elsewhere is unknown.")
            throw new InvalidOperationException("Real completed publication did not preserve its truthful local/synchronization feedback: " +
                $"local={model.LocalSave.Phase}/{model.LocalSave.Outcome}; retained={model.HasUnsavedNoteDraft(NoteScope.Team, note.Id)}; " +
                $"feedback='{afterExport}'; published={model.Synchronization.PublishedRevision == model.Synchronization.LocalRevision}.");
        Invoke("OpenSettingsButton");
        Team<TabControl>("Views").SelectedItem = Team<TabItem>("EditTab");
        var bodyPeer = UIElementAutomationPeer.CreatePeerForElement(Team<TextBox>("MarkdownEditor"))!;
        var body = (IValueProvider)bodyPeer.GetPattern(PatternInterface.Value)!;
        const string writing = "# Exact request across unseen pending transition";
        var previousReceipt = AutomationProperties.GetHelpText(surface);
        var heldObservation = new NoteCommitAcknowledgment(NoteScope.Team, note.Id, note.OwnerEmail, note.Title, writing, previousReceipt);
        var fastObservation = new NoteCommitAcknowledgment(NoteScope.Team, note.Id, note.OwnerEmail, note.Title, writing, previousReceipt);
        var afterPublication = new NoteCommitAcknowledgment(NoteScope.Team, note.Id, note.OwnerEmail, note.Title, writing, previousReceipt);
        NoteEditorFrame Frame() => new(AutomationProperties.GetHelpText(Team<TextBlock>("NoteHeading")),
            Team<TextBox>("NoteTitle").Text, body.Value, Team<TextBox>("MarkdownEditor").IsEnabled,
            Team<TabControl>("Views").SelectedItem == Team<TabItem>("EditTab"), false, false, 5,
            AcceptedWritingReceipt: AutomationProperties.GetHelpText(surface));
        string Feedback() => AutomationProperties.GetItemStatus(surface);
        barrier.Armed = true;
        try
        {
            body.SetValue(writing);
            PumpUntil(() => barrier.Entered.IsSet);
            if (heldObservation.Observe(Frame(), "owner@example.com", Feedback(), inputReturned: true))
                throw new InvalidOperationException("A previous scoped acknowledgment accepted the exact uncommitted new request.");
            using var unchanged = ApplicationWorkflow.CreateFileBacked();
            if (!unchanged.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                unchanged.GetTeamNotes(note.OwnerEmail).Single().Markdown != note.Markdown)
                throw new InvalidOperationException("The actual pre-Commit negative did not preserve original committed writing.");
        }
        finally { barrier.Armed = false; barrier.Release.Set(); }
        PumpUntil(() => model.CanSafelyClose && Feedback().Contains("saved locally", StringComparison.Ordinal));
        if (!fastObservation.Observe(Frame(), "owner@example.com", Feedback(), inputReturned: true) ||
            fastObservation.PendingObservedAt is not null)
            throw new InvalidOperationException("A genuinely committed exact request cannot require observation of a transient Pending state.");
        Invoke("OpenSettingsButton");
        Invoke("SyncNowButton");
        PumpUntil(() => !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges);
        Invoke("OpenSettingsButton");
        if (!afterPublication.Observe(Frame(), "owner@example.com", Feedback(), inputReturned: true) ||
            afterPublication.PendingObservedAt is not null)
            throw new InvalidOperationException("An exact durable request cannot lose its acknowledgment merely because legitimate publication feedback replaced the note-save phrase.");
        FinalNoteVerification.Verify(workspace, new(NoteScope.Team, note.Id, note.OwnerEmail,
            "different@example.com", note.Title, writing, writing));
        using (var early = ApplicationWorkflow.CreateFileBacked())
        {
            if (!early.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly))
                throw new InvalidOperationException(early.Status);
            var firstAckAt = fastObservation.AcknowledgmentObservedAt;
            var finalTitle = note.Title + " final generation";
            var finalWriting = writing + "\nThe legitimately later final generation.";
            var expected = new FinalNoteExpectation(NoteScope.Team, note.Id, note.OwnerEmail,
                "different@example.com", finalTitle, writing, finalWriting);
            var titlePeer = UIElementAutomationPeer.CreatePeerForElement(Team<TextBox>("NoteTitle"))!;
            var title = (IValueProvider)titlePeer.GetPattern(PatternInterface.Value)!;
            var successRecords = new List<double>();
            var readers = 0;
            var finalStarted = System.Diagnostics.Stopwatch.StartNew();
            bool FinalCheck()
            {
                if (finalStarted.Elapsed >= TimeSpan.FromSeconds(20))
                    throw new TimeoutException("The original final-note observation exceeded20 seconds.");
                return ObserveFinalRichNote(workspace, expected, Frame(),
                    () => AutomationProperties.GetItemStatus(window), () => Control<TextBlock>("Email").Text,
                    successRecords.Add, () => { readers++; return ApplicationWorkflow.CreateFileBacked(); });
            }
            barrier.Entered.Reset();
            barrier.Release.Reset();
            barrier.Armed = true;
            var heldReaders = 0;
            var pendingAtWorkCompletion = false;
            var readiness = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
                AutomationProperties.ItemStatusProperty, windowType)!;
            EventHandler completionCheck = (_, _) =>
            {
                if (!Team<TextBox>("MarkdownEditor").IsEnabled || AutomationProperties.GetItemStatus(window) != "Ready" ||
                    !barrier.Entered.IsSet || barrier.Release.IsSet) return;
                if (Frame().Title != finalTitle || Frame().Markdown != finalWriting || !Frame().Writable || !Frame().Editing ||
                    model.GetRetainedNoteDraft(NoteScope.Team, note.Id) is not { IsSaving: true } ||
                    early.BeginNoteDraft(NoteScope.Team, note.OwnerEmail, note.Id)?.Markdown != writing)
                    throw new InvalidOperationException("The actual work-completion callback did not retain latest usable UI over the held final generation.");
                if (FinalCheck() || FinalCheck() || successRecords.Count != 0)
                    throw new InvalidOperationException("The original final Await must remain pending without success while the actual later Commit is held.");
                heldReaders = readers;
                pendingAtWorkCompletion = true;
            };
            try
            {
                body.SetValue(finalWriting);
                title.SetValue(finalTitle);
                if (!barrier.Entered.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("The actual final generation did not reach its held Commit.");
                readiness.AddValueChanged(window, completionCheck);
                var browse = (Task<bool>)windowType.GetMethod("RunWorkflowAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .MakeGenericMethod(typeof(bool)).Invoke(window,
                        [(Func<bool>)(() => model.GetRelationships(note.OwnerEmail) is not null),
                            "Reading current owner while final writing is pending", false, false, false])!;
                PumpUntil(() => browse.IsCompleted);
                if (!browse.GetAwaiter().GetResult())
                    throw new InvalidOperationException("The real completed browsing operation did not retain the current owner.");
                if (!pendingAtWorkCompletion || heldReaders != 2)
                    throw new InvalidOperationException("Each pending final check must independently reopen real storage.");
            }
            finally
            {
                readiness.RemoveValueChanged(window, completionCheck);
                barrier.Armed = false;
                barrier.Release.Set();
            }
            var succeeded = false;
            PumpUntil(() => succeeded || (succeeded = FinalCheck()));
            if (successRecords.Count != 1 || readers <= heldReaders ||
                early.BeginNoteDraft(NoteScope.Team, note.OwnerEmail, note.Id)?.Markdown != writing ||
                firstAckAt != fastObservation.AcknowledgmentObservedAt)
                throw new InvalidOperationException("Final success must use fresh exact owner data once, without reusing the early reader or redating the first ACK.");
            Console.WriteLine("FINAL-NOTE-WAIT-CAUSAL " + System.Text.Json.JsonSerializer.Serialize(new
            {
                heldFinalCheckPending = true, heldReaders, finalReaders = readers, successRecords = successRecords.Count,
                staleEarlyReaderPreserved = true, firstAckUnchanged = true, elapsedMs = finalStarted.Elapsed.TotalMilliseconds,
                limitMs = 20000, nativeWindow = false
            }));
        }
        if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
            throw new InvalidOperationException("The acknowledgment contract cannot create a native window.");
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        PumpUntil(() => closed);
        Console.WriteLine("PASS: actual provider input cannot acknowledge before held Commit and exact durable success can be observed without Pending or a retired word order after real SyncNow. Publication feedback remains unchanged; exact owner/request independently reopened; no native UI.");
    }

    private static void VerifyCommittedReceiptRefresh(Type windowType, string root)
    {
        foreach (var scope in new[] { NoteScope.Person, NoteScope.Team })
        {
            var workspace = Path.Combine(root, "receipt-cache-" + scope);
            using var store = ApplicationWorkflow.CreateFileBacked();
            if (!store.OpenWorkspace(workspace) ||
                !store.ApplyImport(store.PreviewImport("""
                    {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000104",
                     "observedAt":"2026-11-01T17:00:00Z","people":[
                     {"email":"owner@example.com","displayName":"Owner","managerEmail":null},
                     {"email":"other@example.com","displayName":"Other","managerEmail":"owner@example.com"}]}
                    """).Id))
                throw new InvalidOperationException(store.Status);
            var first = store.SaveNoteDraft(store.BeginNoteDraft(scope, "owner@example.com")!,
                "Original title", "# Original committed writing")!;
            var other = store.SaveNoteDraft(store.BeginNoteDraft(scope, "other@example.com")!,
                first.Title, first.Markdown)!;
            var forwarded = DispatchProxy.Create<IApplicationWorkflow, HeldAcceptedNoteReturn>();
            var observed = (HeldAcceptedNoteReturn)(object)forwarded;
            using var entered = observed.Entered;
            using var release = observed.Release;
            observed.Inner = store;
            using var model = new WorkspaceViewModel(forwarded);
            var controlType = windowType.Assembly.GetType($"OrgExplorer.Desktop.{scope}NotesControl", throwOnError: true)!;
            var surface = (UserControl)Activator.CreateInstance(controlType)!;
            controlType.GetMethod("Attach")!.Invoke(surface, [model, (Action)(() => { })]);
            void Open(string? owner) => controlType.GetMethod("OpenPerson")!.Invoke(surface, [owner]);
            void Refresh() => controlType.GetMethod("RefreshExternalWorkspace")!.Invoke(surface, null);
            void AssertReceipt(NoteDraft? expected)
            {
                if (AutomationProperties.GetHelpText(surface) != (expected?.AcceptedWritingFingerprint ?? ""))
                    throw new InvalidOperationException($"{scope} receipt survived a changed writing, owner, note or empty context.");
            }
            void AssertCached()
            {
                var captures = observed.NoteBaseCaptures;
                for (var index = 0; index < 4; index++) Refresh();
                if (observed.NoteBaseCaptures != captures)
                    throw new InvalidOperationException($"{scope} unchanged committed refresh recaptured its immutable base.");
            }
            Open(first.OwnerEmail);
            AssertReceipt(first);
            AssertCached();
            first = store.SaveNoteDraft(first, "Changed title", first.Markdown)!;
            Refresh();
            AssertReceipt(first);
            AssertCached();
            first = store.SaveNoteDraft(first, first.Title, "# Changed committed writing")!;
            Refresh();
            AssertReceipt(first);
            AssertCached();
            Open(other.OwnerEmail);
            AssertReceipt(other);
            Open(null);
            AssertReceipt(null);
            Open(first.OwnerEmail);
            AssertReceipt(first);
            var second = store.SaveNoteDraft(store.BeginNoteDraft(scope, first.OwnerEmail)!,
                first.Title, first.Markdown)!;
            controlType.GetMethod("OpenNote")!.Invoke(surface, [second.Id]);
            AssertReceipt(second);
            AssertCached();
            var beforeReopen = observed.NoteBaseCaptures;
            if (!model.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                !model.OpenOwnedNotes(scope, first.OwnerEmail) || !model.OpenOwnedNote(scope, second.Id))
                throw new InvalidOperationException(model.Status);
            Refresh();
            AssertReceipt(second);
            if (observed.NoteBaseCaptures == beforeReopen)
                throw new InvalidOperationException("Reopening the same Workspace reused the previous presentation receipt lifetime.");
            AssertCached();
            model.UpdateNoteDraft(scope, second.Id, "", "# Rejected newer writing");
            PumpUntil(() => model.GetRetainedNoteDraft(scope, second.Id)?.Error is not null);
            Refresh();
            AssertReceipt(null);
            model.DiscardUnsavedChanges(second.Id);
            Refresh();
            AssertReceipt(second);
            AssertCached();
            using var independent = ApplicationWorkflow.CreateFileBacked();
            if (!independent.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                independent.BeginNoteDraft(scope, first.OwnerEmail, first.Id)?.AcceptedWritingFingerprint != first.AcceptedWritingFingerprint ||
                independent.BeginNoteDraft(scope, first.OwnerEmail, second.Id)?.AcceptedWritingFingerprint != second.AcceptedWritingFingerprint ||
                independent.BeginNoteDraft(scope, other.OwnerEmail, other.Id)?.AcceptedWritingFingerprint != other.AcceptedWritingFingerprint ||
                surface.IsVisible || PresentationSource.FromVisual(surface) is not null)
                throw new InvalidOperationException("Receipt refresh must preserve independently reopened owner writing without native UI.");
            Console.WriteLine($"PASS: {scope} committed receipt is reused only for unchanged writing in the same presentation/Workspace lifetime; title/body/owner/note/empty/reopen invalidation independently verified.");
        }
    }

    private static void VerifyRequestScopedNoteReceipt(Type windowType, string root)
    {
        foreach (var scope in new[] { NoteScope.Person, NoteScope.Team })
        foreach (var delivery in new[] { "ordinary", "accepted-return", "queued-notification" })
        {
            var workspace = Path.Combine(root, "request-receipt-" + scope + "-" + delivery);
            using var barrier = new SequentialNoteCommitBarrier();
            using var notifications = new HeldNoteNotifications(SynchronizationContext.Current!);
            using var store = ApplicationWorkflow.CreateFileBacked(fileObserver: barrier);
            if (!store.OpenWorkspace(workspace) ||
                !store.ApplyImport(store.PreviewImport("""
                    {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000103",
                     "observedAt":"2026-11-01T17:00:00Z","people":[
                     {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
                    """).Id))
                throw new InvalidOperationException(store.Status);
            var createdId = scope == NoteScope.Person
                ? store.CreatePersonNote("owner@example.com", "Receipt title", "# Original")!.Id
                : store.CreateTeamNote("owner@example.com", "Receipt title", "# Original")!.Id;
            var note = store.BeginNoteDraft(scope, "owner@example.com", createdId)!;
            var forwarded = DispatchProxy.Create<IApplicationWorkflow, HeldAcceptedNoteReturn>();
            var acceptedReturn = (HeldAcceptedNoteReturn)(object)forwarded;
            using var returnEntered = acceptedReturn.Entered;
            using var returnRelease = acceptedReturn.Release;
            acceptedReturn.Inner = store;
            var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [forwarded, (Func<Window, string?>)(_ => workspace)], null)!;
            T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
            PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
            Control<TreeView>("PeopleList").RaiseEvent(new RoutedPropertyChangedEventArgs<object>(
                null!, model.ReportingRoots.Single(), TreeView.SelectedItemChangedEvent));
            var surface = Control<UserControl>(scope + "Notes");
            T Note<T>(string name) where T : FrameworkElement => (T)surface.FindName(name);
            Note<TabControl>("Views").SelectedItem = Note<TabItem>("EditTab");
            var body = (IValueProvider)UIElementAutomationPeer.CreatePeerForElement(Note<TextBox>("MarkdownEditor"))!
                .GetPattern(PatternInterface.Value)!;
            var captures = acceptedReturn.NoteBaseCaptures;
            var committedReceipt = AutomationProperties.GetHelpText(surface);
            for (var refresh = 0; refresh < 4; refresh++)
                surface.GetType().GetMethod("RefreshExternalWorkspace")!.Invoke(surface, null);
            if (acceptedReturn.NoteBaseCaptures != captures ||
                AutomationProperties.GetHelpText(surface) != committedReceipt ||
                committedReceipt != note.AcceptedWritingFingerprint)
                throw new InvalidOperationException("Unchanged committed note refresh recaptured and rehashed its accepted writing.");
            const string prefix = "# First accepted request";
            const string final = "# First accepted request\nNewer pending writing";
            var acknowledgment = new NoteCommitAcknowledgment(scope, note.Id, note.OwnerEmail, note.Title, prefix,
                AutomationProperties.GetHelpText(surface));
            NoteEditorFrame Frame() => new(AutomationProperties.GetHelpText(Note<TextBlock>("NoteHeading")),
                Note<TextBox>("NoteTitle").Text, body.Value, Note<TextBox>("MarkdownEditor").IsEnabled,
                Note<TabControl>("Views").SelectedItem == Note<TabItem>("EditTab"), false, false, 5,
                AcceptedWritingReceipt: AutomationProperties.GetHelpText(surface));
            string Feedback() => AutomationProperties.GetItemStatus(surface);
            barrier.Armed = true;
            acceptedReturn.Armed = delivery == "accepted-return";
            try
            {
                var context = SynchronizationContext.Current;
                try
                {
                    if (delivery == "queued-notification") SynchronizationContext.SetSynchronizationContext(notifications);
                    body.SetValue(prefix);
                }
                finally { SynchronizationContext.SetSynchronizationContext(context); }
                PumpUntil(() => barrier.Entered[0].IsSet);
                body.SetValue(final);
                if (acknowledgment.Observe(Frame(), note.OwnerEmail, Feedback(), inputReturned: true))
                    throw new InvalidOperationException("Optimistic newer writing acknowledged before the first real Commit.");
                using (var original = ApplicationWorkflow.CreateFileBacked())
                {
                    if (!original.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                        original.BeginNoteDraft(scope, note.OwnerEmail, note.Id)?.Markdown != "# Original")
                        throw new InvalidOperationException("The first held Commit did not retain original durable writing.");
                }
                barrier.Release[0].Set();
                if (delivery == "accepted-return")
                {
                    PumpUntil(() => acceptedReturn.Entered.IsSet);
                    if (acknowledgment.Observe(Frame(), note.OwnerEmail, Feedback(), inputReturned: true))
                        throw new InvalidOperationException("A committed but undelivered public SaveNoteDraft return acknowledged.");
                    using var committed = ApplicationWorkflow.CreateFileBacked();
                    if (!committed.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                        committed.BeginNoteDraft(scope, note.OwnerEmail, note.Id)?.Markdown != prefix)
                        throw new InvalidOperationException("The held accepted return must already have real committed writing.");
                    acceptedReturn.Release.Set();
                }
                if (delivery == "queued-notification")
                {
                    PumpUntil(() => barrier.Entered[1].IsSet &&
                        model.GetRetainedNoteDraft(scope, note.Id)?.Basis.Markdown == prefix);
                    if (acknowledgment.Observe(Frame(), note.OwnerEmail, Feedback(), inputReturned: true))
                        throw new InvalidOperationException("A queued, undelivered native receipt acknowledged the accepted model base.");
                    notifications.Release();
                }
                PumpUntil(() => barrier.Entered[1].IsSet &&
                    model.GetRetainedNoteDraft(scope, note.Id)?.Basis.Markdown == prefix &&
                    !string.IsNullOrEmpty(AutomationProperties.GetHelpText(surface)) &&
                    AutomationProperties.GetHelpText(surface) != note.AcceptedWritingFingerprint);
                if (model.GetRetainedNoteDraft(scope, note.Id) is not { IsSaving: true, Error: null, Markdown: final } ||
                    model.CanSafelyClose || !Feedback().StartsWith("Pending private note edits", StringComparison.Ordinal))
                    throw new InvalidOperationException("The accepted first base must retain truthful newer Pending writing.");
                if (!acknowledgment.Observe(Frame(), note.OwnerEmail, Feedback(), inputReturned: true))
                    throw new InvalidOperationException("The first accepted request was masked by a genuinely newer Pending generation: " +
                        $"{Frame()}; expected={NoteDraft.WritingFingerprint(scope, note.Id, note.OwnerEmail, note.Title, prefix)}; feedback={Feedback()}.");
                var actual = Frame();
                var invalid = new[]
                {
                    actual with { AcceptedWritingReceipt = null },
                    actual with { AcceptedWritingReceipt = "malformed" },
                    actual with { AcceptedWritingReceipt = note.AcceptedWritingFingerprint },
                    actual with { Identity = Guid.NewGuid().ToString() },
                    actual with { Title = "Wrong title" },
                    actual with { Markdown = "# Not the captured writing" },
                    actual with { Writable = false },
                    actual with { AcceptedWritingReceipt = NoteDraft.WritingFingerprint(
                        scope == NoteScope.Person ? NoteScope.Team : NoteScope.Person, note.Id, note.OwnerEmail, note.Title, prefix) },
                    actual with { AcceptedWritingReceipt = NoteDraft.WritingFingerprint(
                        scope, note.Id, "different@example.com", note.Title, prefix) },
                    actual with { AcceptedWritingReceipt = NoteDraft.WritingFingerprint(
                        scope, note.Id, note.OwnerEmail, note.Title, final) }
                };
                foreach (var rejected in invalid)
                    if (acknowledgment.Observe(rejected, note.OwnerEmail, Feedback(), inputReturned: true))
                        throw new InvalidOperationException("Missing, stale, wrong-identity or unsubmitted writing accepted a native receipt.");
                var stale = new NoteCommitAcknowledgment(scope, note.Id, note.OwnerEmail, note.Title, prefix,
                    actual.AcceptedWritingReceipt);
                if (stale.Observe(actual, note.OwnerEmail, Feedback(), inputReturned: true) ||
                    acknowledgment.Observe(actual, "different@example.com", Feedback(), inputReturned: true) ||
                    acknowledgment.Observe(actual, note.OwnerEmail, Feedback(), inputReturned: false) ||
                    acknowledgment.Observe(actual, note.OwnerEmail, "Local save failed; changes are NOT saved locally.", inputReturned: true))
                    throw new InvalidOperationException("Stale reuse, wrong owner, unreturned input or failure feedback acknowledged.");
                using var accepted = ApplicationWorkflow.CreateFileBacked();
                if (!accepted.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                    accepted.BeginNoteDraft(scope, note.OwnerEmail, note.Id)?.Markdown != prefix)
                    throw new InvalidOperationException("The receipt must cover only the independently committed first writing.");
            }
            finally
            {
                barrier.Armed = false;
                acceptedReturn.Release.Set();
                notifications.Release();
                foreach (var release in barrier.Release) release.Set();
            }
            PumpUntil(() => model.CanSafelyClose);
            FinalNoteVerification.Verify(workspace, new(scope, note.Id, note.OwnerEmail,
                "different@example.com", note.Title, prefix, final));
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("The receipt regression must remain invisible.");
            Note<Button>("NewButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var newId = model.GetOwnedNotesView(scope).SelectedNote!.Id;
            if (model.GetRetainedNoteDraft(scope, newId)?.Basis.AcceptedWritingFingerprint is not null ||
                AutomationProperties.GetHelpText(surface) != "")
                throw new InvalidOperationException("An unsaved creation exposed an accepted-writing receipt.");
            Note<TextBox>("NoteTitle").Text = "";
            body.SetValue("# Failed first save");
            PumpUntil(() => model.GetRetainedNoteDraft(scope, newId)?.Error is not null);
            var failed = new NoteCommitAcknowledgment(scope, newId, note.OwnerEmail, "", "# Failed first save", "");
            if (AutomationProperties.GetHelpText(surface) != "" ||
                failed.Observe(Frame(), note.OwnerEmail, Feedback(), inputReturned: true))
                throw new InvalidOperationException("A failed first save exposed or accepted a receipt.");
            model.DiscardUnsavedChanges(newId);
            window.Close();
            Console.WriteLine($"PASS: {scope}/{delivery} first accepted request over held newer Pending; pre-Commit/delivery/provenance/failure refusals and exact independent final reopen retained.");
        }
    }

    public class HeldAcceptedNoteReturn : DispatchProxy
    {
        internal IApplicationWorkflow Inner = null!;
        internal bool Armed;
        internal int NoteBaseCaptures;
        internal ManualResetEventSlim Entered { get; } = new();
        internal ManualResetEventSlim Release { get; } = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IApplicationWorkflow.BeginNoteDraft))
                Interlocked.Increment(ref NoteBaseCaptures);
            object? result;
            try { result = method!.Invoke(Inner, args); }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
            if (Armed && method.Name == nameof(IApplicationWorkflow.SaveNoteDraft) && result is NoteDraft)
            {
                Armed = false;
                Entered.Set();
                Release.Wait();
            }
            return result;
        }
    }

    private sealed class HeldNoteNotifications(SynchronizationContext inner) : SynchronizationContext, IDisposable
    {
        private readonly object gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> queued = new();
        private bool released;
        public override void Send(SendOrPostCallback callback, object? state) => inner.Send(callback, state);
        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (gate)
            {
                if (!released) { queued.Enqueue((callback, state)); return; }
            }
            inner.Post(callback, state);
        }
        internal void Release()
        {
            lock (gate)
            {
                released = true;
                while (queued.TryDequeue(out var item)) inner.Post(item.Callback, item.State);
            }
        }
        public void Dispose() => Release();
    }

    private sealed class SequentialNoteCommitBarrier : IWorkspaceFileObserver, IDisposable
    {
        internal bool Armed;
        private int commits;
        internal ManualResetEventSlim[] Entered { get; } = [new(), new()];
        internal ManualResetEventSlim[] Release { get; } = [new(), new()];
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (!Armed || phase.Name != "local-sqlite-commit" || phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            var index = Interlocked.Increment(ref commits) - 1;
            if (index >= Entered.Length) return;
            Entered[index].Set();
            Release[index].Wait();
        }
        public void Dispose()
        {
            foreach (var release in Release) { release.Set(); release.Dispose(); }
            foreach (var entered in Entered) entered.Dispose();
        }
    }
}
