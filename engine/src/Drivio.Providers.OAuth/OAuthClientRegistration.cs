using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth;

/// <summary>
/// The OAuth client a sign-in acts as: the client id and, for confidential clients, the secret of the user's
/// own application registration. Confidential: <see cref="ClientSecret"/> is never logged or shown.
/// </summary>
public sealed record OAuthClientRegistration
{
    /// <summary>The registration's key (<see cref="ApplicationKeys"/>).</summary>
    public required string ApplicationKey { get; init; }

    /// <summary>The client id.</summary>
    public required string ClientId { get; init; }

    /// <summary>The client secret; <c>null</c> for a public client.</summary>
    public string? ClientSecret { get; init; }

    /// <summary>The fixed loopback port registered with the service; <c>null</c> when any port may be used.</summary>
    public int? RedirectPort { get; init; }

    /// <summary>The directory (tenant) to sign in against; <c>null</c> for the service's default.</summary>
    public string? Tenant { get; init; }

    /// <summary>
    /// Takes the registration a service needs from the drive's context.
    /// </summary>
    /// <param name="context">The drive's context; its <see cref="ProviderContext.Application"/> is read.</param>
    /// <param name="service">The service that is signed in to.</param>
    /// <returns>The registration.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> created by <see cref="StorageException.RegistrationRequired"/>
    /// when the user has not entered the registration, its client id, or a secret the service requires.
    /// </exception>
    public static OAuthClientRegistration Resolve(ProviderContext context, OAuthServiceDescription service)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Resolve(context.Application, service);
    }

    /// <summary>Takes the registration a service needs from the user's application settings.</summary>
    /// <param name="application">The user's registration as the engine resolved it; <c>null</c> when none was entered.</param>
    /// <param name="service">The service that is signed in to.</param>
    /// <returns>The registration.</returns>
    /// <exception cref="StorageException">See <see cref="Resolve(ProviderContext, OAuthServiceDescription)"/>.</exception>
    public static OAuthClientRegistration Resolve(ProviderApplicationSettings? application, OAuthServiceDescription service)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (application is null
            || !string.Equals(application.Key, service.ApplicationKey, StringComparison.Ordinal)
            || application.ClientId is not { } clientId)
        {
            throw StorageException.RegistrationRequired(service.ApplicationKey, ApplicationFieldKeys.ClientId);
        }

        string? secret = application.ClientSecret;
        if (secret is null && service.RequiresClientSecret)
        {
            throw StorageException.RegistrationRequired(service.ApplicationKey, ApplicationFieldKeys.ClientSecret);
        }

        return new OAuthClientRegistration
        {
            ApplicationKey = service.ApplicationKey,
            ClientId = clientId,
            ClientSecret = secret,
            RedirectPort = application.RedirectPort,
            Tenant = application.Tenant,
        };
    }

    /// <summary>Names the registration only; the secret is confidential.</summary>
    public override string ToString() =>
        $"OAuthClientRegistration {{ ApplicationKey = {ApplicationKey}, HasSecret = {ClientSecret is not null}, RedirectPort = {RedirectPort} }}";
}
