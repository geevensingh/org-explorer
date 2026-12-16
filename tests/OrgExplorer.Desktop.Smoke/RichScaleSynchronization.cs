using Microsoft.Extensions.Time.Testing;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private sealed class AutomaticSnapshotPublicationGate(Func<bool> hold, Action entered, Func<bool> released,
        Action? ended = null) : IWorkspaceFilePublisher
    {
        public void Publish(string staged, string destination, string? backup,
            WorkspaceFilePublicationMode mode = WorkspaceFilePublicationMode.Automatic)
        {
            if (!destination.EndsWith(".oesnapshot", StringComparison.Ordinal) || !hold())
            {
                new WorkspaceFilePublisher().Publish(staged, destination, backup, mode);
                return;
            }
            entered();
            try
            {
                if (!released()) throw new IOException("Owned automatic snapshot publication was not released.");
                new WorkspaceFilePublisher().Publish(staged, destination, backup, mode);
            }
            finally { ended?.Invoke(); }
        }
    }

    private static int RunRichScaleSnapshotFixture(string[] args)
    {
        if (args.Length != 11 || args[0] != "--rich-scale-snapshot-fixture" ||
            !Path.GetFullPath(args[2]).Contains(
                Path.DirectorySeparatorChar + ".test-workspaces" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("The rich scale snapshot host requires its owned isolated test Workspace.");
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        using var advance = EventWaitHandle.OpenExisting(args[3]);
        using var hold = EventWaitHandle.OpenExisting(args[4]);
        using var entered = EventWaitHandle.OpenExisting(args[5]);
        using var release = EventWaitHandle.OpenExisting(args[6]);
        using var ended = EventWaitHandle.OpenExisting(args[7]);
        using var profileHold = EventWaitHandle.OpenExisting(args[8]);
        using var profileEntered = EventWaitHandle.OpenExisting(args[9]);
        using var profileRelease = EventWaitHandle.OpenExisting(args[10]);
        var clock = new FakeTimeProvider();
        var registration = ThreadPool.RegisterWaitForSingleObject(advance,
            (_, _) => clock.Advance(TimeSpan.FromSeconds(60)), null, Timeout.Infinite, false);
        var assemblyPath = Path.ChangeExtension(Path.GetFullPath(args[1]), ".dll");
        var resolver = new AssemblyDependencyResolver(assemblyPath);
        Assembly? Resolve(AssemblyLoadContext context, AssemblyName name) =>
            resolver.ResolveAssemblyToPath(name) is { } path ? context.LoadFromAssemblyPath(path) : null;
        AssemblyLoadContext.Default.Resolving += Resolve;
        try
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
            var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var publisher = new AutomaticSnapshotPublicationGate(() => hold.WaitOne(0), () => entered.Set(),
                () => WaitForRichScaleSnapshotRelease(release), () => ended.Set());
            var window = (Window)Activator.CreateInstance(assembly.GetType("OrgExplorer.Desktop.MainWindow", true)!,
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                [ApplicationWorkflow.CreateFileBacked(filePublisher: publisher,
                    fileObserver: new RichScaleCommitBoundary(profileHold, profileEntered, profileRelease)),
                 (Func<Window, string?>)(_ => args[2]), (Action<string>)(_ => { }), clock], null)!;
            application.Run(window);
            return 0;
        }
        finally
        {
            registration.Unregister(null);
            AssemblyLoadContext.Default.Resolving -= Resolve;
        }
    }

    private static bool WaitForRichScaleSnapshotRelease(EventWaitHandle release)
    {
        if (!DateTimeOffset.TryParseExact(Environment.GetEnvironmentVariable("SCALE_DEADLINE_AT"),
            "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var deadline))
            throw new FormatException("The rich snapshot host requires its original whole-suite deadline.");
        var remaining = deadline - DateTimeOffset.UtcNow;
        return remaining > TimeSpan.Zero && release.WaitOne(remaining);
    }

    private sealed class RichScaleCommitBoundary(EventWaitHandle hold, EventWaitHandle entered,
        EventWaitHandle release) : IWorkspaceFileObserver
    {
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-commit" || phase.Kind != WorkspaceStoragePhaseKind.Begin || !hold.WaitOne(0)) return;
            entered.Set();
            if (!release.WaitOne(TimeSpan.FromSeconds(180)))
                throw new IOException("The owned rich-profile transaction was not released.");
        }
    }

    private static void SelectRichNoteReport(AutomationElement window)
    {
        Set(window, "SearchQuery", "handle01000");
        AwaitScale(() => Find(window, "SearchCount").Current.Name.Contains("People found: 1 "));
        SelectScaleResult(window);
        AwaitScale(() => CurrentPersonEmail(window) == ScaleFixture.Target && Value(window, "SearchQuery") == "");
        EnsurePeopleBrowsing(window);
    }

    private static void RunRichBackgroundExport(string executable, ScaleFixture fixture)
    {
        Guid exportedRevision;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly) ||
                !seed.EditFavorite(ScaleFixture.Email(11), true))
                throw new InvalidOperationException(seed.Status);
            exportedRevision = seed.Synchronization.LocalRevision!.Value;
            ScaleFixture.RequireRichPopulation(seed, additionalPersonNotes: 1, additionalTeamNotes: 20);
        }
        var token = Guid.NewGuid().ToString("N");
        var names = new[] { @"Local\OrgExplorer-rich-tick-" + token, @"Local\OrgExplorer-rich-hold-" + token,
            @"Local\OrgExplorer-rich-entered-" + token, @"Local\OrgExplorer-rich-release-" + token,
            @"Local\OrgExplorer-rich-ended-" + token, @"Local\OrgExplorer-rich-profile-hold-" + token,
            @"Local\OrgExplorer-rich-profile-entered-" + token, @"Local\OrgExplorer-rich-profile-release-" + token };
        using var advance = new EventWaitHandle(false, EventResetMode.AutoReset, names[0]);
        using var hold = new EventWaitHandle(false, EventResetMode.ManualReset, names[1]);
        using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, names[2]);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, names[3]);
        using var ended = new EventWaitHandle(false, EventResetMode.ManualReset, names[4]);
        using var profileHold = new EventWaitHandle(false, EventResetMode.ManualReset, names[5]);
        using var profileEntered = new EventWaitHandle(false, EventResetMode.ManualReset, names[6]);
        using var profileRelease = new EventWaitHandle(false, EventResetMode.ManualReset, names[7]);
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(Program).Assembly.Location, "--rich-scale-snapshot-fixture",
            Path.GetFullPath(executable), fixture.Workspace }.Concat(names)) start.ArgumentList.Add(argument);
        var productHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable)));
        var assemblyHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.ChangeExtension(executable, ".dll"))));
        var remembered = ReadSmokeWorkspacePreferences();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The owned rich export host did not start.");
        string? hostExecutable = null, hostHash = null;
        Guid? latestRevision = null;
        string? pendingArtifactHash = null;
        string? heldProfileHash = null, heldProfilePhotoHash = null;
        long? admittedAt = null, localWritingVerifiedAt = null, releasedAt = null;
        long? profileAdmittedAt = null, profileBrowsedAt = null;
        void RequireHeld()
        {
            if (!entered.WaitOne(0) || ended.WaitOne(0) || release.WaitOne(0) || !hold.WaitOne(0))
                throw new InvalidOperationException("The same actual complete-snapshot export did not remain held during rich native editing/navigation.");
        }
        void RequireProfileHeld()
        {
            if (!profileEntered.WaitOne(0) || profileRelease.WaitOne(0) || !profileHold.WaitOne(0))
                throw new InvalidOperationException("The same actual rich profile transaction did not remain held before Commit.");
        }
        AutomaticHostLifecycle.Run(process, () =>
        {
            var window = Window(process, allowOpening: true);
            hostExecutable = process.MainModule!.FileName;
            hostHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(hostExecutable)));
            AwaitRememberedWorkspace(window, fixture.Workspace, remembered, AwaitScale);
            SelectRichNoteReport(window);
            ScaleFixture.Measure("UI-profile-mutation", () =>
            {
                PersonProfile originalProfile;
                using (var baseline = ApplicationWorkflow.CreateFileBacked())
                {
                    if (!baseline.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly))
                        throw new InvalidOperationException(baseline.Status);
                    originalProfile = baseline.GetRelationships(ScaleFixture.Target)!.Person;
                    heldProfileHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(originalProfile)));
                    heldProfilePhotoHash = Convert.ToHexString(SHA256.HashData(baseline.GetPhoto(ScaleFixture.Target)!.Bytes.Span));
                }
                BeginProfileEditing(window);
                Set(window, "OfficeNumber", "0009U");
                profileHold.Set();
                ClickScale(window, "SaveProfile");
                if (!profileEntered.WaitOne(TimeSpan.FromSeconds(180)))
                    throw new TimeoutException("The real full-population profile did not reach its actual SQLite Commit.");
                profileAdmittedAt = Stopwatch.GetTimestamp();
                RequireProfileHeld();
                ClickScale(window, "OpenSettings");
                AwaitScale(() => !Find(window, "SettingsTitle").Current.IsOffscreen &&
                    !Find(window, "WorkspacePath").Current.IsOffscreen);
                ClickScale(window, "OpenSettings");
                ClickScale(window, "NavigateManager");
                AwaitScale(() => CurrentPersonEmail(window) == ScaleFixture.Email(11));
                RequireProfileHeld();
                using (var original = ApplicationWorkflow.CreateFileBacked())
                    if (!original.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly) ||
                        original.GetRelationships(ScaleFixture.Target)!.Person != originalProfile ||
                        originalProfile.OfficeNumber != "new-1000B" ||
                        Convert.ToHexString(SHA256.HashData(original.GetPhoto(ScaleFixture.Target)!.Bytes.Span)) != heldProfilePhotoHash)
                        throw new InvalidOperationException("The held profile was prematurely reported committed.");
                RequireProfileHeld();
                profileBrowsedAt = Stopwatch.GetTimestamp();
                profileHold.Reset();
                profileRelease.Set();
                AwaitScale(() => Activity(window) == "Ready");
                using var saved = ApplicationWorkflow.CreateFileBacked();
                if (!saved.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly) ||
                    saved.GetRelationships(ScaleFixture.Target)!.Person != originalProfile with { OfficeNumber = "0009U" } ||
                    saved.GetPhoto(ScaleFixture.Target) is not { Width: 128, Height: 128 } photo ||
                    Convert.ToHexString(SHA256.HashData(photo.Bytes.Span)) != heldProfilePhotoHash)
                    throw new InvalidOperationException("The original profile did not commit exactly after release.");
                exportedRevision = saved.Synchronization.LocalRevision!.Value;
            });
            SelectRichNoteReport(window);
            SetSettingsVisible(window, true, AwaitScale);
            hold.Set();
            advance.Set();
            if (!entered.WaitOne(TimeSpan.FromSeconds(180)))
                throw new TimeoutException("The full rich periodic export did not reach actual snapshot publication.");
            admittedAt = Stopwatch.GetTimestamp();
            RequireHeld();
            AwaitScale(() => Find(window, "SynchronizationStatus").Current.Name.Contains("Publishing a complete local version."));
            var pending = Directory.GetFiles(fixture.SynchronizationFolder, "*.pending").Single();
            var pendingBytes = File.ReadAllBytes(pending);
            pendingArtifactHash = Convert.ToHexString(SHA256.HashData(pendingBytes));
            using (var envelope = JsonDocument.Parse(pendingBytes))
            using (var content = JsonDocument.Parse(envelope.RootElement.GetProperty("content").GetBytesFromBase64()))
                if (content.RootElement.GetProperty("revision").GetGuid() != exportedRevision)
                    throw new InvalidOperationException("The held rich export did not contain the actual prior local revision.");
            CaptureVisualEvidence(window, "sqlite-rich-background-export-pending");
            SetSettingsVisible(window, false, AwaitScale);
            RunLocalNoteAutosaveJourney(window, fixture.Workspace, fixture, executable, "background-export", RequireHeld);
            SelectRichNoteReport(window);
            RunRichProfileLatency(window, fixture, executable, "background-export", RequireHeld);
            RequireHeld();
            using (var reading = ApplicationWorkflow.CreateFileBacked())
            {
                if (!reading.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly))
                    throw new InvalidOperationException(reading.Status);
                ScaleFixture.RequireRichPopulation(reading, additionalPersonNotes: 2, additionalTeamNotes: 40);
                latestRevision = reading.Synchronization.LocalRevision;
                if (latestRevision == exportedRevision || !reading.Synchronization.HasUnpublishedChanges)
                    throw new InvalidOperationException("Rich native writing was not independently committed during the held older export.");
            }
            localWritingVerifiedAt = Stopwatch.GetTimestamp();
            if (pendingArtifactHash != Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pending))))
                throw new InvalidOperationException("The older full export changed while independent local edits committed.");
            hold.Reset();
            releasedAt = Stopwatch.GetTimestamp();
            release.Set();
            AwaitScale(() => ended.WaitOne(0));
            SetSettingsVisible(window, true, AwaitScale);
            AwaitScale(() => Find(window, "SyncNow").Current.IsEnabled);
            using (var reading = ApplicationWorkflow.CreateFileBacked())
                if (!reading.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly) ||
                    reading.Synchronization.PublishedRevision != exportedRevision ||
                    reading.Synchronization.LocalRevision != latestRevision || !reading.Synchronization.HasUnpublishedChanges)
                    throw new InvalidOperationException("An older rich export falsely acknowledged later native writing.");
            ClickScale(window, "SyncNow");
            AwaitScale(() => Find(window, "SyncNow").Current.IsEnabled &&
                Find(window, "SynchronizationStatus").Current.Name.Contains("Locally saved and published."));
            using (var reading = ApplicationWorkflow.CreateFileBacked())
                if (!reading.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly) ||
                    reading.Synchronization.LocalRevision != latestRevision ||
                    reading.Synchronization.PublishedRevision != latestRevision)
                    throw new InvalidOperationException("Sync now did not publish the exact later rich local revision.");
            CaptureVisualEvidence(window, "sqlite-rich-background-export-latest-published");
            SetSettingsVisible(window, false, AwaitScale);
            Close(process);
        }, failure =>
        {
            var evidence = Path.Combine(Path.GetDirectoryName(diagnostics)!,
                Path.GetFileNameWithoutExtension(diagnostics) + "-sqlite-rich-export-lifecycle.json");
            if (File.Exists(evidence)) throw new IOException("Rich export evidence must not overwrite an earlier observation.");
            File.WriteAllText(evidence, JsonSerializer.Serialize(new
            {
                schemaVersion = 1, revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                productExecutable = Path.GetFullPath(executable), productExeSha256 = productHash,
                productAssemblySha256 = assemblyHash, hostExecutable, hostExecutableSha256 = hostHash,
                processId = process.Id, environment = new { os = Environment.OSVersion.ToString(),
                    processors = Environment.ProcessorCount, runtime = Environment.Version.ToString() },
                outcome = failure is null ? "Passed" : "Failed", error = failure?.Message,
                scope = "Actual compiled product MainWindow in an owned hosted WPF process at full rich scale. Only the public 60-second TimeProvider and external immutable snapshot publication are controlled. Normal-executable latency is separately measured in the same scenario.",
                timestampFrequency = Stopwatch.Frequency, profileAdmittedAt, profileBrowsedAt,
                admittedAt, localWritingVerifiedAt, releasedAt,
                exportedRevision, latestRevision, pendingArtifactHash, heldProfileHash, heldProfilePhotoHash,
                latencyEvidence = Path.GetFileNameWithoutExtension(diagnostics) + "-sqlite-note-latency-rich-background-export.json",
                providerDelivery = "Unknown; publication is not delivery elsewhere.",
                completion = "Written after normal process exit or original failure; require both rich latency artifacts and complete terminal scenario/suite results."
            }, new JsonSerializerOptions { WriteIndented = true }));
        }, () => { profileHold.Reset(); profileRelease.Set(); hold.Reset(); release.Set(); },
            failure => File.AppendAllText(diagnostics, $"Rich export host abnormal exit; pid={process.Id}; primary={failure}{Environment.NewLine}"),
            Console.Error.WriteLine, Console.Out.WriteLine);
    }

    private static void RunRichProfileLatency(AutomationElement window, ScaleFixture fixture, string executable,
        string phase = "normal-executable", Action? requireHeldExport = null)
    {
        PersonProfile expected;
        string photoHash;
        object workload;
        using (var original = ApplicationWorkflow.CreateFileBacked())
        {
            if (!original.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly))
                throw new InvalidOperationException(original.Status);
            workload = ScaleFixture.RequireRichPopulation(original, additionalPersonNotes: 2, additionalTeamNotes: 40);
            expected = original.GetRelationships(ScaleFixture.Target)!.Person;
            photoHash = Convert.ToHexString(SHA256.HashData(original.GetPhoto(ScaleFixture.Target)!.Bytes.Span));
        }
        var samples = new List<double>();
        var verificationMs = new List<double>();
        var email = Find(window, "Email");
        var value = Find(window, "OfficeNumberValue");
        var edit = Find(window, "EditProfile");
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        for (var sample = 0; sample < 21; sample++)
        {
            requireHeldExport?.Invoke();
            BeginProfileEditing(window);
            var requestedValue = sample == 20 ? "0009U" : $"native-{sample:D2}";
            Set(window, "OfficeNumber", requestedValue);
            var profileInput = Find(window, "DirectoryNameEditor");
            if (profileInput.Current.IsOffscreen || CurrentPersonEmail(window) != ScaleFixture.Target)
                throw new InvalidOperationException("The rich profile sample did not begin with its actual owner/editor.");
            var save = ControlReadiness.AwaitPattern(() => Find(window, "SaveProfile"),
                control => control.Current.IsEnabled,
                control => (InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern), AwaitScale);
            var request = Stopwatch.StartNew();
            save.Invoke();
            ObserveNoteLatency(() =>
            {
                var current = value.GetUpdatedCache(cache).Cached;
                if (current.Name != requestedValue || current.IsOffscreen) return false;
                var identity = email.GetUpdatedCache(cache).Cached;
                var entry = edit.GetUpdatedCache(cache).Cached;
                return identity.Name == ScaleFixture.Target && !identity.IsOffscreen &&
                    entry.IsEnabled && !entry.IsOffscreen && profileInput.Current.IsOffscreen && Activity(window) == "Ready";
            });
            samples.Add(request.Elapsed.TotalMilliseconds);
            requireHeldExport?.Invoke();
            expected = expected with { OfficeNumber = requestedValue };
            var verification = Stopwatch.StartNew();
            using var reopened = ApplicationWorkflow.CreateFileBacked();
            if (!reopened.OpenWorkspace(fixture.Workspace, WorkspaceOpenMode.ExistingOnly) ||
                reopened.GetRelationships(ScaleFixture.Target)!.Person != expected ||
                reopened.GetPhoto(ScaleFixture.Target) is not { Width: 128, Height: 128 } photo ||
                Convert.ToHexString(SHA256.HashData(photo.Bytes.Span)) != photoHash)
                throw new InvalidOperationException("The rich native profile acknowledgment was not backed by its exact complete owner/profile/photo.");
            verificationMs.Add(verification.Elapsed.TotalMilliseconds);
        }
        var p95 = samples.Order().ElementAt((int)Math.Ceiling(samples.Count * .95) - 1);
        const int profileGoalMs = 1000;
        const int profileCeilingMs = 1500;
        using var process = Process.GetProcessById(window.Current.ProcessId);
        var evidence = Path.Combine(Path.GetDirectoryName(diagnostics)!,
            Path.GetFileNameWithoutExtension(diagnostics) + "-sqlite-rich-profile-latency-" + phase + ".json");
        if (File.Exists(evidence)) throw new IOException("Rich profile evidence must not overwrite an earlier observation.");
        File.WriteAllText(evidence, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            processId = process.Id, hostExecutable = process.MainModule!.FileName, phase, workload,
            hostExecutableSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(process.MainModule!.FileName))),
            productExecutable = Path.GetFullPath(executable),
            productExeSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable))),
            productAssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.ChangeExtension(executable, ".dll")))),
            environment = new { os = Environment.OSVersion.ToString(), runtime = Environment.Version.ToString(),
                processors = Environment.ProcessorCount, window = window.Current.BoundingRectangle.ToString() },
            owner = ScaleFixture.Target, photoSha256 = photoHash, samplesMs = samples, p95Ms = p95,
            policyVersion = "ci-timing-v5", goalMs = profileGoalMs, goalMet = p95 <= profileGoalMs,
            budgetMs = profileCeilingMs, budgetEnforced = true, timingUse = "acceptance",
            percentile = "Nearest rank: sorted sample at ceil(0.95 * count), one based.",
            boundary = (phase == "normal-executable" ? "Normal product EXE." : "Actual compiled product MainWindow in the held-export host.") +
                " Clock starts before actual native Save Invoke, including queue/dispatch, through the same owner's exact changed reading value, closed profile form and enabled Edit/Ready after durable acceptance. Conservative postcommit-ack upper bound, not storage-only timing.",
            causalSource = "SaveProfileSessionAsync awaits RunLocalSaveAsync/SaveProfileEdit; CompleteLocalProfileEdit accepts only after durable Commit. An actual held real Commit in the same rich scenario independently retains the prior profile before release.",
            independentFullReopenVerificationMs = verificationMs,
            independentVerification = "Each sample independently reopens the entire local store and checks the exact whole Person plus decoded 128x128 photo/hash. This verification time does not retroactively date Commit or replace native acknowledgment timing."
        }, new JsonSerializerOptions { WriteIndented = true }));
        if (p95 > profileCeilingMs)
            throw new InvalidOperationException($"Rich native profile Save p95 was {p95:F1} ms; see {evidence}.");
    }

    private sealed class NoteCommitAcknowledgment(NoteScope scope, Guid id, string owner, string title, string prefix,
        string? previousReceipt)
    {
        private readonly object submittedGate = new();
        private readonly HashSet<string> submitted = [NoteDraft.WritingFingerprint(scope, id, owner, title, prefix)];
        internal void Submit(string writing)
        {
            if (!writing.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidOperationException("Submitted writing must cover the captured first request.");
            lock (submittedGate) submitted.Add(NoteDraft.WritingFingerprint(scope, id, owner, title, writing));
        }
        internal long? PendingObservedAt { get; private set; }
        internal long? AcknowledgmentObservedAt { get; private set; }
        internal string? AcceptedWritingFingerprint { get; private set; }
        internal bool Observe(NoteEditorFrame frame, string currentOwner, string feedback, bool inputReturned)
        {
            if (!inputReturned || frame.Identity != id.ToString() || currentOwner != owner ||
                frame.Title != title || frame.Markdown?.StartsWith(prefix, StringComparison.Ordinal) != true ||
                !frame.Writable || !frame.Editing) return false;
            if (feedback.StartsWith("Pending private note edits", StringComparison.Ordinal))
                PendingObservedAt ??= Stopwatch.GetTimestamp();
            var accepted = feedback == $"{scope} note saved locally." ||
                scope == NoteScope.Team && feedback == "Team note saved locally and confirmed for current context." ||
                feedback is "Locally saved and published. Provider delivery elsewhere is unknown." or
                    "Locally saved; latest version is not confirmed published. Provider delivery elsewhere is unknown.";
            if (!accepted && !feedback.StartsWith("Pending private note edits", StringComparison.Ordinal)) return false;
            if (frame.AcceptedWritingReceipt is not { Length: > 0 } receipt || receipt == previousReceipt) return false;
            lock (submittedGate)
                if (!submitted.Contains(receipt)) return false;
            AcceptedWritingFingerprint ??= receipt;
            AcknowledgmentObservedAt ??= Stopwatch.GetTimestamp();
            return true;
        }
    }

    private sealed record NoteEditorFrame(string? Identity, string? Title, string? Markdown,
        bool Writable, bool Editing, bool TitleVisible, bool TitleFocused, int ObservedNodes,
        string? OperationStatus = null, string? AcceptedWritingReceipt = null);

    private static CacheRequest NoteEditorCache(string family, bool includeAcknowledgment = false)
    {
        var cache = new CacheRequest
        {
            TreeScope = TreeScope.Subtree,
            TreeFilter = new OrCondition(new[] { "NotesSurface", "NoteHeading", "NoteTitle", "NoteMarkdown", "NoteEditTab" }
                .Select(suffix => new PropertyCondition(AutomationElement.AutomationIdProperty, family + suffix)).ToArray())
        };
        foreach (var property in new[] { AutomationElement.AutomationIdProperty, AutomationElement.HelpTextProperty,
            AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty,
            AutomationElement.HasKeyboardFocusProperty, ValuePattern.IsReadOnlyProperty, ValuePattern.ValueProperty,
            SelectionItemPattern.IsSelectedProperty })
            cache.Add(property);
        if (includeAcknowledgment) cache.Add(AutomationElement.ItemStatusProperty);
        return cache;
    }

    private static NoteEditorFrame ReadNoteEditor(AutomationElement surface, CacheRequest cache, string family,
        bool includeAcknowledgment = false)
    {
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NoteSnapshot);
        var nodes = new List<AutomationElement>();
        var pending = new Stack<AutomationElement>();
        pending.Push(surface.GetUpdatedCache(cache));
        while (pending.TryPop(out var node))
        {
            nodes.Add(node);
            foreach (AutomationElement child in node.CachedChildren) pending.Push(child);
        }
        AutomationElement? FindCached(string suffix) => nodes.FirstOrDefault(node =>
            Equals(node.GetCachedPropertyValue(AutomationElement.AutomationIdProperty), family + suffix));
        object? Property(AutomationElement? node, AutomationProperty property) =>
            node?.GetCachedPropertyValue(property, ignoreDefaultValue: true);
        var title = FindCached("NoteTitle");
        var body = FindCached("NoteMarkdown");
        return new(Property(FindCached("NoteHeading"), AutomationElement.HelpTextProperty) as string,
            Property(title, ValuePattern.ValueProperty) as string, Property(body, ValuePattern.ValueProperty) as string,
            Equals(Property(title, AutomationElement.IsEnabledProperty), true) &&
                Equals(Property(body, AutomationElement.IsEnabledProperty), true) &&
                Equals(Property(title, ValuePattern.IsReadOnlyProperty), false) &&
                Equals(Property(body, ValuePattern.IsReadOnlyProperty), false),
            Equals(Property(FindCached("NoteEditTab"), SelectionItemPattern.IsSelectedProperty), true),
            Equals(Property(title, AutomationElement.IsOffscreenProperty), false),
            Equals(Property(title, AutomationElement.HasKeyboardFocusProperty), true), nodes.Count,
            includeAcknowledgment ? Property(FindCached("NotesSurface"), AutomationElement.ItemStatusProperty) as string : null,
            includeAcknowledgment ? Property(FindCached("NotesSurface"), AutomationElement.HelpTextProperty) as string : null);
    }

    private static int ObserveNoteLatency(Func<bool> condition)
    {
        using var waiting = HarnessRuntime.Measure(HarnessRuntime.Work.NativeWait);
        var elapsed = Stopwatch.StartNew();
        var polls = 0;
        while (elapsed.Elapsed < TimeSpan.FromSeconds(60))
        {
            polls++;
            using (HarnessRuntime.Measure(HarnessRuntime.Work.Observation))
                if (condition()) return polls;
            Thread.Sleep(1);
        }
        throw new TimeoutException("The actual usable note/Person condition did not become true within the bounded 60-second observation budget.");
    }

    private static bool ObserveFinalRichNote(string workspace, FinalNoteExpectation expected, NoteEditorFrame frame,
        Func<string> activity, Func<string> currentOwner, Action<double> accepted)
    {
        if (activity() != "Ready" || currentOwner() != expected.Owner ||
            frame.Identity != expected.Id.ToString() || frame.Title != expected.Title ||
            frame.Markdown != expected.Markdown || !frame.Writable || !frame.Editing) return false;
        var verificationMs = FinalNoteVerification.Observe(workspace, expected);
        if (verificationMs is null) return false;
        if (activity() != "Ready" || currentOwner() != expected.Owner)
            return false;
        accepted(verificationMs.Value);
        return true;
    }

    private static IReadOnlyDictionary<NoteScope, (Guid Id, string Title, string Markdown)> RunLocalNoteAutosaveJourney(
        AutomationElement window, string local, ScaleFixture richFixture,
        string productExecutable, string phase, Action? requireHeldExport = null)
    {
        var ownerEmail = ScaleFixture.Email(11);
        var reportEmail = ScaleFixture.Target;
        const int durabilityGoalMs = 1000;
        const int durabilityCeilingMs = 1500;
        const string ownerHeading = "Reference 00011 (Fictitious Person 00011)";
        const string reportHeading = "Reference 01000 (Fictitious Person 01000)";
        const int continuedEdits = NoteCommitObservation.RichContinuedEditCount;
        const int editSpacingMs = 250;
        PersonNote[] originalPersonNotes;
        TeamNote[] originalTeamNotes;
        int originalInheritedNotes;
        object actualRichWorkload;
        using (var baseline = ApplicationWorkflow.CreateFileBacked())
        {
            if (!baseline.OpenWorkspace(local, WorkspaceOpenMode.ExistingOnly))
                throw new InvalidOperationException("Could not establish the real note workload: " + baseline.Status);
            actualRichWorkload = ScaleFixture.RequireRichPopulation(baseline,
                additionalPersonNotes: phase == "background-export" ? 1 : 0,
                additionalTeamNotes: phase == "background-export" ? 20 : 0);
            originalPersonNotes = baseline.GetPersonNotes(ownerEmail).ToArray();
            originalTeamNotes = baseline.GetTeamNotes(ownerEmail).ToArray();
            originalInheritedNotes = baseline.GetInheritedTeamNotes(reportEmail).Count;
        }
        var editors = new List<double>();
        var navigation = new List<double>();
        var durability = new List<double>();
        var editorRequests = new List<double>();
        var editorPolls = new List<int>();
        var editorNodes = new List<int>();
        var navigationRequests = new List<double>();
        var navigationPolls = new List<int>();
        var commitRequests = new List<double>();
        var commitReads = new List<int>();
        var commitReadMs = new List<double>();
        var observerAdmittedMs = new List<double?>();
        var firstReadStartedMs = new List<double?>();
        var successfulReadStartedMs = new List<double?>();
        var continuedEditRequestStartedMs = new List<double[]>();
        var continuedEditRequestCompletedMs = new List<double[]>();
        var typingCompletedMs = new List<double>();
        var independentVerificationMs = new List<double>();
        var noteAcknowledgments = new List<object>();
        var identities = new HashSet<Guid>();
        var saved = new Dictionary<NoteScope, (Guid, string, string)>();
        ClickScale(window, "NavigateManager");
        AwaitScale(() => CurrentPersonEmail(window) == ownerEmail);
        var email = Find(window, "Email");
        var profileHeading = Find(window, "ProfileHeading");
        var personCache = new CacheRequest { TreeScope = TreeScope.Element };
        personCache.Add(AutomationElement.NameProperty);
        personCache.Add(AutomationElement.IsOffscreenProperty);
        bool PersonReady(string expectedEmail, string expectedHeading)
        {
            var currentEmail = email.GetUpdatedCache(personCache);
            var currentHeading = profileHeading.GetUpdatedCache(personCache);
            return currentEmail.Cached.Name == expectedEmail && !currentEmail.Cached.IsOffscreen &&
                currentHeading.Cached.Name == expectedHeading;
        }
        foreach (var scope in new[] { NoteScope.Person, NoteScope.Team })
            for (var sample = 0; sample < (scope == NoteScope.Team ? 20 : 1); sample++)
            {
                requireHeldExport?.Invoke();
                var family = scope.ToString();
                var editorCache = NoteEditorCache(family, includeAcknowledgment: true);
                EnsurePeopleBrowsing(window);
                var report = Find(window, "People").FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, reportEmail))
                    ?? throw new InvalidOperationException("The hosted note owner lost its report in People.");
                var selectReport = (SelectionItemPattern)report.GetCurrentPattern(SelectionItemPattern.Pattern);
                var manager = (InvokePattern)Find(window, "NavigateManager").GetCurrentPattern(InvokePattern.Pattern);
                var surface = Find(window, family + "NotesSurface");
                var previous = ReadNoteEditor(surface, editorCache, family).Identity;
                var create = ControlReadiness.AwaitPattern(() => Find(window, "New" + family + "Note"),
                    control => control.Current.IsEnabled,
                    control => (InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern), AwaitScale);
                var interaction = Stopwatch.StartNew();
                create.Invoke();
                var nativeMs = interaction.Elapsed.TotalMilliseconds;
                var observedNodes = 0;
                var polls = ObserveNoteLatency(() =>
                {
                    var frame = ReadNoteEditor(surface, editorCache, family, includeAcknowledgment: true);
                    observedNodes = frame.ObservedNodes;
                    return frame.Identity != previous && Guid.TryParse(frame.Identity, out _) &&
                        frame.Writable && frame.TitleVisible && frame.TitleFocused && frame.Editing;
                });
                if (scope == NoteScope.Team)
                {
                    editors.Add(interaction.Elapsed.TotalMilliseconds);
                    editorRequests.Add(nativeMs);
                    editorPolls.Add(polls);
                    editorNodes.Add(observedNodes);
                }
                AssertNoteView(surface, family, editing: true);
                var id = Guid.Parse(Find(surface, family + "NoteHeading").Current.HelpText);
                if (!identities.Add(id)) throw new InvalidOperationException("Repeated Add note reused another creation's identity.");
                var titleText = $"Hosted {family} context {sample:D2}";
                Set(surface, family + "NoteTitle", titleText);
                var bodyPattern = (ValuePattern)Find(surface, family + "NoteMarkdown").GetCurrentPattern(ValuePattern.Pattern);
                var text = $"# {family} continuous writing {sample:D2}";
                var prefix = text;
                var inputReturned = 0;
                var acknowledgment = new NoteCommitAcknowledgment(scope, id, ownerEmail, titleText, prefix,
                    ReadNoteEditor(surface, editorCache, family, includeAcknowledgment: true).AcceptedWritingReceipt);
                NoteCommitObservation.Run(() =>
                {
                    bodyPattern.SetValue(prefix);
                    Volatile.Write(ref inputReturned, 1);
                }, () =>
                {
                    if (Volatile.Read(ref inputReturned) == 0) return false;
                    var frame = ReadNoteEditor(surface, editorCache, family, includeAcknowledgment: true);
                    return acknowledgment.Observe(frame, email.GetUpdatedCache(personCache).Cached.Name,
                        frame.OperationStatus ?? "", inputReturned: true);
                }, firstCommit =>
                {
                    interaction.Restart();
                    selectReport.Select();
                    nativeMs = interaction.Elapsed.TotalMilliseconds;
                    polls = ObserveNoteLatency(() => PersonReady(reportEmail, reportHeading));
                    navigation.Add(interaction.Elapsed.TotalMilliseconds);
                    navigationRequests.Add(nativeMs);
                    navigationPolls.Add(polls);
                    interaction.Restart();
                    manager.Invoke();
                    nativeMs = interaction.Elapsed.TotalMilliseconds;
                    polls = ObserveNoteLatency(() => PersonReady(ownerEmail, ownerHeading));
                    navigation.Add(interaction.Elapsed.TotalMilliseconds);
                    navigationRequests.Add(nativeMs);
                    navigationPolls.Add(polls);
                    requireHeldExport?.Invoke();
                    var edit = (SelectionItemPattern)Find(surface, family + "NoteEditTab").GetCurrentPattern(SelectionItemPattern.Pattern);
                    if (!edit.Current.IsSelected) edit.Select();
                    bodyPattern = (ValuePattern)Find(surface, family + "NoteMarkdown").GetCurrentPattern(ValuePattern.Pattern);
                    ObserveNoteLatency(() =>
                    {
                        var frame = ReadNoteEditor(surface, editorCache, family, includeAcknowledgment: true);
                        return frame.Identity == id.ToString() && frame.Title == titleText && frame.Markdown == text &&
                            frame.Writable && frame.Editing;
                    });
                    var continuedTyping = firstCommit.ContinueTyping(edit =>
                    {
                        text += $" {edit}";
                        acknowledgment.Submit(text);
                        bodyPattern.SetValue(text);
                    }, continuedEdits, editSpacingMs);
                    var completedTyping = continuedTyping.RequestCompletedMs[^1];
                    if (continuedTyping.RequestStartedMs[^1] - continuedTyping.RequestCompletedMs[0] < 1000)
                        throw new InvalidOperationException("The predetermined native typing workload did not span the one-second durability observation window.");
                    durability.Add(firstCommit.Complete());
                    commitRequests.Add(firstCommit.RequestMs);
                    commitReads.Add(firstCommit.ReadCount);
                    commitReadMs.Add(firstCommit.ReadMs);
                    observerAdmittedMs.Add(firstCommit.WorkerAdmittedMs);
                    firstReadStartedMs.Add(firstCommit.FirstReadStartedMs);
                    successfulReadStartedMs.Add(firstCommit.SuccessfulReadStartedMs);
                    continuedEditRequestStartedMs.Add(continuedTyping.RequestStartedMs);
                    continuedEditRequestCompletedMs.Add(continuedTyping.RequestCompletedMs);
                    typingCompletedMs.Add(completedTyping);
                    requireHeldExport?.Invoke();
                    AssertNoteView(surface, family, editing: true);
                    AssertValue(surface, family + "NoteTitle", titleText);
                    AssertValue(surface, family + "NoteMarkdown", text);
                    if (Find(surface, family + "NoteHeading").Current.HelpText != id.ToString())
                        throw new InvalidOperationException("Native Person switches redirected the retained draft to another note.");
                    if (sample == 19)
                    {
                        var scroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
                        if (scroll.Current.VerticallyScrollable)
                            scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
                        AwaitScale(() => !Find(surface, "TeamNoteTitle").Current.IsOffscreen &&
                            !Find(surface, "TeamNoteMarkdown").Current.IsOffscreen);
                        CaptureVisualEvidence(window, "sqlite-nonblocking-note-editing-rich-" + phase);
                    }
                    AwaitScale(() =>
                    {
                        var frame = ReadNoteEditor(surface, editorCache, family);
                        return ObserveFinalRichNote(local,
                            new(scope, id, ownerEmail, reportEmail, titleText, prefix, text), frame,
                            () => Activity(window), () => CurrentPersonEmail(window), verificationMs =>
                            {
                                independentVerificationMs.Add(verificationMs);
                                noteAcknowledgments.Add(new
                                {
                                    scope = family,
                                    ownerEmail,
                                    noteId = id,
                                    requestSha256 = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(prefix))),
                                    acknowledgment.PendingObservedAt,
                                    acknowledgment.AcknowledgmentObservedAt,
                                    acknowledgment.AcceptedWritingFingerprint,
                                    independentlyVerifiedOwnerAndRequest = true
                                });
                            });
                    });
                    AssertValue(surface, family + "NoteMarkdown", text);
                    saved[scope] = (id, titleText, text);
                });
            }
        ClickScale(window, "UseAsOngoingTeamNote");
        AwaitScale(() => Find(window, "TeamNoteKind").Current.Name.Contains("Ongoing Team note"));
        AssertNoteView(window, "Team", editing: false);
        using (var reading = ApplicationWorkflow.CreateFileBacked())
        {
            if (!reading.OpenWorkspace(local, WorkspaceOpenMode.ExistingOnly) ||
                reading.GetTeamNotes(ownerEmail).Count != originalTeamNotes.Length + 20 ||
                reading.GetPersonNotes(ownerEmail).Count != originalPersonNotes.Length + 1 ||
                reading.GetInheritedTeamNotes(reportEmail).Count != originalInheritedNotes + 20 ||
                originalPersonNotes.Any(note => reading.GetPersonNotes(ownerEmail).Single(item => item.Id == note.Id) != note) ||
                originalTeamNotes.Any(note => reading.GetTeamNotes(ownerEmail).Single(item => item.Id == note.Id) != note))
                throw new InvalidOperationException("Repeated hosted creation lost distinct notes or current Team inheritance.");
        }
        static double P95(List<double> values) => values.Order().ElementAt((int)Math.Ceiling(values.Count * .95) - 1);
        var committedDuringTyping = durability.Zip(typingCompletedMs, (commit, typed) => commit <= typed).ToArray();
        using var process = Process.GetProcessById(window.Current.ProcessId);
        var executable = process.MainModule!.FileName;
        using var input = File.OpenRead(executable);
        var resultPath = Path.Combine(Path.GetDirectoryName(diagnostics)!,
            Path.GetFileNameWithoutExtension(diagnostics) + "-sqlite-note-latency-rich-" + phase + ".json");
        if (File.Exists(resultPath)) throw new InvalidOperationException("Hosted note timing evidence already exists.");
        File.WriteAllText(resultPath, JsonSerializer.Serialize(new
        {
            revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            executableSha256 = Convert.ToHexString(SHA256.HashData(input)),
            processId = process.Id,
            hostExecutable = executable,
            productExecutable,
            productExeSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(productExecutable))),
            productAssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.ChangeExtension(productExecutable, ".dll")))),
            timestampFrequency = Stopwatch.Frequency,
            phase,
            richScale = true,
            heldExport = requireHeldExport is not null,
            actualRichWorkload,
            ownerEmail,
            reportEmail,
            addTeamNote = new { samplesMs = editors, p95Ms = P95(editors), budgetMs = 100, budgetEnforced = false, timingUse = "informational", nativeRequestMs = editorRequests, observationPolls = editorPolls, observationNodes = editorNodes },
            personNavigation = new { samplesMs = navigation, p95Ms = P95(navigation), budgetMs = 100, budgetEnforced = false, timingUse = "informational", nativeRequestMs = navigationRequests, observationPolls = navigationPolls },
            localDurability = new
            {
                samplesMs = durability,
                p95Ms = P95(durability),
                goalMs = durabilityGoalMs,
                goalMet = P95(durability) <= durabilityGoalMs,
                budgetMs = durabilityCeilingMs,
                budgetEnforced = true,
                policyVersion = "ci-timing-v5",
                receiptContract = "native-request-scoped-note-v1",
                timingUse = "acceptance",
                independentVerificationMs,
                nativeRequestMs = commitRequests,
                observationReads = commitReads,
                observationReadMs = commitReadMs,
                observerAdmittedMs,
                firstReadStartedMs,
                successfulReadStartedMs,
                continuedEditsPerNote = continuedEdits,
                typingWorkloadVersion = NoteCommitObservation.RichTypingVersion,
                nominalEditSpacingMs = editSpacingMs,
                continuedEditRequestStartedMs,
                continuedEditRequestCompletedMs,
                typingCompletedMs,
                committedDuringTyping,
                samples = noteAcknowledgments
            }
        }, new JsonSerializerOptions { WriteIndented = true }));
        if (P95(durability) > durabilityCeilingMs || committedDuringTyping.Any(value => !value))
            throw new InvalidOperationException($"Hosted rich note durability budget failed: local durability={P95(durability):F1} ms, ceiling={durabilityCeilingMs} ms. See {resultPath}.");
        Console.WriteLine($"PASS: hosted rich SQLite note durability p95={P95(durability):F1} ms (ceiling {durabilityCeilingMs} ms) during continued typing.");
        return saved;
    }
}
