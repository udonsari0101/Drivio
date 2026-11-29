using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Crypto;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

/// <summary>
/// Public links (<c>l</c>): a file link is the public handle with the file key after '#'; a folder link
/// needs the folder shared with the pseudo-user <c>EXP</c> first (<c>s2</c> with a share key and the keys of
/// everything below, encrypted with it) and carries the share key after '#'. Anyone with the link can open
/// it; the service offers neither roles nor (for every account) expiry or passwords through this interface,
/// so those requests are refused. One link per item: the public handle is the link's id.
/// </summary>
internal sealed class MegaShareLinks : IShareLinkOperations
{
    private const string ExportUser = "EXP";

    private readonly MegaStorageProvider _provider;

    public MegaShareLinks(MegaStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public ShareLinkSupport Support { get; } = new()
    {
        WebLinks = false,
        ReadLinks = true,
        CreateLinks = true,
        RevokeLinks = true,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View],
        Expiration = false,
        Password = false,
    };

    /// <inheritdoc />
    public Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        MegaTree tree = connection.Tree;
        MegaNode node = MegaStorageProvider.RequireVisible(tree, item);
        return Task.FromResult(new ItemLinks
        {
            ShareLinks = node.PublicHandle is { } publicHandle && LinkOf(tree, node, publicHandle) is { } link ? [link] : [],
        });
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone))
        {
            throw StorageException.NotSupported("a link for an audience other than anyone with the link");
        }

        if (request.Role is not (ShareLinkRole.Default or ShareLinkRole.View))
        {
            throw StorageException.NotSupported("a link that allows changes");
        }

        if (request.ExpiresUtc is not null || request.Password is not null)
        {
            throw StorageException.NotSupported("a link with an expiry or a password");
        }

        MegaTree tree = connection.Tree;
        MegaNode node = MegaStorageProvider.RequireVisible(tree, item);
        if (string.Equals(node.Handle, tree.RootHandle, StringComparison.Ordinal))
        {
            throw StorageException.AccessDenied("share the root of the drive", item);
        }

        MegaStorageProvider.RequireOwn(tree, node);

        if (node.PublicHandle is { } existing && request.ReuseExisting && LinkOf(tree, node, existing) is { } known)
        {
            return known;
        }

        if (node.IsContainer)
        {
            await ShareForExportAsync(connection, node, cancellationToken).ConfigureAwait(false);
        }

        string publicHandle = await connection.Api.CommandAsync(
            new JsonObject { ["a"] = "l", ["n"] = node.Handle },
            MegaErrorContext.Item,
            result => result.ValueKind == JsonValueKind.String && result.GetString() is { Length: > 0 } text ? text : throw MegaApi.InvalidAnswer("l"),
            cancellationToken,
            node.Handle).ConfigureAwait(false);
        tree.SetPublicHandle(node.Handle, publicHandle);
        return LinkOf(tree, tree.Get(node.Handle) ?? node, publicHandle) ?? throw MegaApi.InvalidAnswer("l");
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        MegaTree tree = connection.Tree;
        if (item.IsEmpty || tree.GetVisible(item.Value) is not { } node)
        {
            return;
        }

        if (node.PublicHandle is null || (linkId is not null && !string.Equals(linkId, node.PublicHandle, StringComparison.Ordinal)))
        {
            return;
        }

        try
        {
            await connection.Api.CommandAsync(new JsonObject { ["a"] = "l", ["n"] = node.Handle, ["d"] = 1 }, MegaErrorContext.Item, cancellationToken, node.Handle).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Removed elsewhere already.
        }

        if (node.IsContainer)
        {
            var share = new JsonObject { ["u"] = ExportUser };
            try
            {
                await connection.Api.CommandAsync(
                    new JsonObject { ["a"] = "s2", ["n"] = node.Handle, ["s"] = new JsonArray(share) },
                    MegaErrorContext.Item,
                    cancellationToken,
                    node.Handle).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
            {
                // The export share is gone already.
            }
        }

        tree.SetPublicHandle(node.Handle, null);
    }

    /// <summary>Shares a folder with the export pseudo-user, with a share key and the keys of everything below it.</summary>
    private async Task ShareForExportAsync(MegaConnection connection, MegaNode folder, CancellationToken cancellationToken)
    {
        MegaTree tree = connection.Tree;
        byte[] masterKey = tree.Keys.MasterKey;
        byte[] shareKey = tree.GetShareKey(folder.Handle) ?? MegaCrypto.NewFolderKey();
        List<MegaNode> subtree = tree.GetSubtree(folder.Handle).FindAll(node => node.Key is not null);
        var command = new JsonObject
        {
            ["a"] = "s2",
            ["n"] = folder.Handle,
            ["s"] = new JsonArray(new JsonObject { ["u"] = ExportUser, ["r"] = 0 }),
            ["ok"] = MegaCrypto.WrapKey(shareKey, masterKey),
            ["ha"] = MegaCrypto.HandleAuth(folder.Handle, masterKey),
            ["cr"] = MegaStorageProvider.BuildShareKeys([(folder.Handle, shareKey)], subtree),
        };

        await connection.Api.CommandAsync(command, MegaErrorContext.Item, cancellationToken, folder.Handle).ConfigureAwait(false);
        tree.SetOutShare(folder.Handle, shareKey);
    }

    /// <summary>The link of a node with a public handle; <c>null</c> when the key that belongs in it is unknown.</summary>
    private static ShareLink? LinkOf(MegaTree tree, MegaNode node, string publicHandle)
    {
        byte[]? key = node.IsFile ? node.Key : tree.GetShareKey(node.Handle);
        if (key is null)
        {
            return null;
        }

        string kind = node.IsFile ? "file" : "folder";
        return new ShareLink
        {
            Id = publicHandle,
            Url = new Uri(MegaConstants.LinkBase + kind + "/" + publicHandle + "#" + MegaBase64.Encode(key)),
            Audience = ShareLinkAudience.Anyone,
            Role = ShareLinkRole.View,
        };
    }
}
