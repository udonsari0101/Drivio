using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Http;

namespace Drivio.Providers.WebDav;

/// <summary>
/// How a provider of another family composes the WebDAV provider for its file access
/// (<see cref="WebDavProviderFactory.CreateComposed"/>): the family the composed provider reports, the folder
/// it mounts, and the capabilities the composing provider supplies itself.
/// </summary>
public sealed record WebDavCompositionOptions
{
    /// <summary>
    /// The family reported in <see cref="ProviderInfo.Family"/>; <c>null</c> for the family of the context's
    /// descriptor. The descriptor itself, its fields and its preset are used as they are.
    /// </summary>
    public string? Family { get; init; }

    /// <summary>
    /// The decoded absolute path of the folder on the server that is the drive's root (for example
    /// <c>/app/webdav/area/My Study/</c>); <c>null</c> to read the path field as the WebDAV provider does
    /// (<see cref="WebDavConventions.NormalizeRootPath"/>). Taken as it is: nothing is percent-decoded.
    /// </summary>
    public string? RootPath { get; init; }

    /// <summary>
    /// Capabilities the composed provider never reports - neither in its typical profile before connect nor
    /// after it - because the composing provider offers them through another interface.
    /// </summary>
    public ProviderCapabilities WithheldCapabilities { get; init; }
}

/// <summary>
/// A WebDAV provider created for another family (<see cref="WebDavProviderFactory.CreateComposed"/>). Besides
/// the provider members it shows the connection that its last connect established, so that the composing
/// provider can talk to the same server - the address that answered, with the same account, the same accepted
/// certificates, TLS versions and proxy - without asking the user twice.
/// </summary>
public interface IComposedWebDavProvider : IStorageProvider
{
    /// <summary>The connection of the last successful connect; <c>null</c> before one. Never blocks.</summary>
    WebDavConnectionView? Connection { get; }
}

/// <summary>
/// A view of the connection of a composed WebDAV provider. The values are those of one connect; the credential
/// and the certificate decisions are read live, so that what the user answers in a later sign-in or certificate
/// prompt is seen at once.
/// </summary>
/// <remarks>Thread-safe. <see cref="GetCredential"/> returns confidential data; never log it.</remarks>
public sealed class WebDavConnectionView
{
    private readonly WebDavCredentials _credentials;
    private readonly CertificateTrust _trust;

    internal WebDavConnectionView(
        int addressIndex,
        Uri serverUri,
        string rootPath,
        SslProtocols tlsProtocols,
        IWebProxy? proxy,
        WebDavCredentials credentials,
        CertificateTrust trust)
    {
        AddressIndex = addressIndex;
        ServerUri = serverUri;
        RootPath = rootPath;
        TlsProtocols = tlsProtocols;
        Proxy = proxy;
        _credentials = credentials;
        _trust = trust;
    }

    /// <summary>Which address answered: 0 for the primary address, n for the n-th alternate address (<see cref="ProviderInfo.AddressIndex"/>).</summary>
    public int AddressIndex { get; }

    /// <summary>The server's base address that answered, <c>scheme://host:port/</c>.</summary>
    public Uri ServerUri { get; }

    /// <summary>The decoded absolute path of the drive's root on that server; starts and ends with '/'.</summary>
    public string RootPath { get; }

    /// <summary>The TLS versions the connection allows; <see cref="SslProtocols.None"/> leaves the choice to the system.</summary>
    public SslProtocols TlsProtocols { get; }

    /// <summary>The drive's proxy; <c>null</c> for a direct connection.</summary>
    public IWebProxy? Proxy { get; }

    /// <summary>
    /// The account in force: the one the user typed into the last sign-in prompt of this provider, else the
    /// drive's stored one; <c>null</c> for anonymous access. Confidential.
    /// </summary>
    public NetworkCredential? GetCredential() => _credentials.Current;

    /// <summary>
    /// Whether a server certificate is trusted as the WebDAV side trusts it: a certificate the system trusts,
    /// or one whose SHA-256 thumbprint was pinned with the drive or accepted by the user for this provider.
    /// Usable as the body of a <see cref="RemoteCertificateValidationCallback"/>; records nothing.
    /// </summary>
    /// <param name="certificate">The server's certificate; <c>null</c> when none was presented.</param>
    /// <param name="errors">What the system's validation found.</param>
    public bool IsTrustedCertificate(X509Certificate? certificate, SslPolicyErrors errors) => _trust.IsTrusted(certificate, errors);
}
