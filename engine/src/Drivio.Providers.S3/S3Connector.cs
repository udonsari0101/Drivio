using System.Globalization;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// Establishes a session: finds the account's endpoint (Backblaze B2), the bucket's region, asks the user
/// about a certificate that failed validation where the entry allows it, verifies bucket and root, and
/// detects what the bucket offers.
/// </summary>
internal static class S3Connector
{
    /// <summary>Creates an unconnected session for the settings.</summary>
    public static S3Session CreateSession(S3Settings settings, S3TestHooks? hooks)
    {
        var transport = new S3Transport(settings, hooks);
        try
        {
            return new S3Session(settings, transport)
            {
                MaxSingleCopySize = hooks?.MaxSingleCopySize ?? S3Constants.MaxSingleCopySize,
                MinPartSize = hooks?.MinPartSize ?? S3Constants.MinPartSize,
            };
        }
        catch
        {
            transport.Dispose();
            throw;
        }
    }

    /// <summary>Opens and verifies a session for a drive.</summary>
    public static async Task<S3Session> OpenAsync(S3Caller caller, S3Settings settings, S3TestHooks? hooks, CancellationToken cancellationToken)
    {
        // A region the drive did not know before connect is remembered with the drive afterwards.
        string? knownRegion = settings.RegionKnown ? settings.Region : null;
        if (settings.B2AuthorizationEndpoint is not null && !settings.RegionKnown)
        {
            B2Account account = await B2Authorization.AuthorizeAsync(settings, hooks, cancellationToken).ConfigureAwait(false);
            settings = account.Apply(settings);
        }

        S3Session session = CreateSession(settings, hooks);
        try
        {
            await WithCertificateTrustAsync(caller, session, () => ProbeAsync(caller, session, hooks, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (!session.Settings.DirectoryBucket)
            {
                await DetectVersioningAsync(caller, session, cancellationToken).ConfigureAwait(false);
            }

            CheckProduct(session);
            RememberFacts(caller.Context, session, knownRegion);
            S3Log.Connected(
                caller.Logger,
                settings.StorageKey,
                session.Target.DisplayHost(session.Bucket),
                session.Region,
                session.Target.ForcePathStyle ? "path-style" : "virtual-host",
                session.VersioningEnabled ? "enabled" : session.Versioned ? "suspended" : "off",
                session.Transport.ServerHeader ?? "unknown");
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/>; when it fails because the server's certificate is not trusted and the
    /// entry offers private certificates for acceptance, asks the user and runs it again.
    /// </summary>
    public static async Task WithCertificateTrustAsync(S3Caller caller, S3Session session, Func<Task> action, CancellationToken cancellationToken)
    {
        for (int asked = 0; ; asked++)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.UntrustedServer)
            {
                CertificatePrompt? rejected = session.Transport.Trust.TakeLastRejected();
                if (rejected is null || !session.Settings.AcceptsPrivateCertificates || asked >= 3)
                {
                    throw;
                }

                IUserPrompt prompt = caller.Context.Prompt ?? throw StorageException.InteractionRequired("a decision about the server certificate");
                TrustDecision decision = await prompt.ConfirmCertificateAsync(rejected, cancellationToken).ConfigureAwait(false);
                if (decision == TrustDecision.Reject)
                {
                    throw new StorageException(StorageErrorKind.UntrustedServer, "The user did not accept the server certificate.", exception);
                }

                session.Transport.Trust.Accept(rejected.Thumbprint);
                bool remember = decision == TrustDecision.AcceptAndRemember;
                if (remember)
                {
                    caller.Context.Remember(FieldKeys.CertificateThumbprint, rejected.Thumbprint);
                }

                S3Log.CertificateAccepted(caller.Logger, rejected.ServerName, rejected.Thumbprint, remember);
            }
        }
    }

    private static async Task ProbeAsync(S3Caller caller, S3Session session, S3TestHooks? hooks, CancellationToken cancellationToken)
    {
        S3ListPage response;
        try
        {
            response = await ListRootAsync(caller, session, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (CanDiscover(session, exception))
        {
            string? region = await DiscoverRegionAsync(caller, session, hooks, cancellationToken).ConfigureAwait(false);
            if (region is null || !caller.TrySwitchRegion(session, region))
            {
                throw;
            }

            response = await ListRootAsync(caller, session, cancellationToken).ConfigureAwait(false);
        }

        if (session.Keys.RootPrefix.Length > 0 && response.KeyCount == 0)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder the drive is rooted at does not exist in the bucket.")
            {
                SettingKey = FieldKeys.Path,
            };
        }
    }

    private static Task<S3ListPage> ListRootAsync(S3Caller caller, S3Session session, CancellationToken cancellationToken) =>
        S3Listing.ListAsync(
            caller,
            session,
            "Opening the bucket",
            session.Keys.RootPrefix,
            null,
            1,
            null,
            cancellationToken,
            errorContext: S3ErrorContext.Bucket);

    /// <summary>Whether a failed probe may come from a wrong region guess that discovery can correct.</summary>
    private static bool CanDiscover(S3Session session, StorageException exception) =>
        !session.Settings.RegionKnown
        && session.Settings.RegionSelectsEndpoint
        && exception.Kind is StorageErrorKind.NotFound
            or StorageErrorKind.AccessDenied
            or StorageErrorKind.AuthenticationRequired
            or StorageErrorKind.InvalidConfiguration
            or StorageErrorKind.Offline
            or StorageErrorKind.Unknown;

    /// <summary>
    /// Finds the region of the session's bucket: first by asking for the bucket's location, then by probing
    /// the regions of the entry's catalogue one by one (a few at a time). <c>null</c> when nothing answered.
    /// </summary>
    public static async Task<string?> DiscoverRegionAsync(S3Caller caller, S3Session session, S3TestHooks? hooks, CancellationToken cancellationToken)
    {
        string storageKey = session.Settings.StorageKey;
        try
        {
            GetBucketLocationResponse location = await caller.CallAsync(
                session,
                "Reading the bucket location",
                (client, watch) => client.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = session.Bucket }, watch.Token),
                cancellationToken,
                errorContext: S3ErrorContext.Bucket,
                followRegion: false).ConfigureAwait(false);
            string? region = S3RegionCatalog.NormalizeLocation(storageKey, location.Location?.Value);
            if (region is not null && !string.Equals(region, session.Region, StringComparison.Ordinal))
            {
                S3Log.RegionDiscovered(caller.Logger, region);
                return region;
            }
        }
        catch (StorageException exception)
        {
            if (S3Caller.NamedRegion(exception) is { } named && !string.Equals(named, session.Region, StringComparison.Ordinal))
            {
                return named;
            }

            S3Log.RegionProbeFailed(caller.Logger, session.Region, exception);
        }

        IReadOnlyList<string> candidates = [.. S3RegionCatalog.GetRegions(session.Settings.Descriptor).Where(r => !string.Equals(r, session.Region, StringComparison.Ordinal))];
        string? found = await SweepAsync(caller, session, candidates, cancellationToken).ConfigureAwait(false);
        if (found is null && string.Equals(storageKey, StorageKeys.AmazonS3, StringComparison.Ordinal))
        {
            // The public price-list index is only a source of candidate names. HeadBucket verifies each
            // candidate before the drive stores or uses it. A successful built-in sweep needs no extra call.
            IReadOnlyList<string> published = await S3RegionIndex.GetAsync(
                caller.Logger, hooks, cancellationToken, session.Settings.Proxy).ConfigureAwait(false);
            var tried = new HashSet<string>(candidates, StringComparer.Ordinal) { session.Region };
            IReadOnlyList<string> newlyPublished = [.. published.Where(tried.Add)];
            found = await SweepAsync(caller, session, newlyPublished, cancellationToken).ConfigureAwait(false);
        }

        if (found is not null)
        {
            S3Log.RegionDiscovered(caller.Logger, found);
        }

        return found;
    }

    /// <summary>Probes the bucket in each candidate region; returns the first that answers.</summary>
    private static async Task<string?> SweepAsync(S3Caller caller, S3Session session, IReadOnlyList<string> regions, CancellationToken cancellationToken)
    {
        if (regions.Count == 0)
        {
            return null;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? found = null;
        try
        {
            await Parallel.ForEachAsync(
                regions,
                new ParallelOptions { MaxDegreeOfParallelism = S3Constants.RegionSweepParallelism, CancellationToken = stop.Token },
                async (region, token) =>
                {
                    using AmazonS3Client client = session.CreateClientFor(region);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(S3Constants.RegionProbeTimeout);
                    try
                    {
                        await client.HeadBucketAsync(new HeadBucketRequest { BucketName = session.Bucket }, limit.Token).ConfigureAwait(false);
                        if (Interlocked.CompareExchange(ref found, region, null) is null)
                        {
                            await stop.CancelAsync().ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        // Another region answered, or this one took too long.
                    }
                    catch (Exception exception) when (exception is AmazonS3Exception or HttpRequestException or IOException or Amazon.Runtime.AmazonClientException)
                    {
                        S3Log.RegionProbeFailed(caller.Logger, region, exception);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The sweep stopped early because a region answered.
        }

        return Volatile.Read(ref found);
    }

    private static async Task DetectVersioningAsync(S3Caller caller, S3Session session, CancellationToken cancellationToken)
    {
        try
        {
            GetBucketVersioningResponse response = await caller.CallAsync(
                session,
                "Reading the versioning state",
                (client, watch) => client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = session.Bucket }, watch.Token),
                cancellationToken,
                errorContext: S3ErrorContext.Bucket).ConfigureAwait(false);
            VersionStatus? status = response.VersioningConfig?.Status;
            session.VersioningEnabled = status == VersionStatus.Enabled;
            session.Versioned = session.VersioningEnabled || status == VersionStatus.Suspended;
        }
        catch (StorageException exception) when (exception.Kind is not StorageErrorKind.Offline and not StorageErrorKind.Timeout and not StorageErrorKind.UntrustedServer)
        {
            // Keys without the permission and servers without versioning: versions are simply not offered.
            S3Log.VersioningUnknown(caller.Logger, exception);
        }
    }

    private static void CheckProduct(S3Session session)
    {
        if (session.Settings.ExpectedProduct is not { } product || session.Transport.ServerHeader is not { } server)
        {
            return;
        }

        string token = product.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        if (!server.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            throw StorageException.InvalidConfiguration(
                FieldKeys.Endpoint,
                "The selected storage preset does not match the server's reported product.");
        }
    }

    private static void RememberFacts(ProviderContext context, S3Session session, string? knownRegion)
    {
        S3Settings settings = session.Settings;
        if (!string.Equals(knownRegion, session.Region, StringComparison.Ordinal))
        {
            context.Remember(FieldKeys.Region, session.Region);
        }

        if (settings.HasUserEndpoint)
        {
            context.Remember(FieldKeys.LastAddressIndex, 0.ToString(CultureInfo.InvariantCulture));
        }

        if (session.Transport.ServerHeader is { Length: > 0 } server)
        {
            context.Remember(FieldKeys.ServerPlatform, server);
        }
    }
}
