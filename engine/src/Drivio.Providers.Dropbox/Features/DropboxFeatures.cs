using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox.Features;

/// <summary>The feature objects of one connection, offered exactly when their capability flag is set.</summary>
internal sealed class DropboxFeatures
{
    private readonly DropboxRevisions? _revisions;
    private readonly DropboxTrash? _trash;
    private readonly DropboxShareLinks? _links;
    private readonly DropboxBulkOperations? _bulk;
    private readonly DropboxThumbnails? _thumbnails;

    public DropboxFeatures(DropboxStorageProvider provider, ProviderInfo info, DropboxAccount account, DropboxScopes scopes)
    {
        bool writable = info.Can(ProviderCapabilities.Write);
        if (info.Can(ProviderCapabilities.Revisions))
        {
            _revisions = new DropboxRevisions(provider, canRestore: writable);
        }

        if (info.Can(ProviderCapabilities.Trash))
        {
            _trash = new DropboxTrash(provider, canPurge: info.Can(ProviderCapabilities.PermanentDelete));
        }

        if (info.Can(ProviderCapabilities.ShareLinks))
        {
            _links = new DropboxShareLinks(provider, canChange: scopes.CanWriteSharing, paidAccount: !string.Equals(account.AccountType, "basic", StringComparison.Ordinal));
        }

        if (info.Can(ProviderCapabilities.BulkOperations))
        {
            _bulk = new DropboxBulkOperations(provider);
        }

        if (info.Can(ProviderCapabilities.Thumbnails))
        {
            _thumbnails = new DropboxThumbnails(provider);
        }
    }

    /// <summary>The feature of the given type, or <c>null</c>.</summary>
    public TFeature? Get<TFeature>()
        where TFeature : class, IStorageFeature
    {
        Type type = typeof(TFeature);
        object? feature = type == typeof(IRevisionOperations) ? _revisions
            : type == typeof(ITrashOperations) ? _trash
            : type == typeof(IShareLinkOperations) ? _links
            : type == typeof(IBulkOperations) ? _bulk
            : type == typeof(IThumbnailSource) ? _thumbnails
            : null;
        return feature as TFeature;
    }
}
