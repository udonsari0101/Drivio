using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.AzureStorage;

/// <summary>Which service of the storage account a drive mounts.</summary>
internal enum AzureServiceKind
{
    /// <summary>Blob containers: a flat name space whose '/'-separated prefixes are shown as folders.</summary>
    Blob = 0,

    /// <summary>File shares: real directories.</summary>
    File = 1,
}

/// <summary>
/// The connection settings of one drive, resolved from the catalogue entry, the form values and the secret
/// store: account, key, service, container or share, endpoint, proxy and time limits.
/// </summary>
/// <remarks>The account key is held as bytes and never appears in <see cref="ToString"/>.</remarks>
internal sealed partial class AzureSettings
{
    private AzureSettings(
        ProviderDescriptor descriptor,
        string account,
        byte[] key,
        AzureServiceKind kind,
        string? container,
        Uri serviceUri,
        string cloud)
    {
        Descriptor = descriptor;
        Account = account;
        Key = key;
        Kind = kind;
        Container = container;
        ServiceUri = serviceUri;
        Cloud = cloud;
    }

    /// <summary>The catalogue entry.</summary>
    public ProviderDescriptor Descriptor { get; }

    /// <summary>Key of the catalogue entry.</summary>
    public string StorageKey => Descriptor.Key;

    /// <summary>The storage account name, lower-case.</summary>
    public string Account { get; }

    /// <summary>The decoded account key. Confidential.</summary>
    public byte[] Key { get; }

    /// <summary>The service the drive mounts.</summary>
    public AzureServiceKind Kind { get; }

    /// <summary>The container or share the drive is rooted at; <c>null</c> when every container or share is a top-level folder.</summary>
    public string? Container { get; }

    /// <summary>The service endpoint, for example <c>https://account.blob.core.windows.net/</c>.</summary>
    public Uri ServiceUri { get; }

    /// <summary>The national cloud of the entry (<c>global</c>, <c>china</c>, ...).</summary>
    public string Cloud { get; }

    /// <summary>Longest time to establish a connection.</summary>
    public TimeSpan ConnectTimeout { get; private init; }

    /// <summary>Longest time one request may stay without progress.</summary>
    public TimeSpan RequestTimeout { get; private init; }

    /// <summary>The proxy every request goes through; <c>null</c> for a direct connection.</summary>
    public IWebProxy? Proxy { get; private init; }

    /// <summary>The user agent of the product.</summary>
    public string UserAgent { get; private init; } = "Drivio";

    /// <summary>The host of the service endpoint, for diagnostics.</summary>
    public string Host => ServiceUri.Host;

    /// <summary>
    /// Resolves the settings of a drive.
    /// </summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="ignoreContainer">Leave the container or share out (the form's list of containers needs none).</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> naming the setting at fault, or
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when no account key is stored.
    /// </exception>
    public static AzureSettings Resolve(ProviderContext context, bool ignoreContainer = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        string account = (context.GetString(FieldKeys.AzureAccount) ?? throw StorageException.MissingSetting(FieldKeys.AzureAccount))
            .ToLowerInvariant();
        if (!AccountPattern().IsMatch(account))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.AzureAccount, "an account name has 3 to 24 lower-case letters or digits");
        }

        string keyText = context.GetSecret(FieldKeys.AzureKey)
            ?? throw new StorageException(StorageErrorKind.AuthenticationRequired, "The account key is not stored.") { SettingKey = FieldKeys.AzureKey };
        byte[] key = DecodeKey(keyText);

        AzureServiceKind kind = ParseKind(context.GetString(FieldKeys.AzureKind));
        string? container = ignoreContainer ? null : context.GetString(FieldKeys.AzureContainer);
        if (container is not null)
        {
            // Container and share names are lower-case on the service; a name typed in capitals means the same one.
            container = container.ToLowerInvariant();
            if (!IsValidContainerName(container, kind))
            {
                throw StorageException.InvalidConfiguration(
                    FieldKeys.AzureContainer,
                    kind == AzureServiceKind.Blob ? "not a valid container name" : "not a valid share name");
            }
        }

        ProviderPreset preset = context.Preset;
        string suffix = preset.GetValue(PresetKeys.EndpointSuffix) ?? AzureConstants.DefaultEndpointSuffix;
        string template = preset.EndpointTemplate ?? "https://{account}.{service}." + suffix;
        Uri serviceUri = BuildServiceUri(template, account, kind);

        IWebProxy? proxy = context.Proxy?.ToWebProxy();
        return new AzureSettings(context.Descriptor, account, key, kind, container, serviceUri, preset.GetValue(PresetKeys.Cloud) ?? "global")
        {
            ConnectTimeout = Positive(context.Timeouts.Connect, TimeSpan.FromSeconds(30)),
            RequestTimeout = Positive(context.Timeouts.Request, TimeSpan.FromSeconds(100)),
            Proxy = proxy,
            UserAgent = string.IsNullOrWhiteSpace(context.UserAgent) ? "Drivio" : context.UserAgent,
        };
    }

    /// <summary>The service a form value names; the Blob service when it names none.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for an unknown value.</exception>
    public static AzureServiceKind ParseKind(string? value) => value switch
    {
        null or ChoiceValues.AzureBlob => AzureServiceKind.Blob,
        ChoiceValues.AzureFile => AzureServiceKind.File,
        _ => throw StorageException.InvalidConfiguration(FieldKeys.AzureKind, "the storage type is neither 'blob' nor 'file'"),
    };

    /// <summary>The service endpoint of an account: the entry's pattern with account and service filled in.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> when the result is no https address.</exception>
    public static Uri BuildServiceUri(string template, string account, AzureServiceKind kind)
    {
        string service = kind == AzureServiceKind.Blob ? AzureConstants.BlobService : AzureConstants.FileService;
        string text = template
            .Replace("{account}", account, StringComparison.Ordinal)
            .Replace("{service}", service, StringComparison.Ordinal)
            .TrimEnd('/') + "/";
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || text.Contains('{', StringComparison.Ordinal))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.AzureAccount, "the endpoint of the account cannot be formed");
        }

        return uri;
    }

    /// <summary>Decodes an account key (Base64, white space ignored).</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> when the text is not Base64.</exception>
    public static byte[] DecodeKey(string text)
    {
        string compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        byte[] buffer = new byte[((compact.Length + 3) / 4) * 3];
        if (compact.Length == 0 || !Convert.TryFromBase64String(compact, buffer, out int written) || written == 0)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.AzureKey, "the account key is not Base64 text");
        }

        return buffer[..written];
    }

    /// <summary>
    /// Whether a name is a valid container (Blob) or share (File) name: 3 to 63 lower-case letters, digits and
    /// single hyphens, starting and ending with a letter or digit; the Blob service's system containers
    /// <c>$root</c>, <c>$web</c> and <c>$logs</c> are valid too.
    /// </summary>
    public static bool IsValidContainerName(string? name, AzureServiceKind kind)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (kind == AzureServiceKind.Blob && name is "$root" or "$web" or "$logs")
        {
            return true;
        }

        return ContainerPattern().IsMatch(name) && !name.Contains("--", StringComparison.Ordinal);
    }

    /// <summary>Names the account and the endpoint; never the key.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"AzureSettings {{ Account = {Account}, Kind = {Kind}, Container = {Container}, Endpoint = {ServiceUri} }}");

    private static TimeSpan Positive(TimeSpan value, TimeSpan fallback) => value > TimeSpan.Zero ? value : fallback;

    [GeneratedRegex("^[a-z0-9]{3,24}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerPattern();
}
