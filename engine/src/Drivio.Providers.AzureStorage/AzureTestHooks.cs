using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace Drivio.Providers.AzureStorage;

/// <summary>
/// Hooks for the package's own tests: route connections to a loopback test server and trust its
/// certificate. Never set in the product, where every member stays <c>null</c>.
/// </summary>
internal sealed record AzureTestHooks
{
    /// <summary>
    /// Maps the host and port a connection is addressed to onto the endpoint the socket connects to;
    /// <c>null</c> from the function connects to the host as addressed.
    /// </summary>
    public Func<string, int, EndPoint?>? ConnectRedirect { get; init; }

    /// <summary>Accepts a server certificate in addition to the system's trust.</summary>
    public Func<X509Certificate2, bool>? TrustCertificate { get; init; }

    /// <summary>Replaces the first pause while waiting for a pending server-side copy.</summary>
    public TimeSpan? CopyPollFirst { get; init; }

    /// <summary>Replaces the size up to which an upload of known length goes in one request.</summary>
    public long? SingleUploadThreshold { get; init; }

    /// <summary>Replaces the block size of uploads (the preferred part size of the Blob service).</summary>
    public long? BlockSize { get; init; }

    /// <summary>Replaces the part size of upload sessions on file shares.</summary>
    public long? FilePartSize { get; init; }
}
