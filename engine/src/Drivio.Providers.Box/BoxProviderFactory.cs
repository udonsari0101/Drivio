using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Box;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Box"/>: Box, through its Content API v2.
/// </summary>
/// <remarks>
/// <para>
/// The storage kind has no connection field: the drive is the signed-in account's "All Files" folder. Sign-in
/// is the authorisation-code flow in the system browser with the user's own application registration
/// (<see cref="ProviderContext.Application"/>; none is built in), through the shared sign-in library; the
/// tokens - including the refresh token the service replaces on every refresh - live in the drive's secrets.
/// </para>
/// <para>
/// There is nothing to load or browse for the form, so <see cref="IProviderFactory.ListChoicesAsync"/> and
/// <see cref="IProviderFactory.BrowseAsync"/> keep their "not supported" defaults; the connection test is the
/// default one. Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class BoxProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Box);

    private readonly BoxEndpoints _endpoints;

    /// <summary>Creates the factory for the service's public hosts.</summary>
    public BoxProviderFactory()
        : this(BoxEndpoints.Default)
    {
    }

    /// <summary>Creates a factory whose providers talk to other addresses (tests).</summary>
    internal BoxProviderFactory(BoxEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.Box;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new BoxStorageProvider(context, _endpoints);
    }

    /// <summary>
    /// Signs the drive in through the system browser, stores the tokens, and reads the account the tokens
    /// belong to for display.
    /// </summary>
    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        OAuthSignInResult signIn = await OAuthSignIn.AuthorizeAsync(context, authorizer, _endpoints.OAuth, null, cancellationToken).ConfigureAwait(false);

        AccountInfo? account = null;
        ILogger logger = context.CreateLogger(BoxConstants.LogCategory);
        try
        {
            account = await ReadAccountAsync(context, signIn.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            // The sign-in itself succeeded and the tokens are stored; the account shows after the first connect.
            BoxLog.AccountAfterSignInFailed(logger, exception.Kind);
        }

        return new AuthorizationResult { Account = account };
    }

    /// <summary>The address of the service's web interface; a cloud drive has no address of its own.</summary>
    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        return new EndpointSummary(_endpoints.Web.Host, _endpoints.Web);
    }

    private async Task<AccountInfo> ReadAccountAsync(ProviderContext context, OAuthToken token, CancellationToken cancellationToken)
    {
        using HttpClient http = ProviderHttp.CreateClient(context, tokens: null, ProviderHttpOptions.Default with { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, _endpoints.ApiUri("users/me?fields=" + BoxConstants.UserFields));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        using HttpResponseMessage response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            BoxError error = await BoxErrors.ReadAsync(response, context.Clock, cancellationToken).ConfigureAwait(false);
            throw BoxErrors.ToException(error, "Reading the signed-in account");
        }

        BoxUser user = await Http.BoxHttp.ReadAsync(response, BoxJsonContext.Default.BoxUser, cancellationToken).ConfigureAwait(false);
        return BoxStorageProvider.ToAccount(user);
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
