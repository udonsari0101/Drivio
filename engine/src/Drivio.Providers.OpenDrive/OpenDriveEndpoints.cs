namespace Drivio.Providers.OpenDrive;

/// <summary>
/// Where the provider talks to. The product always uses <see cref="Default"/>; tests point the provider at an
/// in-process fake of the service.
/// </summary>
internal sealed record OpenDriveEndpoints
{
    /// <summary>The public API of the service (API guide, "API base URL").</summary>
    public static OpenDriveEndpoints Default { get; } = new()
    {
        Api = new Uri("https://dev.opendrive.com/api/v1/"),
        Web = new Uri("https://www.opendrive.com/"),
    };

    /// <summary>Base address of the REST API, ending with '/'.</summary>
    public required Uri Api { get; init; }

    /// <summary>The service's web site, for the drive card.</summary>
    public required Uri Web { get; init; }

    /// <summary>
    /// The call that completes a sign-in whose two-step verification is pending. The public API guide names the
    /// pending state (<c>Active2FA</c> of the session) but not the call that answers it; this address and its
    /// parameters (<c>session_id</c>, <c>code</c>) are inferred and kept in this one place.
    /// </summary>
    public string SecondFactorPath { get; init; } = "session/login2fa.json";

    /// <summary>An address on the API.</summary>
    /// <param name="relative">Path and query below the base, without a leading '/'.</param>
    public Uri ApiUri(string relative) => new(Api, relative);
}
