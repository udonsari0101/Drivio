using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.SasLsaf.Api;
using Drivio.Providers.SasLsaf.Configuration;

namespace Drivio.Providers.SasLsaf;

internal sealed partial class SasLsafStorageProvider
{
    /// <summary>
    /// The repository keeps every version of a versioned file; versions can be listed and downloaded, but
    /// neither deleted nor made current again through this interface.
    /// </summary>
    private static readonly RevisionSupport VersionSupport = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Download,
        DownloadNameTemplate = "{name} (v{label}){ext}",
    };

    // ------------------------------------------------------------------------------------------ IRevisionOperations

    /// <inheritdoc />
    public RevisionSupport Support => VersionSupport;

    /// <inheritdoc />
    /// <remarks>
    /// The service lists the versions of a file in one answer, so there is one page and no continuation token;
    /// a token passed in (from elsewhere) ends the enumeration. A file that is not under version control has
    /// no versions.
    /// </remarks>
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(
        ItemId item,
        string? continuationToken,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        LsafApiClient api = RequireApi(ProviderCapabilities.Revisions, nameof(IRevisionOperations));
        string handle = FileHandle(item);
        if (continuationToken is not null)
        {
            yield break;
        }

        IReadOnlyList<LsafVersion> versions = await api.ListVersionsAsync(RestPath(handle), item, cancellationToken).ConfigureAwait(false);
        List<LsafVersion> ordered = NewestFirst(versions);
        LsafVersion? current = ordered.FirstOrDefault(version => version.Latest) ?? ordered.FirstOrDefault();
        var revisions = new List<Revision>(ordered.Count);
        foreach (LsafVersion version in ordered)
        {
            revisions.Add(new Revision
            {
                Id = version.Label,
                Label = version.Label,
                Comment = version.Comment,
                Author = version.CreatedBy,
                ModifiedUtc = version.Created,
                Size = version.Size,
                State = ReferenceEquals(version, current) ? RevisionState.Current : RevisionState.None,
                Actions = RevisionActions.Download,
            });
        }

        yield return new RevisionPage(revisions, null);
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count, nameof(length));
        }

        Enter(cancellationToken);
        LsafApiClient api = RequireApi(ProviderCapabilities.Revisions, nameof(IRevisionOperations));
        string handle = FileHandle(item);
        return await api.OpenContentAsync(RestPath(handle), revisionId, offset, length, item, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/>: the service offers no roll back.</exception>
    public Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken) =>
        Unsupported<StorageItem>(nameof(RestoreRevisionAsync), cancellationToken);

    /// <inheritdoc />
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/>: versions cannot be deleted.</exception>
    public Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken) =>
        Unsupported<bool>(nameof(DeleteRevisionAsync), cancellationToken);

    /// <inheritdoc />
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/>: versions cannot be deleted.</exception>
    public Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken) =>
        Unsupported<bool>(nameof(DeleteAllRevisionsAsync), cancellationToken);

    /// <inheritdoc />
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/>: there are no service-specific actions.</exception>
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Unsupported<RevisionActionResult>(nameof(InvokeCustomActionAsync), cancellationToken);

    // ------------------------------------------------------------------------------------------ ICheckOutOperations

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="CheckOutState.CheckOutRequired"/> stays <c>false</c>: the interface does not publish such a
    /// rule. When the server enforces one, a change of a versioned file that is not checked out fails with
    /// <see cref="StorageErrorKind.CheckedOut"/>.
    /// </remarks>
    public async Task<CheckOutState> GetCheckOutStateAsync(ItemId item, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        LsafApiClient api = RequireApi(ProviderCapabilities.CheckOut, nameof(ICheckOutOperations));
        string handle = Handle(item, nameof(item));
        LsafItem details = await api.GetItemAsync(LsafArea.Repository, RestPath(handle), item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        return new CheckOutState
        {
            IsCheckedOut = details.CheckedOut,
            IsCheckedOutByCaller = details.CheckedOut && IsCaller(details.CheckedOutBy, api),
            CheckedOutBy = details.CheckedOut ? details.CheckedOutBy : null,
            CheckOutRequired = false,
            IsVersioned = details.Versioned,
        };
    }

    /// <inheritdoc />
    public Task<StorageItem> CheckOutAsync(ItemId item, CancellationToken cancellationToken) =>
        RunCheckOutActionAsync(item, LsafRoutes.CheckOutAction, [], LsafOperation.CheckOut, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="CheckInKind.Minor"/> and <see cref="CheckInKind.Major"/> ask for that kind of version,
    /// <see cref="CheckInKind.Default"/> leaves the choice to the service. <see cref="CheckInKind.Overwrite"/>
    /// fails with <see cref="StorageErrorKind.NotSupported"/>: the repository always keeps the earlier version.
    /// </remarks>
    public Task<StorageItem> CheckInAsync(ItemId item, CheckInRequest? request, CancellationToken cancellationToken)
    {
        var parameters = new List<KeyValuePair<string, string>>(2);
        if (request?.Comment is { Length: > 0 } comment)
        {
            parameters.Add(new("comment", comment));
        }

        switch (request?.Kind ?? CheckInKind.Default)
        {
            case CheckInKind.Minor:
                parameters.Add(new("version", "MINOR"));
                break;
            case CheckInKind.Major:
                parameters.Add(new("version", "MAJOR"));
                break;
            case CheckInKind.Overwrite:
                return Unsupported<StorageItem>("a check-in that replaces the latest version", cancellationToken);
        }

        return RunCheckOutActionAsync(item, LsafRoutes.CheckInAction, parameters, LsafOperation.CheckIn, cancellationToken);
    }

    /// <inheritdoc />
    public Task<StorageItem> UndoCheckOutAsync(ItemId item, CancellationToken cancellationToken) =>
        RunCheckOutActionAsync(item, LsafRoutes.UndoCheckOutAction, [], LsafOperation.UndoCheckOut, cancellationToken);

    private async Task<StorageItem> RunCheckOutActionAsync(
        ItemId item,
        string action,
        IReadOnlyList<KeyValuePair<string, string>> parameters,
        LsafOperation operation,
        CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        LsafApiClient api = RequireApi(ProviderCapabilities.CheckOut, nameof(ICheckOutOperations));
        string handle = Handle(item, nameof(item));
        string path = RestPath(handle);
        LsafActionResult result = await api.RunActionAsync(path, action, parameters, operation, item, cancellationToken).ConfigureAwait(false);

        StorageItem current = await _inner.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        LsafItem? details = result.Item
            ?? await api.GetItemAsync(LsafArea.Repository, path, item, cancellationToken).ConfigureAwait(false);
        return Merge(current, details, api);
    }

    // ------------------------------------------------------------------------------------------ helpers

    /// <summary>The handle of a file; versions of folders do not exist (<see cref="StorageErrorKind.NotSupported"/>).</summary>
    private static string FileHandle(ItemId item)
    {
        string handle = Handle(item, nameof(item));
        return IsFolderHandle(handle) ? throw StorageException.NotSupported("versions of folders") : handle;
    }

    /// <summary>A faulted task for an action the service does not offer (after the usual entry checks).</summary>
    private Task<T> Unsupported<T>(string operation, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return Task.FromException<T>(new ObjectDisposedException(GetType().FullName));
        }

        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<T>(cancellationToken)
            : Task.FromException<T>(StorageException.NotSupported(operation));
    }

    /// <summary>Versions newest first: by their numeric label ("2.0" before "1.10" before "1.9"), then by time.</summary>
    internal static List<LsafVersion> NewestFirst(IEnumerable<LsafVersion> versions)
    {
        var list = versions.ToList();
        list.Sort(static (a, b) =>
        {
            int byLabel = CompareLabels(b.Label, a.Label);
            return byLabel != 0 ? byLabel : Nullable.Compare(b.Created, a.Created);
        });
        return list;
    }

    private static int CompareLabels(string left, string right)
    {
        string[] a = left.Split('.');
        string[] b = right.Split('.');
        int count = Math.Min(a.Length, b.Length);
        for (int i = 0; i < count; i++)
        {
            bool numericA = long.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out long x);
            bool numericB = long.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out long y);
            int result = numericA && numericB ? x.CompareTo(y) : string.CompareOrdinal(a[i], b[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return a.Length.CompareTo(b.Length);
    }
}
