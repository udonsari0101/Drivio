using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Providers.SugarSync;

/// <summary>Protocol values of the SugarSync REST API and the defaults this package chose.</summary>
/// <remarks>Values marked "own default" are this package's choice; the others come from the service's public developer documentation.</remarks>
internal static class SugarSyncConstants
{
    /// <summary>The provider family this package serves.</summary>
    public const string Family = ProviderFamilies.SugarSync;

    /// <summary>The logger category of the provider; every category of this package starts with the family key.</summary>
    public const string LogCategory = "sugarsync";

    /// <summary>The media type of every XML request and answer, with the character set the service requires.</summary>
    public const string XmlMediaType = "application/xml";

    /// <summary>The media type a new file gets when the caller names none and the extension is unknown.</summary>
    public const string DefaultMediaType = "application/octet-stream";

    /// <summary>The largest page of a collection listing: the service's default <c>max</c> of 500.</summary>
    public const int MaxPageSize = 500;

    /// <summary>Own default: requests the provider wants from all callers together.</summary>
    public const int MaxConcurrency = 4;

    /// <summary>Own default: connections the provider keeps to the service.</summary>
    public const int MaxConnectionsPerServer = 16;

    /// <summary>Own default: buffer of one copy step of an upload or a version roll-back.</summary>
    public const int CopyBufferSize = 81920;

    /// <summary>Own default: the longest name the provider sends (the service documents none).</summary>
    public const int MaxNameLength = 255;

    /// <summary>Own default: how many numbered names "keep both" tries before giving up.</summary>
    public const int MaxRenameAttempts = 1000;

    /// <summary>Own default: how deep the provider walks up the parents of a folder when it checks a move.</summary>
    public const int MaxAncestorDepth = 256;

    /// <summary>Own default: the most characters of an error body kept as the service's message.</summary>
    public const int MaxProviderMessageLength = 300;

    /// <summary>The <c>type</c> attribute of a sub-folder entry of a folder listing.</summary>
    public const string CollectionFolder = "folder";

    /// <summary>The <c>type</c> attribute of a sync-folder entry of the sync-folder or workspace listing.</summary>
    public const string CollectionSyncFolder = "syncFolder";

    /// <summary>The <c>type</c> attribute of a workspace (a computer) of the workspace listing.</summary>
    public const string CollectionWorkspace = "workspace";

    /// <summary>The handle of the drive's top level, which the service has no resource for.</summary>
    public const string RootHandle = "root";

    /// <summary>The secret store key of the saved session (refresh token, access token) in this package's own format.</summary>
    public const string SessionSecretKey = ProviderSecretKeys.Session;

    /// <summary>How long before its expiry an access token is renewed (section 15: token refresh lead).</summary>
    public static readonly TimeSpan TokenRefreshLead = TimeSpan.FromSeconds(EngineLimits.TokenRefreshLeadSeconds);

    /// <summary>Own default: the lifetime assumed for an access token whose answer names no expiry.</summary>
    public static readonly TimeSpan AssumedTokenLifetime = TimeSpan.FromMinutes(30);

    /// <summary>Own default: how long a clean-up request after a failed upload may take.</summary>
    public static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Own default: how long the copy of a folder's children decides that a name is free (<see cref="SugarSyncChildIndex"/>).</summary>
    public static readonly TimeSpan ChildIndexLifetime = TimeSpan.FromSeconds(10);

    /// <summary>Own default: shortest distance between two progress reports of one transfer.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
}
