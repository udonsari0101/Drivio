namespace Drivio.Providers.SugarSync.Xml;

/// <summary>The answer of the access-token resource (<c>authorization</c>).</summary>
/// <param name="Expiration">When the access token stops being accepted; <c>null</c> when the answer did not say.</param>
/// <param name="User">The address of the signed-in user's resource.</param>
internal sealed record SsAuthorization(DateTimeOffset? Expiration, string? User);

/// <summary>The user resource (<c>user</c>): account, quota and the addresses of the account's collections.</summary>
internal sealed record SsUser
{
    public string? UserName { get; init; }

    public string? Nickname { get; init; }

    public long? QuotaLimit { get; init; }

    public long? QuotaUsage { get; init; }

    /// <summary>The workspaces collection (an address ending in <c>/contents</c>).</summary>
    public string? Workspaces { get; init; }

    /// <summary>The sync-folders collection (an address ending in <c>/contents</c>).</summary>
    public string? SyncFolders { get; init; }

    /// <summary>The "Deleted Files" folder.</summary>
    public string? Deleted { get; init; }

    public string? MagicBriefcase { get; init; }

    public string? WebArchive { get; init; }

    public string? MobilePhotos { get; init; }

    /// <summary>The received-shares list (an address ending in <c>/contents</c>).</summary>
    public string? ReceivedShares { get; init; }

    public string? PublicLinks { get; init; }

    /// <summary>The largest file a public link may be made for, in bytes; <c>null</c> when not stated.</summary>
    public long? MaximumPublicLinkSize { get; init; }
}

/// <summary>A file, from a folder listing (fewer fields) or from the file resource.</summary>
internal sealed record SsFile
{
    public required string Name { get; init; }

    public string? Ref { get; init; }

    public long? Size { get; init; }

    public DateTimeOffset? LastModified { get; init; }

    public DateTimeOffset? TimeCreated { get; init; }

    public string? MediaType { get; init; }

    public bool? PresentOnServer { get; init; }

    /// <summary>The containing folder; only in the file resource.</summary>
    public string? Parent { get; init; }

    /// <summary>Whether a public link exists; only in the file resource.</summary>
    public bool PublicLinkEnabled { get; init; }

    /// <summary>The public link's address when one exists.</summary>
    public string? PublicLinkUrl { get; init; }
}

/// <summary>A folder-like entry: a sub-folder of a listing, a sync folder, a workspace, or the folder resource.</summary>
internal sealed record SsCollection
{
    /// <summary>The <c>type</c> attribute of a listing entry (<c>folder</c>, <c>syncFolder</c>, <c>workspace</c>, ...); the root element's name for the folder resource.</summary>
    public required string Type { get; init; }

    public required string Name { get; init; }

    public string? Ref { get; init; }

    public string? Contents { get; init; }

    public string? Parent { get; init; }

    public DateTimeOffset? TimeCreated { get; init; }
}

/// <summary>One entry of a collection listing: a file or a collection, in document order.</summary>
internal sealed record SsEntry(SsFile? File, SsCollection? Collection);

/// <summary>One page of a collection listing (<c>collectionContents</c>).</summary>
/// <param name="Start">Index of the first entry of the page.</param>
/// <param name="End">Index of the last entry of the page (inclusive).</param>
/// <param name="HasMore">Whether entries follow the page.</param>
/// <param name="Entries">The entries in document order.</param>
internal sealed record SsPage(int Start, int End, bool HasMore, IReadOnlyList<SsEntry> Entries);

/// <summary>A folder another user shared with the signed-in account (<c>receivedShare</c>).</summary>
internal sealed record SsReceivedShare
{
    public required string Name { get; init; }

    public string? Ref { get; init; }

    public string? SharedFolder { get; init; }

    public bool ReadAllowed { get; init; }

    public bool WriteAllowed { get; init; }

    public DateTimeOffset? TimeReceived { get; init; }

    public string? Owner { get; init; }
}

/// <summary>One version of a file (<c>fileVersion</c>).</summary>
internal sealed record SsVersion
{
    public required string Ref { get; init; }

    /// <summary>The size of the content when it is present on the server; otherwise the stored size.</summary>
    public long? Size { get; init; }

    public DateTimeOffset? LastModified { get; init; }

    public string? MediaType { get; init; }

    public bool PresentOnServer { get; init; } = true;
}
