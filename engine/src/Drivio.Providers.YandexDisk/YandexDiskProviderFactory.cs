using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.YandexDisk;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.YandexDisk"/>: Yandex Disk through its REST API.
/// </summary>
/// <remarks>
/// <para>
/// The storage kind has no connection field: the drive shows the whole disk of the account that signed in. The
/// sign-in is the browser consent of the shared OAuth helpers (authorisation code with PKCE over a loopback
/// redirect) with the user's own application registration (<see cref="ApplicationKeys.Yandex"/>, client id and
/// secret, from the settings - nothing is built in). The tokens are stored in the drive's secrets.
/// </para>
/// <para>
/// There are no remote lists and no folder browser, so <see cref="IProviderFactory.ListChoicesAsync"/> and
/// <see cref="IProviderFactory.BrowseAsync"/> keep their "not supported" defaults; the connection test is the
/// default one. Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class YandexDiskProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.YandexDisk);

    private static readonly Uri WebInterface = new("https://disk.yandex.com/client/disk");

    private readonly YandexDiskOptions _options;

    /// <summary>Creates the factory for the public service.</summary>
    public YandexDiskProviderFactory()
        : this(YandexDiskOptions.Default)
    {
    }

    /// <summary>Creates the factory for other service addresses (tests).</summary>
    internal YandexDiskProviderFactory(YandexDiskOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.YandexDisk;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new YandexDiskStorageProvider(context, _options);
    }

    /// <summary>
    /// Signs the drive in through the browser and stores its tokens, then reads the account for display (a
    /// failure of that last step is logged and leaves the account empty; the drive's connect reports it).
    /// </summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (the Yandex application registration is missing or was
    /// refused), <see cref="StorageErrorKind.AuthenticationCanceled"/>, <see cref="StorageErrorKind.Timeout"/>,
    /// <see cref="StorageErrorKind.AuthenticationRequired"/>, <see cref="StorageErrorKind.InteractionRequired"/>,
    /// or a connection-level kind.
    /// </exception>
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        await OAuthSignIn.AuthorizeAsync(context, authorizer, _options.OAuth, null, cancellationToken).ConfigureAwait(false);
        ILogger logger = context.CreateLogger(YandexDiskLog.Category);
        YandexDiskLog.SignedIn(logger);

        AccountInfo? account = null;
        try
        {
            IStorageProvider provider = Create(context);
            await using (provider.ConfigureAwait(false))
            {
                await provider.ConnectAsync(cancellationToken).ConfigureAwait(false);
                account = await provider.GetAccountAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception)
        {
            YandexDiskLog.AccountAfterSignInFailed(logger, exception.Kind);
        }

        return new AuthorizationResult
        {
            Account = account,
            Settings = account is null
                ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
                : new Dictionary<string, string>(StringComparer.Ordinal) { [FieldKeys.AccountName] = account.DisplayName }.AsReadOnly(),
        };
    }

    /// <summary>The service's web interface, where the disk of the signed-in account opens.</summary>
    /// <param name="context">The form's current values.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        return new EndpointSummary(WebInterface.AbsoluteUri, WebInterface);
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
