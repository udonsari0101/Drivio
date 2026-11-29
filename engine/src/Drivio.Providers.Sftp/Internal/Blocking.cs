namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// Runs the few calls of the SSH library that exist only in a blocking form (connecting, setting attributes,
/// the rename extension) on threads of their own, so that no thread of the shared pool waits for the network.
/// </summary>
internal static class Blocking
{
    /// <summary>
    /// Runs <paramref name="action"/> on a dedicated thread. When <paramref name="cancellationToken"/> fires,
    /// <paramref name="abort"/> is invoked to make the blocking call return (for example by closing the
    /// connection), and the task ends as cancelled once the call has returned. Without an abort action the
    /// task ends as cancelled at once and the call finishes in the background; its outcome is observed.
    /// </summary>
    public static Task RunAsync(Action action, CancellationToken cancellationToken, Action? abort = null) =>
        RunAsync<bool>(
            () =>
            {
                action();
                return true;
            },
            cancellationToken,
            abort);

    /// <inheritdoc cref="RunAsync(Action, CancellationToken, Action?)"/>
    public static async Task<T> RunAsync<T>(Func<T> function, CancellationToken cancellationToken, Action? abort = null)
    {
        ArgumentNullException.ThrowIfNull(function);
        cancellationToken.ThrowIfCancellationRequested();
        Task<T> work = Task.Factory.StartNew(
            function,
            CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

        if (!cancellationToken.CanBeCanceled)
        {
            return await work.ConfigureAwait(false);
        }

        if (abort is null)
        {
            try
            {
                return await work.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !work.IsCompleted)
            {
                // The call goes on in the background until the library's own time limit; its failure, if
                // any, has nobody left to report to and is observed here so that it does not surface later.
                _ = work.ContinueWith(
                    static finished => _ = finished.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw;
            }
        }

        using (cancellationToken.UnsafeRegister(static state => ((Action)state!).Invoke(), abort))
        {
            try
            {
                return await work.ConfigureAwait(false);
            }
            catch (Exception exception) when (cancellationToken.IsCancellationRequested && exception is not OperationCanceledException)
            {
                throw new OperationCanceledException("The operation was cancelled.", exception, cancellationToken);
            }
        }
    }
}
