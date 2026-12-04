using System.Globalization;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Sftp;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Sftp"/>: SFTP (version 3) over SSH-2.
/// </summary>
/// <remarks>
/// Serves the catalogue's SFTP entry. The form has no remote lists or folder pickers, so the factory answers
/// only connection tests besides creating providers; the test is the interface's default (connect, read the
/// root and the capacity), which asks for host-key decisions and passphrases through the context's prompt.
/// </remarks>
public sealed class SftpProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Sftp);

    /// <inheritdoc />
    public string Family => ProviderFamilies.Sftp;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Family, Family, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The storage kind '{context.StorageKey}' belongs to the provider family '{context.Family}', not to '{Family}'.",
                nameof(context));
        }

        return new SftpStorageProvider(context);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The address of the drive as <c>sftp://host[:port]/path</c>; the port is shown when it is not 22 and
    /// the path when one is set (an empty path is the account's home directory). Never contains the account
    /// or any credential. No browser address: browsers do not open SFTP.
    /// </remarks>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? host = context.GetString(FieldKeys.Host)?.Trim('[', ']', ' ');
        if (string.IsNullOrEmpty(host))
        {
            return null;
        }

        int port = context.GetInt32(FieldKeys.Port, 22);
        string address = host.Contains(':', StringComparison.Ordinal) ? "[" + host + "]" : host;
        string portText = port == 22 ? string.Empty : ":" + port.ToString(CultureInfo.InvariantCulture);
        string? path = SftpMountPath.FromLoginFolder(context.EffectiveSettings) ?? context.GetString(FieldKeys.Path);
        string pathText = string.IsNullOrEmpty(path) ? string.Empty : path.StartsWith('/') || path.StartsWith('~') ? path : "/" + path;
        if (pathText.StartsWith('~'))
        {
            pathText = "/" + pathText;
        }

        return new EndpointSummary("sftp://" + address + portText + pathText);
    }
}
