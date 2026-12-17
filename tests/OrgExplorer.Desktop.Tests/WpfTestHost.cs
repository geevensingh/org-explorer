using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using OrgExplorer.Workflow.Updates;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

internal sealed class UnshownInputSource : PresentationSource
{
    private Visual? rootVisual;
    public override Visual RootVisual
    {
        get => rootVisual!;
        set => rootVisual = value;
    }
    public override bool IsDisposed => false;
    protected override CompositionTarget GetCompositionTargetCore() => null!;
}

internal sealed class HeadlessPresentationSource : PresentationSource, IDisposable
{
    private Visual? rootVisual;
    private bool disposed;

    public HeadlessPresentationSource(Visual root)
    {
        AddSource();
        RootVisual = root;
    }

    public override Visual RootVisual
    {
        get => rootVisual!;
        set
        {
            var previous = rootVisual;
            rootVisual = value;
            RootChanged(previous, value);
        }
    }

    public override bool IsDisposed => disposed;

    protected override CompositionTarget GetCompositionTargetCore() => null!;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (rootVisual is not null)
            RootVisual = null!;
        RemoveSource();
    }
}

internal sealed class CountingFakeTimeProvider : FakeTimeProvider
{
    public int CreatedTimers { get; private set; }
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        CreatedTimers++;
        return base.CreateTimer(callback, state, dueTime, period);
    }
}

internal sealed class PhaseGateObserver : IWorkspaceFileObserver, IDisposable
{
    private readonly object gate = new();
    private string? phaseToHold;
    private WorkspaceStoragePhaseKind kindToHold = WorkspaceStoragePhaseKind.Begin;
    private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim release = new(initialState: true);
    private Exception? releaseError;

    public Task EnteredTask
    {
        get { lock (gate) return entered.Task; }
    }

    public bool IsEntered => EnteredTask.IsCompleted;
    public bool IsReleased => release.IsSet;

    public void Hold(string phaseName, WorkspaceStoragePhaseKind kind = WorkspaceStoragePhaseKind.Begin)
    {
        lock (gate)
        {
            entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseError = null;
            release.Reset();
            kindToHold = kind;
            phaseToHold = phaseName;
        }
    }

    public void Release()
    {
        lock (gate)
        {
            phaseToHold = null;
            releaseError = null;
        }
        release.Set();
    }

    public void FailAndRelease(Exception error)
    {
        lock (gate)
        {
            phaseToHold = null;
            releaseError = error;
        }
        release.Set();
    }

    public void Observe(WorkspaceFileEffect effect) { }

    public void ObservePhase(WorkspaceStoragePhase phase)
    {
        TaskCompletionSource? signal = null;
        lock (gate)
        {
            if (phaseToHold is null || phase.Name != phaseToHold || phase.Kind != kindToHold) return;
            signal = entered;
        }
        signal.TrySetResult();
        if (!release.Wait(TimeSpan.FromSeconds(20)))
            throw new TimeoutException($"PhaseGateObserver hold on '{phase.Name}:{phase.Kind}' was not released.");
        Exception? failure;
        lock (gate) failure = releaseError;
        if (failure is not null) throw failure;
    }

    public void Dispose()
    {
        Release();
        release.Dispose();
    }
}

internal sealed class SnapshotPublicationGate(Func<bool> shouldHold) : IWorkspaceFilePublisher, IDisposable
{
    private readonly object gate = new();
    private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim release = new(initialState: true);
    private int calls;

    public int Calls => Volatile.Read(ref calls);
    public Task EnteredTask { get { lock (gate) return entered.Task; } }
    public Task EndedTask { get { lock (gate) return ended.Task; } }

    public void Reset()
    {
        lock (gate)
        {
            entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            release.Reset();
        }
    }

    public void Release() => release.Set();

    public void Publish(string staged, string destination, string? backup,
        WorkspaceFilePublicationMode mode = WorkspaceFilePublicationMode.Automatic)
    {
        var held = shouldHold() && destination.EndsWith(".oesnapshot", StringComparison.Ordinal);
        if (held)
        {
            Interlocked.Increment(ref calls);
            TaskCompletionSource signal;
            lock (gate) signal = entered;
            signal.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("SnapshotPublicationGate was not released.");
        }
        new WorkspaceFilePublisher().Publish(staged, destination, backup, mode);
        if (held)
        {
            TaskCompletionSource done;
            lock (gate) done = ended;
            done.TrySetResult();
        }
    }

    public void Dispose()
    {
        release.Set();
        release.Dispose();
    }
}

internal sealed class WpfTestHost : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    public static readonly Color AmberBackground = Color.FromRgb(0xFF, 0xF4, 0xDC);
    public static readonly Color AmberBorder = Color.FromRgb(0xE6, 0xD3, 0xAB);
    public static readonly Color BlueBackground = Color.FromRgb(0xEA, 0xF3, 0xFF);
    public static readonly Color BlueBorder = Color.FromRgb(0xB6, 0xD4, 0xFE);

    private readonly string? previousSettingsDirectory;
    private readonly List<MainWindow> createdWindows = [];
    private readonly List<IDisposable> disposables = [];

    public string Root { get; }
    public string SettingsDirectory { get; private set; }
    public FakeTimeProvider SyncClock { get; } = new();
    public FakeTimeProvider OpeningClock { get; } = new();
    public FakeTimeProvider CopyFeedbackClock { get; } = new();
    public CountingFakeTimeProvider TreeSizingClock { get; } = new();
    public FakeTimeProvider ExitClock { get; } = new();
    public FakeTimeProvider WorkflowClock { get; } = new();
    public FakeTimeProvider NoteAutosaveClock { get; } = new();

    public WpfTestHost(string label, bool disableStartupUpdates = true)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var shortTag = new string(label.Where(char.IsLetterOrDigit).Take(8).ToArray());
        Root = Path.Combine(repoRoot, ".test-workspaces", $"dt-{shortTag}-{Guid.NewGuid():N}"[..20]);
        Directory.CreateDirectory(Root);
        previousSettingsDirectory = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        SettingsDirectory = Path.Combine(Root, "settings");
        UseSettingsDirectory(SettingsDirectory, disableStartupUpdates);
    }

    public void UseSettingsDirectory(string directory, bool disableStartupUpdates = true)
    {
        Directory.CreateDirectory(directory);
        if (disableStartupUpdates)
        {
            File.WriteAllText(Path.Combine(directory, "update-settings.json"),
                """{"schemaVersion":1,"checkOnStartup":false}""");
        }
        SettingsDirectory = directory;
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", directory);
    }

    public T Track<T>(T resource) where T : IDisposable
    {
        disposables.Add(resource);
        return resource;
    }

    public MainWindow CreateWindow(
        IApplicationWorkflow? application = null,
        Func<Window, string?>? chooseFolder = null,
        Action<string>? writeClipboard = null,
        TimeProvider? syncClock = null,
        TimeProvider? openingClock = null,
        TimeProvider? copyFeedbackClock = null,
        TimeProvider? treeSizingClock = null,
        TimeProvider? exitClock = null,
        TimeProvider? workflowClock = null,
        TimeProvider? noteAutosaveClock = null,
        Func<UpdateTrust>? loadUpdateTrust = null,
        Func<HttpClient, UpdateTrust, IReleaseFeed>? createReleaseFeed = null,
        Func<HttpClient, IReleasePackageTransport>? createUpdateTransport = null,
        Func<UpdateRestartJournal, IUpdateRestart>? createUpdateRestart = null,
        Action<int>? terminateProcess = null,
        IWindowPlacementNative? placementNative = null,
        Action<string>? placementDiagnostic = null)
    {
        var window = new MainWindow(
            application ?? ApplicationWorkflow.CreateFileBacked(),
            chooseFolder ?? (_ => null),
            writeClipboard ?? (_ => { }),
            syncClock ?? SyncClock,
            openingClock ?? OpeningClock,
            copyFeedbackClock ?? CopyFeedbackClock,
            treeSizingClock ?? TreeSizingClock,
            exitClock ?? ExitClock,
            workflowClock,
            noteAutosaveClock,
            loadUpdateTrust,
            createReleaseFeed,
            createUpdateTransport,
            createUpdateRestart,
            terminateProcess,
            placementNative,
            placementDiagnostic);
        WpfStaFixture.TrackWindow(window);
        createdWindows.Add(window);
        AssertInvisible(window);
        return window;
    }

    public static WorkspaceViewModel ModelOf(MainWindow window) =>
        (WorkspaceViewModel)window.PeopleList.DataContext;

    public static void AssertInvisible(Window window)
    {
        Assert.False(window.IsVisible, "Headless WPF test window must never become visible.");
        Assert.Equal(IntPtr.Zero, new WindowInteropHelper(window).Handle);
    }

    public static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    public static void Layout(MainWindow window, double width = 1100, double height = 900)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        AssertInvisible(window);
    }

    public static async Task SettleAsync(DispatcherPriority priority = DispatcherPriority.ApplicationIdle)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(() => tcs.TrySetResult(), priority);
        await tcs.Task.WaitAsync(DefaultTimeout);
    }

    public static async Task WaitUntilAsync(MainWindow window, Func<bool> condition,
        TimeSpan? timeout = null, string? message = null)
    {
        if (condition()) return;
        var dispatcher = window.Dispatcher;
        var model = ModelOf(window);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Check()
        {
            if (ready.Task.IsCompleted) return;
            try
            {
                if (condition()) ready.TrySetResult();
            }
            catch (Exception error)
            {
                ready.TrySetException(error);
            }
        }

        void PostCheck()
        {
            if (ready.Task.IsCompleted || dispatcher.HasShutdownStarted) return;
            _ = dispatcher.BeginInvoke(Check, DispatcherPriority.Background);
        }

        void OnWorkspaceChanged(object? sender, EventArgs e) => PostCheck();
        void OnPropertyChanged(object? sender, PropertyChangedEventArgs e) => PostCheck();
        void OnOpeningChanged(object? sender, EventArgs e) => PostCheck();
        void OnClosed(object? sender, EventArgs e) => PostCheck();
        void OnDispatcherInactive(object? sender, EventArgs e) => Check();

        model.WorkspaceChanged += OnWorkspaceChanged;
        model.PropertyChanged += OnPropertyChanged;
        model.WorkspaceOpeningChanged += OnOpeningChanged;
        window.Closed += OnClosed;
        dispatcher.Hooks.DispatcherInactive += OnDispatcherInactive;

        var deadline = timeout ?? DefaultTimeout;
        try
        {
            _ = dispatcher.BeginInvoke(Check, DispatcherPriority.ContextIdle);
            Check();
            await ready.Task.WaitAsync(deadline);
        }
        catch (TimeoutException error) when (message is not null)
        {
            throw new TimeoutException(message, error);
        }
        finally
        {
            model.WorkspaceChanged -= OnWorkspaceChanged;
            model.PropertyChanged -= OnPropertyChanged;
            model.WorkspaceOpeningChanged -= OnOpeningChanged;
            window.Closed -= OnClosed;
            dispatcher.Hooks.DispatcherInactive -= OnDispatcherInactive;
        }
    }

    public static async Task OpenWorkspaceAsync(MainWindow window, Queue<string?> folderChoices, string workspacePath)
    {
        var model = ModelOf(window);
        folderChoices.Enqueue(workspacePath);
        if (window.SettingsPanel.Visibility != Visibility.Visible)
            Click(window.OpenSettingsButton);
        Click(window.OpenWorkspaceButton);
        await WaitUntilAsync(window, () =>
            model.IsWorkspaceCurrent &&
            window.OpeningPanel.Visibility == Visibility.Collapsed &&
            window.WorkflowActivity.Text == "Ready" &&
            window.OpenWorkspaceButton.IsEnabled,
            message: $"Workspace '{workspacePath}' did not finish opening.");
    }

    public static ReportingNode FindTreeNode(IEnumerable<ReportingNode> roots, string email)
    {
        foreach (var node in roots)
        {
            if (string.Equals(node.Person.Email, email, StringComparison.OrdinalIgnoreCase)) return node;
            var stack = new Stack<ReportingNode>(node.Reports);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (string.Equals(current.Person.Email, email, StringComparison.OrdinalIgnoreCase)) return current;
                foreach (var child in current.Reports) stack.Push(child);
            }
        }
        throw new InvalidOperationException("ReportingNode not found: " + email);
    }

    public static void SelectTreePerson(MainWindow window, string email)
    {
        var model = ModelOf(window);
        var node = FindTreeNode(model.ReportingRoots, email);
        window.PeopleList.RaiseEvent(
            new RoutedPropertyChangedEventArgs<object>(null!, node, TreeView.SelectedItemChangedEvent));
    }

    public static KeyEventArgs RaiseKey(MainWindow window, UIElement target, Key key, RoutedEvent? routedEvent = null)
    {
        var args = new KeyEventArgs(
            Keyboard.PrimaryDevice,
            new UnshownInputSource { RootVisual = (Visual)window.Content },
            0,
            key)
        {
            RoutedEvent = routedEvent ?? Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(args);
        return args;
    }

    public static void RaiseHistoryMouse(UIElement target, bool forward, bool expectedHandled = true)
    {
        var args = new MouseButtonEventArgs(
            Mouse.PrimaryDevice,
            0,
            forward ? MouseButton.XButton2 : MouseButton.XButton1)
        {
            RoutedEvent = UIElement.PreviewMouseDownEvent
        };
        target.RaiseEvent(args);
        Assert.Equal(expectedHandled, args.Handled);
    }

    public static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in LogicalDescendants(child)) yield return descendant;
        }
    }

    public static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in VisualDescendants(child)) yield return descendant;
        }
    }

    public static IEnumerable<AutomationPeer> AutomationPeerDescendants(AutomationPeer peer)
    {
        foreach (var child in peer.GetChildren() ?? [])
        {
            yield return child;
            foreach (var descendant in AutomationPeerDescendants(child)) yield return descendant;
        }
    }

    public static bool ContainsLogical(DependencyObject parent, DependencyObject? child)
    {
        for (; child is not null; child = LogicalTreeHelper.GetParent(child))
            if (ReferenceEquals(parent, child)) return true;
        return false;
    }

    public static Rect BoundsIn(FrameworkElement ancestor, FrameworkElement element) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(new Size(element.ActualWidth, element.ActualHeight)));

    public static void SeedWorkspace(string path, string importJson, Action<IApplicationWorkflow>? afterImport = null,
        TimeProvider? timeProvider = null)
    {
        using var seed = ApplicationWorkflow.CreateFileBacked(timeProvider: timeProvider);
        if (!seed.OpenWorkspace(path))
            throw new InvalidOperationException("Seed OpenWorkspace failed: " + seed.Status);
        var preview = seed.PreviewImport(importJson);
        if (!preview.CanApply || !seed.ApplyImport(preview.Id))
            throw new InvalidOperationException("Seed ApplyImport failed: " + seed.Status);
        afterImport?.Invoke(seed);
    }

    public static void SeedRecoveryWorkspace(string path) =>
        SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"96000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"}]}
            """, seed =>
        {
            if (seed.CreatePersonNote("morgan@example.com", "Independent recovery note",
                "Independent exact recovery writing") is null)
                throw new InvalidOperationException(seed.Status);
        });

    public static byte[] CreateValidVelopackFullPackage(string version)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var nuspec = zip.CreateEntry("geevensingh.OrgExplorer.nuspec");
            using (var writer = new StreamWriter(nuspec.Open(), new UTF8Encoding(false)))
                writer.Write($$"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
                      <metadata>
                        <id>geevensingh.OrgExplorer</id>
                        <version>{{version}}</version>
                        <authors>Org explorer</authors>
                        <description>Controlled test package</description>
                      </metadata>
                    </package>
                    """);
            var app = zip.CreateEntry("lib/net10.0-windows/OrgExplorer.Desktop.dll");
            using var appStream = app.Open();
            appStream.Write("controlled-package-payload"u8);
        }
        return stream.ToArray();
    }

    public static void AssertWorkspaceBytesUnchanged(string folder, Dictionary<string, byte[]> expected)
    {
        var actual = WorkspaceFixtures.Bytes(folder);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (relative, bytes) in expected)
        {
            Assert.True(actual.TryGetValue(relative, out var current), $"Missing file '{relative}'.");
            Assert.True(bytes.SequenceEqual(current), $"File '{relative}' bytes changed unexpectedly.");
        }
    }

    private static bool IsWindowWorkflowDrained(MainWindow window)
    {
        if (window.ImportPreviewStatus.Visibility == Visibility.Visible) return false;
        if (window.PreviewButton.ReadLocalValue(UIElement.IsEnabledProperty) is false) return false;
        if (AutomationProperties.GetName(window.WorkspaceSyncStatus) ==
            "Synchronization status: Configuring synchronization folder")
            return false;
        try
        {
            var model = ModelOf(window);
            if (model.Opening is { Outcome: WorkspaceOpeningOutcome.Opening }) return false;
            return !model.IsSynchronizing &&
                   !model.IsConfiguringSynchronization &&
                   model.LocalSave.OutstandingRequests == 0;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static bool IsWindowWorkDrained(MainWindow window) =>
        window.WaitForUpdateCheckForTestAsync().IsCompleted && IsWindowWorkflowDrained(window);

    private static bool DrainWindowsSynchronously(IEnumerable<MainWindow> windows, Func<MainWindow, bool> isDrained)
    {
        var pending = windows.Where(w => !isDrained(w)).ToArray();
        if (pending.Length == 0) return true;

        var dispatcher = pending[0].Dispatcher;
        if (dispatcher.HasShutdownStarted) return false;

        var frame = new DispatcherFrame();
        void CheckAll()
        {
            if (pending.All(isDrained))
                frame.Continue = false;
        }

        foreach (var window in pending)
        {
            var updateTask = window.WaitForUpdateCheckForTestAsync();
            if (!updateTask.IsCompleted)
                _ = updateTask.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    if (!dispatcher.HasShutdownStarted)
                        _ = dispatcher.BeginInvoke(CheckAll, DispatcherPriority.Background);
                }, TaskScheduler.Default);
        }

        var poll = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Background, (_, _) => CheckAll(), dispatcher);
        var timeout = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => frame.Continue = false, dispatcher);
        poll.Start();
        timeout.Start();
        try
        {
            CheckAll();
            if (frame.Continue)
                Dispatcher.PushFrame(frame);
        }
        finally
        {
            poll.Stop();
            timeout.Stop();
        }
        return pending.All(isDrained);
    }

    public static async Task CloseWindowCleanlyAsync(MainWindow window)
    {
        async Task ForceCloseAndDrainAsync()
        {
            if (!IsWindowWorkflowDrained(window))
            {
                await WaitUntilAsync(window, () => IsWindowWorkflowDrained(window), TimeSpan.FromSeconds(5),
                    "In-flight window workflow (Workspace open, Import preview, synchronization, or local save) did not drain before ForceCloseForTest.");
            }
            window.ForceCloseForTest();
            try { await window.WaitForUpdateCheckForTestAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            if (!DrainWindowsSynchronously([window], IsWindowWorkDrained))
                throw new TimeoutException("Window background work did not drain after ForceCloseForTest.");
            window.ForceCloseForTest();
        }

        AssertInvisible(window);
        if (window.IsClosedForTest)
        {
            await ForceCloseAndDrainAsync();
            AssertInvisible(window);
            return;
        }
        var closed = false;
        window.Closed += (_, _) => closed = true;
        var model = ModelOf(window);
        if (model.Synchronization.Supported && model.Synchronization.Folder is not null &&
            !model.Synchronization.Diverged && model.CanSafelyClose && model.Synchronization.HasUnpublishedChanges)
        {
            await model.SynchronizeAsync().WaitAsync(DefaultTimeout);
        }
        if (!model.ExitStatus.CanClose)
        {
            await ForceCloseAndDrainAsync();
            await SettleAsync();
            AssertInvisible(window);
            return;
        }
        window.Close();
        if (!closed)
        {
            try
            {
                await WaitUntilAsync(window, () => closed, TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                // Fall through so ForceCloseAndDrainAsync waits for any in-flight workflow before force-closing.
            }
        }
        await ForceCloseAndDrainAsync();
        AssertInvisible(window);
    }

    public void Dispose()
    {
        try
        {
            if (!DrainWindowsSynchronously(createdWindows, IsWindowWorkflowDrained))
            {
                throw new TimeoutException(
                    $"In-flight Desktop.Tests window workflow (Workspace open, Import preview, synchronization, or local save) did not drain before teardown; fixture directory '{Root}' was not deleted.");
            }
            foreach (var window in createdWindows)
            {
                try { window.ForceCloseForTest(); }
                catch (ObjectDisposedException) { }
            }
            if (!DrainWindowsSynchronously(createdWindows, IsWindowWorkDrained))
            {
                throw new TimeoutException(
                    $"Desktop.Tests window background work did not drain after ForceCloseForTest; fixture directory '{Root}' was not deleted.");
            }
            foreach (var window in createdWindows)
            {
                try { window.ForceCloseForTest(); }
                catch (ObjectDisposedException) { }
                try { ModelOf(window).Dispose(); }
                catch (ObjectDisposedException) { }
            }
            createdWindows.Clear();

            foreach (var resource in disposables)
                resource.Dispose();
            disposables.Clear();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettingsDirectory);
        }

        if (Directory.Exists(Root))
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SqliteConnection.ClearAllPools();
                try
                {
                    Directory.Delete(Root, recursive: true);
                }
                catch (Exception retryError) when (retryError is IOException or UnauthorizedAccessException)
                {
                    throw new IOException(
                        $"Failed to clean up Desktop.Tests fixture directory '{Root}': {retryError.Message}",
                        retryError);
                }
            }
        }
    }
}
