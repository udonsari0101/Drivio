using System.Windows.Threading;

namespace Drivio.App.Engine;

/// <summary>Runs work on the user-interface thread. The one seam through which background events reach view models.</summary>
internal interface IUiDispatcher
{
    /// <summary>True when the caller is on the user-interface thread.</summary>
    /// <returns>Whether no marshalling is needed.</returns>
    bool CheckAccess();

    /// <summary>Queues an action on the user-interface thread and returns at once. Actions run in the order they were posted.</summary>
    /// <param name="action">The action.</param>
    void Post(Action action);

    /// <summary>Runs an action on the user-interface thread and waits for it.</summary>
    /// <param name="action">The action.</param>
    /// <returns>A task that completes when the action ran.</returns>
    Task InvokeAsync(Action action);
}

/// <summary>The user-interface thread of a WPF dispatcher.</summary>
/// <param name="dispatcher">The dispatcher of the user-interface thread.</param>
internal sealed class WpfUiDispatcher(Dispatcher dispatcher) : IUiDispatcher
{
    /// <inheritdoc />
    public bool CheckAccess() => dispatcher.CheckAccess();

    /// <inheritdoc />
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!dispatcher.HasShutdownStarted)
        {
            dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }
    }

    /// <inheritdoc />
    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action).Task;
    }
}
