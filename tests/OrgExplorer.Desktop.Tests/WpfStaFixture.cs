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
    private readonly TaskCompletionSource<Dispatcher> dispatcherReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource threadExited =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExceptionDispatchInfo? staFailure;
    private Dispatcher? dispatcher;
    private Application? application;
    private Thread? staThread;

    public async Task InitializeAsync()
    {
        staThread = new Thread(() =>
        {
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

    internal void AssertNoVisibleWindows()
    {
        if (application is null) return;
        foreach (var candidate in application.Windows.Cast<Window>())
        {
            if (candidate.IsVisible || new WindowInteropHelper(candidate).Handle != IntPtr.Zero)
                throw new InvalidOperationException(
                    $"Layer 3 headless WPF test must never show a window or create a native HWND ({candidate.GetType().Name}).");
        }
    }
}
