using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Velopack;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[CollectionDefinition("WpfSta")]
public sealed class WpfStaCollection : ICollectionFixture<WpfStaFixture> { }

public sealed class WpfStaFixture : IAsyncLifetime
{
    [ThreadStatic]
    private static WpfStaFixture? current;

    private readonly TaskCompletionSource<Dispatcher> dispatcherReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource threadExited =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> nativeWindowViolations = [];
    private ExceptionDispatchInfo? staFailure;
    private Dispatcher? dispatcher;
    private Application? application;
    private Thread? staThread;

    public async Task InitializeAsync()
    {
        staThread = new Thread(() =>
        {
            current = this;
            try
            {
                VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
                var currentDispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(currentDispatcher));
                currentDispatcher.UnhandledException += (_, e) =>
                {
                    Interlocked.CompareExchange(ref staFailure, ExceptionDispatchInfo.Capture(e.Exception), null);
                };
                application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                dispatcherReady.TrySetResult(currentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref staFailure, ExceptionDispatchInfo.Capture(error), null);
                dispatcherReady.TrySetException(error);
            }
            finally
            {
                current = null;
                threadExited.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "OrgExplorer.Desktop.Tests.WpfSta"
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        dispatcher = await dispatcherReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public async Task DisposeAsync()
    {
        if (dispatcher is { HasShutdownStarted: false } && !threadExited.Task.IsCompleted)
        {
            var shutdown = dispatcher.InvokeAsync(() =>
            {
                try
                {
                    foreach (Window open in application?.Windows.Cast<Window>().ToArray() ?? [])
                    {
                        try
                        {
                            if (open is MainWindow main) main.ForceCloseForTest();
                            else open.Close();
                        }
                        catch (Exception) { }
                    }
                }
                finally
                {
                    try { application?.Shutdown(); }
                    catch (Exception) { }
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }).Task;
            var finished = await Task.WhenAny(shutdown, threadExited.Task).WaitAsync(TimeSpan.FromSeconds(15));
            if (ReferenceEquals(finished, shutdown) && !shutdown.IsCanceled)
                await shutdown;
        }
        await threadExited.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (Volatile.Read(ref staFailure) is { } failure)
            failure.Throw();
    }

    public Task RunAsync(Action action) => RunAsync(() =>
    {
        action();
        return Task.CompletedTask;
    });

    public async Task RunAsync(Func<Task> action)
    {
        ThrowIfStaFailed();
        var current = dispatcher ?? throw new InvalidOperationException("WPF STA fixture is not initialized.");
        var work = current.InvokeAsync(async () =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(current));
            nativeWindowViolations.Clear();
            try
            {
                await action();
            }
            finally
            {
                AssertNoVisibleWindows();
            }
        }).Task.Unwrap();

        var completed = await Task.WhenAny(work, threadExited.Task);
        if (Volatile.Read(ref staFailure) is { } failure)
        {
            _ = work.ContinueWith(static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            failure.Throw();
        }
        if (ReferenceEquals(completed, threadExited.Task))
        {
            if (work.IsCompleted)
            {
                await work;
                return;
            }
            _ = work.ContinueWith(static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            throw new InvalidOperationException("WPF STA dispatcher exited before the queued work completed.");
        }
        await work;
        if (Volatile.Read(ref staFailure) is { } trailingFailure)
            trailingFailure.Throw();
    }

    private void ThrowIfStaFailed()
    {
        if (Volatile.Read(ref staFailure) is { } failure)
            failure.Throw();
        if (threadExited.Task.IsCompleted)
            throw new InvalidOperationException("WPF STA dispatcher exited unexpectedly.");
    }

    internal static void TrackWindow(Window window)
    {
        var fixture = current ?? throw new InvalidOperationException(
            "Headless WPF test windows must be created inside WpfStaFixture.RunAsync.");
        fixture.AttachWindowGuard(window);
    }

    private void AttachWindowGuard(Window window)
    {
        var typeName = window.GetType().Name;
        var initialHandle = new WindowInteropHelper(window).Handle;
        if (window.IsVisible || initialHandle != IntPtr.Zero)
            RecordNativeWindowViolation($"{typeName} was already visible or had native HWND 0x{initialHandle.ToInt64():X} at creation.");

        void OnSourceInitialized(object? sender, EventArgs e)
        {
            var handle = new WindowInteropHelper(window).Handle;
            RecordNativeWindowViolation($"{typeName} raised SourceInitialized (HWND=0x{handle.ToInt64():X}).");
        }

        void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (e.NewValue is true || window.IsVisible || handle != IntPtr.Zero)
                RecordNativeWindowViolation($"{typeName} transitioned IsVisible={e.NewValue} (HWND=0x{handle.ToInt64():X}).");
        }

        void OnClosed(object? sender, EventArgs e)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (window.IsVisible || handle != IntPtr.Zero)
                RecordNativeWindowViolation($"{typeName} closed after becoming visible or creating HWND 0x{handle.ToInt64():X}.");
            window.SourceInitialized -= OnSourceInitialized;
            window.IsVisibleChanged -= OnIsVisibleChanged;
            window.Closed -= OnClosed;
        }

        window.SourceInitialized += OnSourceInitialized;
        window.IsVisibleChanged += OnIsVisibleChanged;
        window.Closed += OnClosed;
    }

    private void RecordNativeWindowViolation(string detail)
    {
        if (!nativeWindowViolations.Contains(detail))
            nativeWindowViolations.Add(detail);
    }

    internal void AssertNoVisibleWindows()
    {
        if (application is not null)
        {
            foreach (var candidate in application.Windows.Cast<Window>())
            {
                var handle = new WindowInteropHelper(candidate).Handle;
                if (candidate.IsVisible || handle != IntPtr.Zero)
                    RecordNativeWindowViolation(
                        $"{candidate.GetType().Name} remained open with IsVisible={candidate.IsVisible}, HWND=0x{handle.ToInt64():X}.");
            }
        }
        if (nativeWindowViolations.Count == 0) return;
        var summary = string.Join("; ", nativeWindowViolations);
        nativeWindowViolations.Clear();
        throw new InvalidOperationException(
            $"Layer 3 headless WPF test must never show a window or create a native HWND: {summary}");
    }
}
