using System.ComponentModel;
using OrgExplorer.Workflow;

namespace OrgExplorer.TestFixtures;

internal static class WorkspaceSignals
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    internal static Task WaitForAsync(WorkspaceViewModel viewModel, Func<bool> predicate,
        TimeSpan? timeout = null, string? message = null) =>
        WaitForCoreAsync(viewModel, task: null, predicate, timeout, message);

    internal static Task WaitForAsync(WorkspaceViewModel viewModel, Task task, Func<bool> predicate,
        TimeSpan? timeout = null, string? message = null) =>
        WaitForCoreAsync(viewModel, task, predicate, timeout, message);

    private static async Task WaitForCoreAsync(WorkspaceViewModel viewModel, Task? task, Func<bool> predicate,
        TimeSpan? timeout, string? message)
    {
        if (task is { IsCompleted: true } || predicate()) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (task is { IsCompleted: true } || predicate()) ready.TrySetResult();
        }
        void OnWorkspaceChanged(object? sender, EventArgs e) => Check();
        void OnPropertyChanged(object? sender, PropertyChangedEventArgs e) => Check();
        viewModel.WorkspaceChanged += OnWorkspaceChanged;
        viewModel.PropertyChanged += OnPropertyChanged;
        try
        {
            Check();
            var wait = task is null ? ready.Task : Task.WhenAny(task, ready.Task);
            await wait.WaitAsync(timeout ?? DefaultTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException error) when (message is not null)
        {
            throw new TimeoutException(message, error);
        }
        finally
        {
            viewModel.WorkspaceChanged -= OnWorkspaceChanged;
            viewModel.PropertyChanged -= OnPropertyChanged;
        }
    }
}
