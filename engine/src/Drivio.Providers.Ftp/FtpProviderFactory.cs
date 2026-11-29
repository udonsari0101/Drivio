using System.Globalization;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Ftp"/>: FTP and FTP over TLS (explicit and
/// implicit), passive and active data connections, any of the catalogue's file-name encodings.
/// </summary>
/// <remarks>
/// Stateless and thread-safe. The FTP form has neither remote lists nor a remote folder browser, so the
/// factory answers <see cref="IProviderFactory.ListChoicesAsync"/> and <see cref="IProviderFactory.BrowseAsync"/>
/// with the interface's "not supported"; the connection test is the interface's own (connect, root, account,
/// space).
/// </remarks>
public sealed class FtpProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Ftp);

    /// <inheritdoc />
    public string Family => ProviderFamilies.Ftp;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The context's storage kind belongs to another family.</exception>
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new FtpStorageProvider(context);
    }

    /// <summary>
    /// The address of the drive: <c>ftp://</c> for plain FTP, <c>ftpes://</c> for explicit and <c>ftps://</c>
    /// for implicit FTP over TLS, with the port when it is not the default of the scheme and the remote path.
    /// Plain FTP addresses can be opened by the file manager; the secure schemes have no browser address.
    /// </summary>
    /// <returns>The summary; <c>null</c> while the host is missing or the port is not a number.</returns>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? host = context.GetString(FieldKeys.Host);
        if (host is null || host.Any(char.IsWhiteSpace))
        {
            return null;
        }

        bool secure = context.GetBoolean(FieldKeys.Secure, context.Preset.Secure ?? false);
        bool isExplicit = context.GetBoolean(FieldKeys.FtpExplicit, true);
        FtpTlsMode mode = FtpSettings.Mode(secure, isExplicit);
        int defaultPort = mode == FtpTlsMode.Implicit ? FtpSettings.ImplicitPort : FtpSettings.PlainPort;
        int port = context.GetInt32(FieldKeys.Port, defaultPort);
        if (port is < 1 or > 65535)
        {
            return null;
        }

        string scheme = mode switch
        {
            FtpTlsMode.Explicit => "ftpes",
            FtpTlsMode.Implicit => "ftps",
            _ => "ftp",
        };
        string hostText = host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? "[" + host + "]" : host;
        string portText = port == defaultPort ? string.Empty : ":" + port.ToString(CultureInfo.InvariantCulture);
        StoragePath path = FtpSettings.ParseRootPath(context.GetString(FieldKeys.Path));
        string text = scheme + "://" + hostText + portText + path.ToUrlPath();
        Uri? browser = mode == FtpTlsMode.None && Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed) ? parsed : null;
        return new EndpointSummary(text, browser);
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
