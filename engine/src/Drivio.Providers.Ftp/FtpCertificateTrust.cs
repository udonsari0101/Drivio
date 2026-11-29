using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Drivio.Core.Providers;

namespace Drivio.Providers.Ftp;

/// <summary>
/// Decides whether the TLS certificate of the server is trusted, for the control and the data connections of
/// one drive. A certificate is trusted when the system validates it, when it is the one the user accepted
/// and remembered for the drive, or when the user accepted it during this connection.
/// </summary>
/// <remarks>
/// The decision inside the TLS handshake must be synchronous, so the handshake never waits for the user: an
/// unknown certificate is rejected and remembered as <see cref="FtpCertificateCheck.Rejected"/>; the provider
/// then asks the user asynchronously and connects again, and the accepted certificate passes silently.
/// Thread-safe.
/// </remarks>
internal sealed class FtpCertificateTrust(string? pinnedThumbprint)
{
    private readonly ConcurrentDictionary<string, byte> _accepted = new(StringComparer.Ordinal);

    /// <summary>The thumbprint stored with the drive, normalised; <c>null</c> for none.</summary>
    public string? PinnedThumbprint { get; } = pinnedThumbprint;

    /// <summary>Trusts a certificate for the rest of this provider's life (accept once, accept and remember).</summary>
    /// <param name="thumbprint">The SHA-256 thumbprint, normalised.</param>
    public void Accept(string thumbprint) => _accepted[thumbprint] = 0;

    /// <summary>Starts the check of one connection; its handler goes on the client's validation event.</summary>
    public FtpCertificateCheck BeginCheck(string serverName) => new(this, serverName);

    /// <summary>Whether a certificate that failed system validation is trusted anyway.</summary>
    public bool IsTrusted(string thumbprint) =>
        _accepted.ContainsKey(thumbprint) || string.Equals(thumbprint, PinnedThumbprint, StringComparison.Ordinal);

    /// <summary>The SHA-256 thumbprint of a certificate as upper-case hexadecimal without separators.</summary>
    public static string Thumbprint(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
    }

    /// <summary>Describes a certificate that failed validation for the user's decision.</summary>
    public static CertificatePrompt Describe(string serverName, X509Certificate certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        using X509Certificate2 full = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        string? keyAlgorithm = full.PublicKey.Oid.FriendlyName;
        int? keySize = KeySize(full);
        if (keyAlgorithm is not null && keySize is { } bits)
        {
            keyAlgorithm = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{keyAlgorithm} {bits}");
        }

        return new CertificatePrompt
        {
            ServerName = serverName,
            Problems = Problems(errors, chain),
            CommonName = NullIfEmpty(full.GetNameInfo(X509NameType.SimpleName, forIssuer: false)),
            Issuer = NullIfEmpty(full.GetNameInfo(X509NameType.SimpleName, forIssuer: true)),
            HashAlgorithm = HashName(full.SignatureAlgorithm.FriendlyName),
            KeyAlgorithm = keyAlgorithm,
            Thumbprint = Thumbprint(full),
            NotBefore = new DateTimeOffset(full.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            NotAfter = new DateTimeOffset(full.NotAfter.ToUniversalTime(), TimeSpan.Zero),
        };
    }

    /// <summary>Translates the validation outcome into the problems shown to the user.</summary>
    public static CertificateProblems Problems(SslPolicyErrors errors, X509Chain? chain)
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
            CertificateProblems fromChain = CertificateProblems.None;
            if (chain is not null)
            {
                foreach (X509ChainStatus status in chain.ChainStatus)
                {
                    fromChain |= status.Status switch
                    {
                        X509ChainStatusFlags.NoError => CertificateProblems.None,
                        X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain => CertificateProblems.UntrustedRoot,
                        X509ChainStatusFlags.NotTimeValid or X509ChainStatusFlags.NotTimeNested => CertificateProblems.Expired,
                        X509ChainStatusFlags.Revoked or X509ChainStatusFlags.RevocationStatusUnknown or X509ChainStatusFlags.OfflineRevocation => CertificateProblems.Revoked,
                        _ => CertificateProblems.Other,
                    };
                }
            }

            problems |= fromChain == CertificateProblems.None ? CertificateProblems.UntrustedRoot : fromChain;
        }

        return problems == CertificateProblems.None ? CertificateProblems.Other : problems;
    }

    private static int? KeySize(X509Certificate2 certificate)
    {
        using RSA? rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return rsa.KeySize;
        }

        using ECDsa? ecdsa = certificate.GetECDsaPublicKey();
        return ecdsa?.KeySize;
    }

    private static string? HashName(string? signatureAlgorithm)
    {
        if (string.IsNullOrEmpty(signatureAlgorithm))
        {
            return null;
        }

        string lower = signatureAlgorithm.ToLowerInvariant();
        foreach (string name in (string[])["sha512", "sha384", "sha256", "sha1", "md5"])
        {
            if (lower.Contains(name, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return signatureAlgorithm;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// The certificate decision of one connection: accepts what <see cref="FtpCertificateTrust"/> trusts and
/// remembers the first certificate it had to reject. Thread-safe.
/// </summary>
internal sealed class FtpCertificateCheck(FtpCertificateTrust trust, string serverName)
{
    private CertificatePrompt? _rejected;

    /// <summary>The certificate that was rejected for want of a decision; <c>null</c> when none was.</summary>
    public CertificatePrompt? Rejected => Volatile.Read(ref _rejected);

    /// <summary>Whether the validation callback ran at all (a handshake got as far as the certificate).</summary>
    public bool Seen { get; private set; }

    /// <summary>Decides one certificate.</summary>
    /// <returns><c>true</c> to accept it.</returns>
    public bool Decide(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        Seen = true;
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null)
        {
            return false;
        }

        string thumbprint = FtpCertificateTrust.Thumbprint(certificate);
        if (trust.IsTrusted(thumbprint))
        {
            return true;
        }

        Interlocked.CompareExchange(ref _rejected, FtpCertificateTrust.Describe(serverName, certificate, chain, errors), null);
        return false;
    }
}
