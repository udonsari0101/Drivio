using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Amazon.Runtime;
using Amazon.S3;
using Drivio.Core.Providers;

namespace Drivio.Providers.S3;

/// <summary>
/// Hooks for the package's own tests: route connections to a loopback test server and trust its
/// certificate. Never set in the product, where every member stays <c>null</c>.
/// </summary>
internal sealed record S3TestHooks
{
    /// <summary>Maps the host and port a request is addressed to onto the endpoint the socket connects to.</summary>
    public Func<string, int, EndPoint>? ConnectRedirect { get; init; }

    /// <summary>Accepts a server certificate in addition to the system's trust and the drive's pinned certificate.</summary>
    public Func<X509Certificate2, bool>? TrustCertificate { get; init; }

    /// <summary>Replaces the size above which objects are copied part by part.</summary>
    public long? MaxSingleCopySize { get; init; }

    /// <summary>Replaces the smallest part size of multipart uploads (a test server may accept smaller parts).</summary>
    public long? MinPartSize { get; init; }

    /// <summary>Replaces the address of the metrics service that reports the used space of Amazon S3 buckets.</summary>
    public Func<string, Uri>? MetricsEndpoint { get; init; }

    /// <summary>Routes the public region index request to a loopback fixture instead of the AWS endpoint.</summary>
    public Uri? RegionIndexEndpoint { get; init; }
}

/// <summary>
/// The certificate decisions of one provider instance: the system's verdict, the thumbprint the user
/// accepted and remembered with the drive, and certificates accepted once in this session. A certificate
/// that fails is recorded, so that connect can show it to the user.
/// </summary>
internal sealed class S3CertificateTrust
{
    private readonly ConcurrentDictionary<string, byte> _accepted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<X509Certificate2, bool>? _testTrust;
    private CertificatePrompt? _lastRejected;

    public S3CertificateTrust(string? pinnedThumbprint, Func<X509Certificate2, bool>? testTrust)
    {
        if (!string.IsNullOrWhiteSpace(pinnedThumbprint))
        {
            _accepted[NormalizeThumbprint(pinnedThumbprint)] = 0;
        }

        _testTrust = testTrust;
    }

    /// <summary>The last certificate that failed validation, and forgets it.</summary>
    public CertificatePrompt? TakeLastRejected() => Interlocked.Exchange(ref _lastRejected, null);

    /// <summary>Accepts the certificate with this SHA-256 thumbprint for the rest of the session.</summary>
    public void Accept(string thumbprint) => _accepted[NormalizeThumbprint(thumbprint)] = 0;

    /// <summary>The validation callback of the TLS handshake.</summary>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null)
        {
            return false;
        }

        X509Certificate2? created = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        try
        {
            X509Certificate2 certificate2 = created ?? (X509Certificate2)certificate;
            string thumbprint = Thumbprint(certificate2);
            if (_accepted.ContainsKey(thumbprint) || (_testTrust?.Invoke(certificate2) ?? false))
            {
                return true;
            }

            string host = sender switch
            {
                SslStream stream when !string.IsNullOrEmpty(stream.TargetHostName) => stream.TargetHostName,
                HttpRequestMessage { RequestUri: { } uri } => uri.Host,
                string text => text,
                _ => certificate2.GetNameInfo(X509NameType.DnsName, false),
            };

            Volatile.Write(ref _lastRejected, Describe(host, certificate2, chain, errors, thumbprint));
            return false;
        }
        finally
        {
            created?.Dispose();
        }
    }

    /// <summary>The SHA-256 thumbprint as upper-case hex without separators.</summary>
    public static string Thumbprint(X509Certificate2 certificate) =>
        Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));

    private static string NormalizeThumbprint(string thumbprint) =>
        thumbprint.Replace(":", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();

    private static CertificatePrompt Describe(string host, X509Certificate2 certificate, X509Chain? chain, SslPolicyErrors errors, string thumbprint)
    {
        CertificateProblems problems = CertificateProblems.None;
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            problems |= CertificateProblems.NameMismatch;
        }

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            problems |= CertificateProblems.Other;
        }

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            X509ChainStatusFlags flags = X509ChainStatusFlags.NoError;
            if (chain is not null)
            {
                foreach (X509ChainStatus status in chain.ChainStatus)
                {
                    flags |= status.Status;
                }
            }

            if ((flags & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0)
            {
                problems |= CertificateProblems.UntrustedRoot;
            }

            if ((flags & (X509ChainStatusFlags.NotTimeValid | X509ChainStatusFlags.NotTimeNested)) != 0)
            {
                problems |= CertificateProblems.Expired;
            }

            if ((flags & (X509ChainStatusFlags.Revoked | X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation)) != 0)
            {
                problems |= CertificateProblems.Revoked;
            }

            if (problems == CertificateProblems.None || chain is null)
            {
                problems |= CertificateProblems.Other;
            }
        }

        string? keyAlgorithm = certificate.PublicKey.Oid.FriendlyName;
        int? keySize = certificate.GetRSAPublicKey()?.KeySize ?? certificate.GetECDsaPublicKey()?.KeySize;
        return new CertificatePrompt
        {
            ServerName = host,
            Problems = problems == CertificateProblems.None ? CertificateProblems.Other : problems,
            CommonName = certificate.GetNameInfo(X509NameType.SimpleName, false),
            Issuer = certificate.GetNameInfo(X509NameType.SimpleName, true),
            HashAlgorithm = certificate.SignatureAlgorithm.FriendlyName,
            KeyAlgorithm = keySize is { } size ? $"{keyAlgorithm} {size}" : keyAlgorithm,
            Thumbprint = thumbprint,
            NotBefore = new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            NotAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero),
        };
    }
}

/// <summary>
/// The HTTP side of one provider instance: one pooled connection handler with the drive's proxy, TLS
/// choices, connect time-out and certificate policy, shared by every client the instance creates.
/// </summary>
internal sealed class S3Transport : IDisposable
{
    private readonly SocketsHttpHandler _handler;
    private readonly ResponseObserver _observer;

    public S3Transport(S3Settings settings, S3TestHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Trust = new S3CertificateTrust(settings.PinnedThumbprint, hooks?.TrustCertificate);
        _handler = new SocketsHttpHandler
        {
            ConnectTimeout = settings.ConnectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = S3Constants.MaxConnectionsPerServer,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = settings.Proxy is not null,
            Proxy = settings.Proxy,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = Trust.Validate,
                EnabledSslProtocols = settings.TlsProtocols,
            },
        };

        if (hooks?.ConnectRedirect is { } redirect)
        {
            _handler.ConnectCallback = async (context, cancellationToken) =>
            {
                EndPoint target = redirect(context.DnsEndPoint.Host, context.DnsEndPoint.Port);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(target, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        HttpMessageHandler requests = settings.LegacySignature
            ? new S3LegacySigningHandler(new S3LegacySignature(settings.AccessKeyId, settings.SecretKey, settings.Bucket), _handler)
            : _handler;
        _observer = new ResponseObserver(requests);
        HttpClient = new HttpClient(_observer, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>The certificate decisions of this instance.</summary>
    public S3CertificateTrust Trust { get; }

    /// <summary>The client every request of this instance goes through.</summary>
    public HttpClient HttpClient { get; }

    /// <summary>The first <c>Server</c> header a response carried, for the server description.</summary>
    public string? ServerHeader => _observer.ServerHeader;

    /// <summary>Number of requests sent, for diagnostics and tests.</summary>
    public long RequestCount => Interlocked.Read(ref _observer.Count);

    /// <summary>Builds a client library instance for one target; the caller owns and disposes it.</summary>
    public AmazonS3Client CreateClient(S3Settings settings, S3Target target)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = target.ForcePathStyle,
            MaxErrorRetry = 0,
            ThrottleRetries = false,
            Timeout = Timeout.InfiniteTimeSpan,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            HttpClientFactory = new SharedClientFactory(HttpClient),
            DisableLogging = true,
            ClientAppId = ClientAppId(settings.UserAgent),
        };

        if (target.ServiceUrl is { } url)
        {
            config.ServiceURL = url.AbsoluteUri;
            config.AuthenticationRegion = target.SigningRegion;
            config.UseHttp = url.Scheme == Uri.UriSchemeHttp;
        }
        else
        {
            config.RegionEndpoint = S3Settings.AwsRegion(target.SigningRegion);
        }

        return new AmazonS3Client(new BasicAWSCredentials(settings.AccessKeyId, settings.SecretKey), config);
    }

    public void Dispose()
    {
        HttpClient.Dispose();
        _observer.Dispose();
        _handler.Dispose();
    }

    private static string ClientAppId(string userAgent)
    {
        Span<char> buffer = stackalloc char[Math.Min(userAgent.Length, 50)];
        int length = 0;
        foreach (char c in userAgent)
        {
            if (length == buffer.Length)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')
            {
                buffer[length++] = c;
            }
        }

        return length == 0 ? "Drivio" : new string(buffer[..length]);
    }

    /// <summary>Hands the client library the instance's shared client and keeps it from disposing it.</summary>
    private sealed class SharedClientFactory(HttpClient client) : HttpClientFactory
    {
        private readonly string _id = Guid.NewGuid().ToString("N");

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => client;

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;

        public override string GetConfigUniqueString(IClientConfig clientConfig) => _id;
    }

    /// <summary>
    /// The facts the transport saw in the responses of the requests made in the current asynchronous flow;
    /// set by <see cref="S3Caller"/> around each request, because the client library does not hand them out
    /// with its failures.
    /// </summary>
    internal static readonly AsyncLocal<ResponseFacts?> Facts = new();

    /// <summary>Remembers what the server says about itself and counts requests.</summary>
    private sealed class ResponseObserver(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public long Count;
        private string? _server;

        public string? ServerHeader => Volatile.Read(ref _server);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (_server is null && response.Headers.Server.Count > 0)
            {
                Interlocked.CompareExchange(ref _server, response.Headers.Server.ToString(), null);
            }

            if (Facts.Value is { } facts && response.Headers.TryGetValues("x-amz-bucket-region", out IEnumerable<string>? values))
            {
                facts.BucketRegion = values.FirstOrDefault();
            }

            return response;
        }
    }
}

/// <summary>What the responses of one request revealed beyond what the client library reports.</summary>
internal sealed class ResponseFacts
{
    private string? _bucketRegion;

    /// <summary>The value of the last <c>x-amz-bucket-region</c> header.</summary>
    public string? BucketRegion
    {
        get => Volatile.Read(ref _bucketRegion);
        set => Volatile.Write(ref _bucketRegion, value);
    }
}
