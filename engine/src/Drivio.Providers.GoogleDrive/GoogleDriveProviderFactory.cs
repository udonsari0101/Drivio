using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.GoogleDrive;

/// <summary>Settings keys of this family that the catalogue does not define (yet).</summary>
public static class GoogleDriveFieldKeys
{
    /// <summary>
    /// The id of one shared drive to mount when the location is "shared drives"; without it every shared drive
    /// appears as a top-level folder. Its choices come from <see cref="GoogleDriveProviderFactory.ListChoicesAsync"/>.
    /// </summary>
    public const string SharedDrive = "sharedDrive";
}

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.GoogleDrive"/>: Google Drive: consumer accounts and Google Workspace, with shared drives and shared items.
/// </summary>
/// <remarks>
/// One implementation serves the Google Drive and Google Workspace entries and the two legacy entries whose
/// function became a location (shared with me, one shared drive). The sign-in is the browser consent of
/// <see cref="OAuthServices.GoogleDrive"/> with the user's own application registration; the form's folder
/// browser lists My Drive, the items shared with the account and the shared drives, and accepts pasted
/// folder links.
/// </remarks>
public sealed class GoogleDriveProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.GoogleDrive);

    private readonly GoogleDriveEndpoints _endpoints;

    /// <summary>Creates the factory for the public service.</summary>
    public GoogleDriveProviderFactory()
        : this(GoogleDriveEndpoints.Default)
    {
    }

    /// <summary>Creates a factory whose providers talk to other endpoints (tests).</summary>
    internal GoogleDriveProviderFactory(GoogleDriveEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.GoogleDrive;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new GoogleDriveStorageProvider(context, _endpoints);
    }

    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        ILogger logger = context.CreateLogger(ProviderFamilies.GoogleDrive);
        await OAuthSignIn.AuthorizeAsync(context, authorizer, _endpoints.OAuth, null, cancellationToken).ConfigureAwait(false);
        GoogleDriveLog.SignedIn(logger, context.StorageKey);

        AccountInfo? account = null;
        try
        {
            DriveApi api = DriveApi.Create(context, _endpoints);
            await using (api.ConfigureAwait(false))
            {
                await api.Session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                DriveAbout about = await api.GetAboutAsync(cancellationToken).ConfigureAwait(false);
                bool business = string.Equals(context.Preset.GetValue(PresetKeys.AccountType), "business", StringComparison.Ordinal);
                account = GoogleDriveStorageProvider.ToAccount(about.User, business);
            }
        }
        catch (StorageException exception)
        {
            // The tokens are stored; the account is only shown on the drive and is read again at connect.
            GoogleDriveLog.AccountAfterSignInFailed(logger, exception.Kind, exception);
        }

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if ((account?.Email ?? account?.DisplayName) is { Length: > 0 } accountName)
        {
            settings[FieldKeys.AccountName] = accountName;
        }

        return new AuthorizationResult { Account = account, Settings = settings.AsReadOnly() };
    }

    /// <inheritdoc />
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        if (!string.Equals(fieldKey, GoogleDriveFieldKeys.SharedDrive, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync) + " " + fieldKey);
        }

        DriveApi api = DriveApi.Create(context, _endpoints);
        await using (api.ConfigureAwait(false))
        {
            await api.Session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            string? search = request?.SearchText is { Length: > 0 } text ? "name contains " + DriveSearch.Literal(text) : null;
            SharedDriveList drives = await api.ListDrivesAsync(search, DriveLimits.MaxDrivePageSize, request?.ContinuationToken, cancellationToken).ConfigureAwait(false);
            var choices = new List<RemoteChoice>();
            foreach (SharedDrive drive in drives.Drives ?? [])
            {
                if (DriveHandle.IsValidFileId(drive.Id))
                {
                    choices.Add(new RemoteChoice
                    {
                        Value = drive.Id!,
                        Label = drive.Name ?? drive.Id!,
                    });
                }
            }

            request?.Progress?.Report(choices.Count);
            return new RemoteChoiceList(choices, drives.NextPageToken);
        }
    }

    /// <inheritdoc />
    public async Task<RemoteFolderPage> BrowseAsync(ProviderContext context, RemoteFolderRequest request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(request.FieldKey, FieldKeys.Folder, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(BrowseAsync) + " " + request.FieldKey);
        }

        DriveApi api = DriveApi.Create(context, _endpoints);
        await using (api.ConfigureAwait(false))
        {
            await api.Session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return await DriveFolderBrowser.BrowseAsync(api, request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<RemoteFolderLink> ResolveFolderLinkAsync(ProviderContext context, string fieldKey, string link, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        ArgumentNullException.ThrowIfNull(link);
        if (!string.Equals(fieldKey, FieldKeys.Folder, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ResolveFolderLinkAsync) + " " + fieldKey);
        }

        DriveLinkTarget target = DriveLinks.Parse(link, _endpoints.WebBase)
            ?? throw StorageException.InvalidConfiguration(fieldKey, "the text is not a Google Drive folder link");
        if (target.IsFileAddress)
        {
            throw StorageException.InvalidConfiguration(fieldKey, "the link opens a file, not a folder");
        }

        DriveApi api = DriveApi.Create(context, _endpoints);
        await using (api.ConfigureAwait(false))
        {
            await api.Session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return await DriveFolderBrowser.ResolveAsync(api, target, link, fieldKey, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        DriveLocation location;
        try
        {
            location = DriveLocation.Resolve(context);
        }
        catch (StorageException)
        {
            // The settings are still incomplete: nothing to show yet.
            return null;
        }

        Uri web = _endpoints.WebBase;
        Uri address;
        if (location.Folder is { } folder)
        {
            address = Uri.TryCreate(folder.WebUrl, UriKind.Absolute, out Uri? folderUri) && folderUri.Scheme == Uri.UriSchemeHttps
                ? folderUri
                : new Uri(web, "drive/folders/" + Uri.EscapeDataString(folder.Id));
        }
        else if (location.SharedDriveId is { } driveId)
        {
            address = new Uri(web, "drive/folders/" + Uri.EscapeDataString(driveId));
        }
        else
        {
            address = location.SubKind switch
            {
                SubKindKeys.SharedWithMe => new Uri(web, "drive/shared-with-me"),
                SubKindKeys.SharedDrives => new Uri(web, "drive/shared-drives"),
                _ => new Uri(web, "drive/my-drive"),
            };
        }

        return new EndpointSummary(address.GetLeftPart(UriPartial.Path), address);
    }

    private void CheckFamily(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Family, Family, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The storage kind '{context.StorageKey}' belongs to the provider family '{context.Family}', not to '{Family}'.",
                nameof(context));
        }
    }
}
