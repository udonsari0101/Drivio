using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Dropbox.Api;

/// <summary>
/// The asynchronous jobs of the batch routes: a launch answers either the finished result
/// (<c>.tag = complete</c>) or a job id (<c>.tag = async_job_id</c>) that is polled on the matching check
/// route until it is complete or failed. Polls back off from a quarter second to five seconds.
/// </summary>
internal static class DropboxJobs
{
    /// <summary>Launches a job and waits for its result.</summary>
    /// <param name="api">The API.</param>
    /// <param name="launchRoute">The launching route, for example <c>files/move_batch_v2</c>.</param>
    /// <param name="args">The launch arguments.</param>
    /// <param name="checkRoute">The polling route, for example <c>files/move_batch/check_v2</c>.</param>
    /// <param name="operation">Short description for messages.</param>
    /// <param name="clock">The clock of the pauses.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="onPoll">Called before every poll (progress); may be <c>null</c>.</param>
    /// <param name="cancellationToken">Stops waiting; the service may still finish the job.</param>
    /// <returns>The document of the completed job (the members of <c>complete</c>).</returns>
    public static async Task<JsonElement> RunAsync(
        DropboxApi api,
        string launchRoute,
        byte[] args,
        string checkRoute,
        string operation,
        TimeProvider clock,
        ILogger logger,
        Action? onPoll,
        CancellationToken cancellationToken)
    {
        JsonElement launch = await api.CallAsync(launchRoute, args, operation, null, cancellationToken).ConfigureAwait(false);
        if (Outcome(launch, checkRoute, operation) is { } done)
        {
            return done;
        }

        string jobId = DropboxJson.String(launch, "async_job_id")
            ?? throw new StorageException(StorageErrorKind.Transient, $"{operation}: the service answered neither a result nor a job.");
        byte[] poll = DropboxJson.Object("async_job_id", jobId);
        TimeSpan delay = DropboxConstants.JobPollInitialDelay;
        for (int round = 1; ; round++)
        {
            await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
            onPoll?.Invoke();
            DropboxLog.JobPolling(logger, launchRoute, round);
            JsonElement status = await api.CallAsync(checkRoute, poll, operation, null, cancellationToken).ConfigureAwait(false);
            if (Outcome(status, checkRoute, operation) is { } result)
            {
                return result;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, DropboxConstants.JobPollMaximumDelay.Ticks));
        }
    }

    /// <summary>The result of a finished job, <c>null</c> while it runs; a failed job throws.</summary>
    private static JsonElement? Outcome(JsonElement status, string route, string operation)
    {
        switch (DropboxJson.Tag(status))
        {
            case "complete":
                return status.TryGetProperty("complete", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object ? nested : status;
            case "failed":
                JsonElement reason = status.TryGetProperty("failed", out JsonElement failed) ? failed : status;
                throw DropboxErrors.ToException(DropboxErrors.FromUnion(reason, route), operation);
            case "in_progress" or "async_job_id":
                return null;
            default:
                throw new StorageException(StorageErrorKind.Transient, $"{operation}: the service reported an unknown job state.");
        }
    }
}
