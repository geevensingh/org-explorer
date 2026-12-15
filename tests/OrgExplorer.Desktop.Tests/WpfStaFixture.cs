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
                application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                dispatcherReady.TrySetResult(currentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception error)
            {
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
        if (dispatcher is { HasShutdownStarted: false })
        {
            await dispatcher.InvokeAsync(() =>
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
            }).Task.WaitAsync(TimeSpan.FromSeconds(15));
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
        var current = dispatcher ?? throw new InvalidOperationException("WPF STA fixture is not initialized.");
        await current.InvokeAsync(async () =>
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
