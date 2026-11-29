using System.Globalization;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// The connection values of a drive, read from its context: the API keys of the company (service and service
/// key, shown in the company's administration pages once the API is switched on), the company code, the
/// user's id and password, and the API server.
/// </summary>
/// <remarks>The secrets are kept for the sign-in; <see cref="ToString"/> never shows them.</remarks>
internal sealed record DirectCloudSettings
{
    /// <summary>The API server, without a trailing slash.</summary>
    public required Uri ApiBase { get; init; }

    /// <summary>The <c>service</c> of the API keys.</summary>
    public required string Service { get; init; }

    /// <summary>The <c>service_key</c> of the API keys. Confidential.</summary>
    public required string ServiceKey { get; init; }

    /// <summary>The company code (the documented <c>code</c>, "company ID").</summary>
    public required string Company { get; init; }

    /// <summary>The user id (the documented <c>id</c>).</summary>
    public required string UserId { get; init; }

    /// <summary>The user's password. Confidential.</summary>
    public required string Password { get; init; }

    /// <summary>The device id sent in every request: stable per drive and not derived from the machine.</summary>
    public required string DeviceId { get; init; }

    /// <summary>The application named in every request.</summary>
    public required string AppVersion { get; init; }

    /// <summary>
    /// Reads the settings. Missing form values fail as invalid configuration naming the field; missing
    /// secrets as "sign-in required" naming the field (the user has to enter them again).
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> or <see cref="StorageErrorKind.AuthenticationRequired"/>.</exception>
    public static DirectCloudSettings Resolve(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string service = context.GetRequired(FieldKeys.DirectCloudService);
        string company = context.GetRequired(FieldKeys.DirectCloudCompany);
        string user = context.GetRequired(FieldKeys.UserName);
        string serviceKey = context.GetRequiredSecret(FieldKeys.DirectCloudServiceKey).Trim();
        string password = context.GetRequiredSecret(FieldKeys.Password);
        if (serviceKey.Length == 0)
        {
            throw new StorageException(StorageErrorKind.AuthenticationRequired, $"The secret '{FieldKeys.DirectCloudServiceKey}' is empty.")
            {
                SettingKey = FieldKeys.DirectCloudServiceKey,
            };
        }

        return new DirectCloudSettings
        {
            ApiBase = ResolveApiBase(context),
            Service = service,
            ServiceKey = serviceKey,
            Company = company,
            UserId = user,
            Password = password,
            DeviceId = "drivio-" + context.DriveId.ToString("N", CultureInfo.InvariantCulture),
            AppVersion = string.IsNullOrWhiteSpace(context.UserAgent) ? DirectCloudConstants.DeviceName : context.UserAgent.Trim(),
        };
    }

    /// <summary>
    /// The API server of the catalogue entry (<see cref="PresetKeys.ApiEndpoint"/>), else the server of the
    /// public documentation. Only absolute http(s) addresses without query are accepted.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for an unusable preset value.</exception>
    public static Uri ResolveApiBase(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string text = context.Preset.GetValue(PresetKeys.ApiEndpoint) is { Length: > 0 } preset ? preset.Trim() : DirectCloudConstants.DefaultApiBase;
        if (!Uri.TryCreate(text.TrimEnd('/'), UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw StorageException.InvalidConfiguration(PresetKeys.ApiEndpoint, "the API server must be an absolute http or https address without query");
        }

        return uri;
    }

    /// <summary>Names the account without any secret.</summary>
    public override string ToString() =>
        $"DirectCloudSettings {{ ApiBase = {ApiBase}, Service = {Service}, Company = {Company}, UserId = {UserId} }}";
}
