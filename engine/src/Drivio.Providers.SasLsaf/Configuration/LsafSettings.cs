using System.Globalization;
using System.Security.Authentication;
using System.Text;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav;

namespace Drivio.Providers.SasLsaf.Configuration;

/// <summary>The part of the server a drive mounts: the versioned repository or the user's workspace.</summary>
internal enum LsafArea
{
    /// <summary>The repository: versioned content with check-out and check-in.</summary>
    Repository = 0,

    /// <summary>The workspace: the user's private working area, without versions.</summary>
    Workspace = 1,
}

/// <summary>One address the drive may use: the primary address or an alternate one.</summary>
/// <param name="Index">0 for the primary address, n for the n-th alternate address.</param>
/// <param name="Secure">Whether https is used.</param>
/// <param name="Host">Host name, IPv4 address or IPv6 address without brackets.</param>
/// <param name="Port">TCP port.</param>
internal sealed record LsafEndpoint(int Index, bool Secure, string Host, int Port)
{
    /// <summary>The host as it appears in a URL: IPv6 addresses in brackets.</summary>
    public string UriHost => Host.Contains(':', StringComparison.Ordinal) ? "[" + Host + "]" : Host;

    /// <summary><c>host:port</c>, as <see cref="ProviderInfo.Address"/> has it.</summary>
    public string Display => string.Create(CultureInfo.InvariantCulture, $"{UriHost}:{Port}");

    /// <summary>The server's base address, <c>scheme://host:port/</c>.</summary>
    public Uri ServerUri => new(string.Create(CultureInfo.InvariantCulture, $"{(Secure ? "https" : "http")}://{UriHost}:{Port}/"), UriKind.Absolute);

    /// <summary>The endpoint of the address the WebDAV side reached (<see cref="WebDavConnectionView"/>).</summary>
    /// <param name="index">Which address answered (<see cref="WebDavConnectionView.AddressIndex"/>).</param>
    /// <param name="serverUri">Its base address (<see cref="WebDavConnectionView.ServerUri"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="serverUri"/> is <c>null</c>.</exception>
    public static LsafEndpoint From(int index, Uri serverUri)
    {
        ArgumentNullException.ThrowIfNull(serverUri);
        string host = serverUri.Host.Trim('[', ']');
        return new LsafEndpoint(index, string.Equals(serverUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase), host, serverUri.Port);
    }
}

/// <summary>
/// Where a drive's content lives on the server and how the repository interface is reached, resolved from
/// the WebDAV-style form plus the area selector.
/// </summary>
/// <remarks>
/// <para>
/// The server publishes both areas below its web application: <c>{context}/webdav/repo/</c> for the
/// repository and <c>{context}/webdav/work/</c> for the workspace, and its REST interface at
/// <c>{context}/api/</c>; the context root is <c>/lsaf</c>. The form's path is a folder inside the chosen
/// area, so switching the area moves the drive's root between the two trees. A path pasted together with the
/// area prefix (<c>/lsaf/webdav/repo/Study</c>) is accepted: the part before <c>/webdav/repo</c> or
/// <c>/webdav/work</c> becomes the context root and the area selector still decides the area.
/// </para>
/// <para>
/// Paths are decoded and normalised by the WebDAV provider's own rule (<see cref="WebDavConventions.SplitPath"/>),
/// and the TLS choice, the certificate thumbprint and the time limit are read as the WebDAV provider reads them
/// (<see cref="WebDavConventions"/>), so that the folder the WebDAV side mounts and the folder the REST side
/// addresses are always the same.
/// </para>
/// </remarks>
internal sealed class LsafSettings
{
    /// <summary>The context root of the server's web application.</summary>
    public const string DefaultContextRoot = "/lsaf";

    /// <summary>The area the drive mounts.</summary>
    public required LsafArea Area { get; init; }

    /// <summary>
    /// The context root, decoded, starting with '/' and without trailing slash; empty when the application sits
    /// at the server root (a pasted path that starts with <c>/webdav/repo</c>).
    /// </summary>
    public required string ContextRoot { get; init; }

    /// <summary>The configured folder inside the area, decoded, starting and ending with '/'.</summary>
    public required string SubPath { get; init; }

    /// <summary>Connect without an account; the repository interface is then not used.</summary>
    public required bool Anonymous { get; init; }

    /// <summary>The account name from the form; <c>null</c> when anonymous or not set.</summary>
    public required string? UserName { get; init; }

    /// <summary>Longest time one request may stay without progress.</summary>
    public required TimeSpan RequestTimeout { get; init; }

    /// <summary>Longest time to establish a connection.</summary>
    public required TimeSpan ConnectTimeout { get; init; }

    /// <summary>The TLS versions to allow; <see cref="SslProtocols.None"/> leaves the choice to the system.</summary>
    public required SslProtocols TlsProtocols { get; init; }

    /// <summary>The SHA-256 thumbprint (upper-case hex) of the certificate the user accepted for the drive; <c>null</c> for none.</summary>
    public required string? PinnedThumbprint { get; init; }

    /// <summary>The user-agent text.</summary>
    public required string UserAgent { get; init; }

    /// <summary>The decoded absolute path of the drive's root on the WebDAV side; starts and ends with '/'.</summary>
    public string DavRootPath => ContextRoot + "/webdav/" + DavSegment(Area) + SubPath;

    /// <summary>The decoded absolute path of the REST interface; starts and ends with '/'.</summary>
    public string ApiRootPath => ContextRoot + "/api/";

    /// <summary>The WebDAV collection of an area.</summary>
    public static string DavSegment(LsafArea area) => area == LsafArea.Repository ? "repo" : "work";

    /// <summary>
    /// Reads the settings of a drive. Never throws for the area: an unknown value is reported by
    /// <see cref="CheckArea"/> when the drive connects.
    /// </summary>
    public static LsafSettings Resolve(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        (string contextRoot, string subPath) = SplitPath(context.GetString(FieldKeys.Path));
        bool anonymous = context.GetBoolean(FieldKeys.Anonymous, false);
        string? thumbprint = context.GetString(FieldKeys.CertificateThumbprint);
        return new LsafSettings
        {
            Area = ParseArea(context.GetSubKind()) ?? LsafArea.Repository,
            ContextRoot = contextRoot,
            SubPath = subPath,
            Anonymous = anonymous,
            UserName = anonymous ? null : context.GetString(FieldKeys.UserName),
            RequestTimeout = WebDavConventions.ResolveRequestTimeout(context),
            ConnectTimeout = context.Timeouts.Connect > TimeSpan.Zero ? context.Timeouts.Connect : ProviderTimeouts.Default.Connect,
            TlsProtocols = WebDavConventions.ToSslProtocols(context.GetString(FieldKeys.TlsVersion, ChoiceValues.TlsAuto)),
            PinnedThumbprint = thumbprint is null ? null : WebDavConventions.NormalizeThumbprint(thumbprint),
            UserAgent = string.IsNullOrWhiteSpace(context.UserAgent) ? "Drivio" : context.UserAgent,
        };
    }

    /// <summary>Fails when the area setting holds a value that names no area.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> naming <see cref="FieldKeys.Area"/>.</exception>
    public static void CheckArea(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? value = context.GetSubKind();
        if (ParseArea(value) is null)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Area, $"'{value}' is neither the repository nor the workspace");
        }
    }

    /// <summary>The area named by a sub-kind key; <c>null</c> for anything else.</summary>
    public static LsafArea? ParseArea(string? subKind) => subKind switch
    {
        null or SubKindKeys.Repository => LsafArea.Repository,
        SubKindKeys.Workspace => LsafArea.Workspace,
        _ => null,
    };

    /// <summary>
    /// Splits the path field into the context root and the folder inside the area. The path is decoded and
    /// normalised first ('\' as '/', empty, "." and ".." segments resolved, percent-encoding undone when the
    /// whole text is encoded).
    /// </summary>
    public static (string ContextRoot, string SubPath) SplitPath(string? path)
    {
        IReadOnlyList<string> segments = WebDavConventions.SplitPath(path);
        for (int i = 0; i + 1 < segments.Count; i++)
        {
            if (segments[i].Equals("webdav", StringComparison.OrdinalIgnoreCase)
                && (segments[i + 1].Equals("repo", StringComparison.OrdinalIgnoreCase) || segments[i + 1].Equals("work", StringComparison.OrdinalIgnoreCase)))
            {
                string root = i == 0 ? string.Empty : "/" + string.Join('/', segments.Take(i));
                return (root, Join(segments.Skip(i + 2)));
            }
        }

        return (DefaultContextRoot, Join(segments));

        static string Join(IEnumerable<string> parts)
        {
            string joined = string.Join('/', parts);
            return joined.Length == 0 ? "/" : "/" + joined + "/";
        }
    }

    /// <summary>Percent-encodes every segment of a decoded path; '/' separators are kept.</summary>
    public static string EncodePath(string decodedPath)
    {
        var builder = new StringBuilder(decodedPath.Length + 16);
        string[] parts = decodedPath.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                builder.Append('/');
            }

            builder.Append(Uri.EscapeDataString(parts[i]));
        }

        return builder.ToString();
    }
}
