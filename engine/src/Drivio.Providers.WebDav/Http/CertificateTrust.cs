using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Drivio.Core.Providers;

namespace Drivio.Providers.WebDav.Http;

/// <summary>
/// Decides about server certificates. A certificate that the system trusts is accepted; any other one is
/// accepted only when its SHA-256 thumbprint was accepted by the user - remembered with the drive or accepted
/// for this connection. Nothing is ever trusted silently: a refusal is recorded so that the provider can ask
/// the user through the prompt contract and try again.
/// </summary>
/// <remarks>Thread-safe; the validation callback runs on connection threads.</remarks>
internal sealed class CertificateTrust
{
    private readonly ConcurrentDictionary<string, byte> _accepted = new(StringComparer.Ordinal);
    private CertificatePrompt? _lastRefusal;

    public CertificateTrust(string? pinnedThumbprint)
    {
        if (!string.IsNullOrEmpty(pinnedThumbprint))
        {
            _accepted.TryAdd(pinnedThumbprint, 0);
        }
    }

    /// <summary>The last certificate that was refused, with everything the prompt shows; <c>null</c> when none.</summary>
    public CertificatePrompt? LastRefusal => Volatile.Read(ref _lastRefusal);

    /// <summary>Forgets the last refusal (before a new attempt).</summary>
    public void ClearRefusal() => Volatile.Write(ref _lastRefusal, null);

    /// <summary>Accepts a thumbprint for the lifetime of this provider.</summary>
    public void Accept(string thumbprint) => _accepted.TryAdd(thumbprint, 0);

    /// <summary>The SHA-256 thumbprint of a certificate as upper-case hex.</summary>
    public static string Thumbprint(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>
    /// Whether a certificate is trusted - by the system, or by an accepted thumbprint - without recording a
    /// refusal (for connections of a composing provider to the same server).
    /// </summary>
    public bool IsTrusted(X509Certificate? certificate, SslPolicyErrors errors) =>
        errors == SslPolicyErrors.None || (certificate is not null && _accepted.ContainsKey(Thumbprint(certificate)));

    /// <summary>Creates the validation callback for connections to <paramref name="host"/>.</summary>
    public RemoteCertificateValidationCallback CreateCallback(string host) =>
        (_, certificate, chain, errors) => Validate(host, certificate, chain, errors);

    private bool Validate(string host, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null)
        {
            Volatile.Write(ref _lastRefusal, new CertificatePrompt
            {
                ServerName = host,
                Problems = CertificateProblems.Other,
                Thumbprint = string.Empty,
            });
            return false;
        }

        string thumbprint = Thumbprint(certificate);
        if (_accepted.ContainsKey(thumbprint))
        {
            return true;
        }

        Volatile.Write(ref _lastRefusal, Describe(host, certificate, chain, errors, thumbprint));
        return false;
    }

    private static CertificatePrompt Describe(string host, X509Certificate certificate, X509Chain? chain, SslPolicyErrors errors, string thumbprint)
    {
        CertificateProblems problems = CertificateProblems.None;
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            problems |= CertificateProblems.NameMismatch;
        }

        if ((errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            problems |= CertificateProblems.Other;
        }

        if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) != 0)
        {
            X509ChainStatus[] statuses = chain?.ChainStatus ?? [];
            if (statuses.Length == 0)
            {
                problems |= CertificateProblems.UntrustedRoot;
            }

            foreach (X509ChainStatus status in statuses)
            {
                problems |= status.Status switch
                {
                    X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain => CertificateProblems.UntrustedRoot,
                    X509ChainStatusFlags.NotTimeValid or X509ChainStatusFlags.NotTimeNested => CertificateProblems.Expired,
                    X509ChainStatusFlags.Revoked or X509ChainStatusFlags.RevocationStatusUnknown or X509ChainStatusFlags.OfflineRevocation => CertificateProblems.Revoked,
                    X509ChainStatusFlags.NoError => CertificateProblems.None,
                    _ => CertificateProblems.Other,
                };
            }
        }

        if (problems == CertificateProblems.None)
        {
            problems = CertificateProblems.Other;
        }

        string? commonName = null;
        string? issuer = null;
        string? hashAlgorithm = null;
        string? keyAlgorithm = null;
        DateTimeOffset? notBefore = null;
        DateTimeOffset? notAfter = null;
        if (certificate is X509Certificate2 full)
        {
            commonName = NullIfEmpty(full.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
            issuer = NullIfEmpty(full.GetNameInfo(X509NameType.SimpleName, forIssuer: true));
            hashAlgorithm = HashName(full.SignatureAlgorithm.FriendlyName);
            keyAlgorithm = KeyName(full);
            notBefore = new DateTimeOffset(full.NotBefore.ToUniversalTime(), TimeSpan.Zero);
            notAfter = new DateTimeOffset(full.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        }
        else
        {
            commonName = NullIfEmpty(certificate.Subject);
            issuer = NullIfEmpty(certificate.Issuer);
        }

        return new CertificatePrompt
        {
            ServerName = host,
            Problems = problems,
            CommonName = commonName,
            Issuer = issuer,
            HashAlgorithm = hashAlgorithm,
            KeyAlgorithm = keyAlgorithm,
            Thumbprint = thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
        };
    }

    private static string? HashName(string? signatureAlgorithm)
    {
        if (string.IsNullOrEmpty(signatureAlgorithm))
        {
            return null;
        }

        string lower = signatureAlgorithm.ToLowerInvariant();
        foreach (string candidate in new[] { "sha512", "sha384", "sha256", "sha1", "md5" })
        {
            if (lower.Contains(candidate, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return lower;
    }

    private static string? KeyName(X509Certificate2 certificate)
    {
        string? name = certificate.PublicKey.Oid.FriendlyName;
        using RSA? rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return $"RSA {rsa.KeySize}";
        }

        using ECDsa? ecdsa = certificate.GetECDsaPublicKey();
        if (ecdsa is not null)
        {
            return $"ECDSA {ecdsa.KeySize}";
        }

        return name;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
