using Drivio.Core.Drives;
using Drivio.Core.Storage;

namespace Drivio.Core.Engine;

/// <summary>The user's choice for a destination name that is already taken.</summary>
/// <param name="Policy">The action for this item, or null to cancel the remaining conflicts.</param>
/// <param name="ApplyToRemaining">Use the same choice for the remaining conflicts in this request.</param>
public sealed record ItemConflictDecision(BulkConflictPolicy? Policy, bool ApplyToRemaining = false);

/// <summary>Resolves name collisions without sending items that have already completed a second time.</summary>
public static class ItemConflictResolver
{
    /// <summary>Runs the original request and asks on the calling UI context about any pending destination conflicts.</summary>
    public static async Task<ItemOperationResult> RunAsync(
        ItemOperationRequest request, Func<ItemOperationRequest, Task<ItemOperationResult>> run,
        Func<string, string, bool, Task<ItemConflictDecision>> ask, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Kind is ItemOperationKind.Copy or ItemOperationKind.Move)
            request = request with { SupportsConflictPrompts = true };
        ItemOperationResult first = await run(request);
        if (first.Conflicts.Count == 0 || first.Error is not null || first.State != ItemOperationState.Completed)
            return first;

        // Use the selection order, even when the storage finished checking the items in parallel.
        var pending = first.Conflicts.CountBy(path => path, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        var ordered = new List<string>(first.Conflicts.Count);
        foreach (string source in request.Sources)
        {
            if (pending.TryGetValue(source, out int count) && count > 0)
            {
                ordered.Add(source);
                pending[source] = count - 1;
            }
        }
        string[] paths = ordered.ToArray();
        if (paths.Length != first.Conflicts.Count ||
            request.Kind is not (ItemOperationKind.Copy or ItemOperationKind.Move) || request.Destination is null)
            return InvalidReply(first);

        ItemOperationResult result = first with { Conflicts = [] };
        for (int index = 0; index < paths.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ItemConflictDecision decision = await ask(paths[index], request.Destination, index + 1 < paths.Length);
            int remaining = paths.Length - index;
            if (decision.Policy is null || cancellationToken.IsCancellationRequested)
                return result with { State = ItemOperationState.Cancelled, Skipped = result.Skipped + remaining };

            int count = decision.ApplyToRemaining ? remaining : 1;
            if (decision.Policy == BulkConflictPolicy.Skip)
            {
                result = result with { Skipped = result.Skipped + count };
            }
            else
            {
                var retry = request with { Sources = paths[index..(index + count)], Conflict = decision.Policy };
                ItemOperationResult next = await run(retry);
                if (next.Conflicts.Count != 0)
                    return InvalidReply(result);

                result = result with
                {
                    State = next.State, Error = next.Error,
                    Total = result.Total + Math.Max(0, next.Total - count),
                    Succeeded = result.Succeeded + next.Succeeded, Failed = result.Failed + next.Failed,
                    Skipped = result.Skipped + next.Skipped,
                    Failures = result.Failures.Concat(next.Failures).Take(100).ToArray(),
                };
                if (next.Error is not null || next.State != ItemOperationState.Completed)
                    return result with { Skipped = result.Skipped + remaining - count };
            }
            index += count;
        }
        return result;
    }

    private static ItemOperationResult InvalidReply(ItemOperationResult result) => result with
    {
        State = ItemOperationState.Failed,
        Error = EngineError.Create(EngineErrorKind.Unknown, "The drive returned an unexpected conflict list."),
    };
}
