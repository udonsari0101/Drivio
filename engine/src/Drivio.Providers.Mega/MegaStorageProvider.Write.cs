using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Crypto;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

internal sealed partial class MegaStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// The service needs the length in advance (<c>u</c> hands out an upload address for it). The content is
    /// encrypted while it streams to the address; only when all of it arrived is the node created
    /// (<c>p</c>), so a failed or cancelled upload leaves nothing under the target name. New content for an
    /// existing file is a new node that replaces the old one (<c>ov</c>: the service keeps the old one as an
    /// earlier version); the returned item has the new handle.
    /// </remarks>
    public async Task<StorageItem> UploadAsync(UploadTarget target, Stream content, long? length, UploadOptions? options, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length is not { } total)
        {
            throw StorageException.NotSupported("an upload without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(length));
        UploadPlan plan = PlanUpload(connection, target, options);
        Uri address = await RequestUploadAddressAsync(connection, total, cancellationToken).ConfigureAwait(false);
        using var upload = new MegaUpload(connection.Api, address, total, _context.Timeouts.Request, _clock, _logger, plan.Label);
        await upload.SendAsync(content, total, progress, 0, cancellationToken).ConfigureAwait(false);
        return await CompleteUploadAsync(connection, upload, plan, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Parts go in order (the chunk MACs are computed over the content in order); a part may be sent again
    /// after a failure, from <see cref="IUploadSession.CommittedBytes"/>. The session lives in this process
    /// only: the MACs of the parts already sent cannot be recovered from the service.
    /// </remarks>
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (totalLength is not { } total)
        {
            throw StorageException.NotSupported("an upload session without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(totalLength));
        UploadPlan plan = PlanUpload(connection, target, options);
        Uri address = await RequestUploadAddressAsync(connection, total, cancellationToken).ConfigureAwait(false);
        var upload = new MegaUpload(connection.Api, address, total, _context.Timeouts.Request, _clock, _logger, plan.Label);
        return new MegaUploadSession(this, connection, upload, plan, options);
    }

    /// <summary>Where an upload goes: the folder, the name, and the file it replaces.</summary>
    internal sealed record UploadPlan(string Folder, string Name, string? Replaces, ConflictPolicy Conflict, bool IsReplace)
    {
        /// <summary>What log messages name: the folder handle, never the name.</summary>
        public string Label => Replaces ?? Folder;
    }

    /// <summary>Checks the target and applies the conflict rule as far as it can be applied before the content is sent.</summary>
    private static UploadPlan PlanUpload(MegaConnection connection, UploadTarget target, UploadOptions options)
    {
        MegaTree tree = connection.Tree;
        if (target.IsReplace)
        {
            MegaNode existing = RequireVisible(tree, target.Existing!.Value);
            if (!existing.IsFile)
            {
                throw StorageException.WrongItemType(target.Existing.Value, ItemKind.File);
            }

            RequireModify(tree, existing);
            return new UploadPlan(existing.Parent!, existing.Name!, existing.Handle, ConflictPolicy.Replace, IsReplace: true);
        }

        string name = target.Name!;
        CheckName(name);
        MegaNode folder = RequireVisible(tree, target.Parent!.Value);
        if (folder.IsFile)
        {
            throw StorageException.WrongItemType(target.Parent.Value, ItemKind.Folder);
        }

        RequireAdd(tree, folder);
        return ResolveUploadName(tree, folder.Handle, name, options.Conflict);
    }

    /// <summary>Applies the conflict rule of a new child against the current copy of the tree.</summary>
    private static UploadPlan ResolveUploadName(MegaTree tree, string folder, string name, ConflictPolicy conflict)
    {
        List<MegaNode> taken = tree.FindChildren(folder, name);
        if (taken.Count == 0)
        {
            return new UploadPlan(folder, name, null, conflict, IsReplace: false);
        }

        switch (conflict)
        {
            case ConflictPolicy.Fail:
                throw StorageException.AlreadyExists(new ItemId(folder), name);
            case ConflictPolicy.Rename:
                return new UploadPlan(folder, FreeName(tree, folder, name), null, conflict, IsReplace: false);
            default:
                if (taken.Exists(node => node.IsContainer))
                {
                    throw new StorageException(StorageErrorKind.WrongItemType, $"'{name}' is a folder and cannot be replaced by a file.") { ItemId = new ItemId(folder) };
                }

                MegaNode newest = tree.FindChild(folder, name)!;
                return new UploadPlan(folder, name, newest.Handle, conflict, IsReplace: false);
        }
    }

    /// <summary>Asks the service for an upload address for content of a length (<c>u</c>).</summary>
    private static Task<Uri> RequestUploadAddressAsync(MegaConnection connection, long length, CancellationToken cancellationToken) =>
        connection.Api.CommandAsync(
            new JsonObject { ["a"] = "u", ["s"] = length, ["ssl"] = 2 },
            MegaErrorContext.Upload,
            result => Uri.TryCreate(MegaJson.GetString(result, "p"), UriKind.Absolute, out Uri? address) && address.Scheme is "http" or "https"
                ? address
                : throw MegaApi.InvalidAnswer("u"),
            cancellationToken);

    /// <summary>
    /// Creates the node of a finished upload: packs the file key with the condensed MAC, encrypts the
    /// attributes (name and fingerprint with the modification time) and puts the node, replacing the file the
    /// plan names. The conflict rule is checked again, because the folder may have changed meanwhile.
    /// </summary>
    internal async Task<StorageItem> CompleteUploadAsync(MegaConnection connection, MegaUpload upload, UploadPlan plan, UploadOptions options, CancellationToken cancellationToken)
    {
        if (upload.CompletionHandle is not { } completion || upload.Committed != upload.Length)
        {
            throw new InvalidOperationException("The upload is not complete: send every part first.");
        }

        MegaTree tree = connection.Tree;
        string folder = plan.Folder;
        string name = plan.Name;
        string? replaces = plan.Replaces;
        if (plan.IsReplace)
        {
            MegaNode existing = tree.GetVisible(replaces!) ?? throw StorageException.NotFound(new ItemId(replaces!));
            folder = existing.Parent!;
        }
        else
        {
            UploadPlan current = ResolveUploadName(tree, folder, name, plan.Conflict);
            name = current.Name;
            replaces = current.Replaces;
        }

        if (tree.GetVisible(folder) is not { IsContainer: true } destination)
        {
            throw StorageException.NotFound(new ItemId(folder));
        }

        RequireAdd(tree, destination);
        if (replaces is not null)
        {
            RequireModify(tree, tree.GetVisible(replaces) ?? throw StorageException.NotFound(new ItemId(replaces)));
        }

        byte[] fileKey = MegaCrypto.PackFileKey(upload.AesKey, upload.Nonce, upload.FinishMac());
        DateTimeOffset modified = options.ModifiedUtc ?? _clock.GetUtcNow();
        var attributes = new JsonObject { ["n"] = name, ["c"] = upload.BuildFingerprint(modified) };
        var node = new JsonObject
        {
            ["h"] = completion,
            ["t"] = MegaNodeType.File,
            ["a"] = MegaCrypto.EncryptAttributes(attributes, fileKey),
            ["k"] = MegaCrypto.WrapKey(fileKey, tree.Keys.MasterKey),
        };

        if (replaces is not null)
        {
            node["ov"] = replaces;
        }

        MegaNode created = await PutNodeAsync(connection, folder, node, fileKey, MegaErrorContext.Upload, cancellationToken).ConfigureAwait(false);
        if (replaces is not null && tree.Get(replaces) is { } old)
        {
            // The replaced file is now an earlier version of the new one.
            tree.Replace(old with { Parent = created.Handle });
        }

        return tree.ToItem(tree.Get(created.Handle) ?? created);
    }
}
