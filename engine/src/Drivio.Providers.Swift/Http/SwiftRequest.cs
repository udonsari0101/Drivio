using Drivio.Core.Storage;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift.Http;

/// <summary>One request to the object store, described so that it can be built again for a second attempt.</summary>
internal sealed class SwiftRequest
{
    /// <summary>The method.</summary>
    public required HttpMethod Method { get; init; }

    /// <summary>The escaped path below the storage URL: empty for the account, <c>/container</c>, <c>/container/name</c>.</summary>
    public required string Path { get; init; }

    /// <summary>The escaped query without '?'; <c>null</c> for none.</summary>
    public string? Query { get; init; }

    /// <summary>Short description for messages and logs; no object name, no secret.</summary>
    public required string Operation { get; init; }

    /// <summary>The item the request is about, for failures.</summary>
    public ItemId? Item { get; init; }

    /// <summary>What the request is about, for the error mapping.</summary>
    public SwiftErrorContext ErrorContext { get; init; } = SwiftErrorContext.Item;

    /// <summary>Sets headers on each attempt's message.</summary>
    public Action<HttpRequestMessage>? Configure { get; init; }

    /// <summary>Creates the body of an attempt (a small, repeatable body); <c>null</c> for none.</summary>
    public Func<HttpContent>? Content { get; init; }

    /// <summary>The streamed body of an upload; takes precedence over <see cref="Content"/>.</summary>
    public UploadBody? Body { get; init; }

    /// <summary>Statuses that are returned to the caller instead of being turned into a failure.</summary>
    public IReadOnlyCollection<int> Accept { get; init; } = [];

    /// <summary>
    /// Whether the request may be sent again after the store rejected the token. A body that cannot be
    /// replayed (see <see cref="UploadBody.CanReplay"/>) prevents the repeat on its own.
    /// </summary>
    public bool Repeatable { get; init; } = true;
}
