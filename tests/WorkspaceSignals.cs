using System.ComponentModel;
using OrgExplorer.Workflow;

namespace OrgExplorer.TestFixtures;

internal static class WorkspaceSignals
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    internal static async Task WaitForAsync(WorkspaceViewModel viewModel, Func<bool> predicate,
        TimeSpan? timeout = null, string? message = null)
    {
        if (predicate()) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (predicate()) ready.TrySetResult();
        }
        void OnWorkspaceChanged(object? sender, EventArgs e) => Check();
        void OnPropertyChanged(object? sender, PropertyChangedEventArgs e) => Check();
        viewModel.WorkspaceChanged += OnWorkspaceChanged;
        viewModel.PropertyChanged += OnPropertyChanged;
        try
        {
            Check();
            await ready.Task.WaitAsync(timeout ?? DefaultTimeout).ConfigureAwait(false);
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

    internal static async Task WaitForAsync(WorkspaceViewModel viewModel, Task task, Func<bool> predicate,
        TimeSpan? timeout = null, string? message = null)
    {
        if (task.IsCompleted || predicate()) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (task.IsCompleted || predicate()) ready.TrySetResult();
        }
        void OnWorkspaceChanged(object? sender, EventArgs e) => Check();
        void OnPropertyChanged(object? sender, PropertyChangedEventArgs e) => Check();
        viewModel.WorkspaceChanged += OnWorkspaceChanged;
        viewModel.PropertyChanged += OnPropertyChanged;
        try
        {
            Check();
            var limit = timeout ?? DefaultTimeout;
            var winner = await Task.WhenAny(task, ready.Task).WaitAsync(limit).ConfigureAwait(false);
            if (!ReferenceEquals(winner, task) && !predicate() && !task.IsCompleted)
                await ready.Task.WaitAsync(limit).ConfigureAwait(false);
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
