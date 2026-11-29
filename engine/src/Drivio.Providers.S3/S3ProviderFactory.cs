using System.Collections.Concurrent;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.S3"/>: Amazon S3 and every S3-compatible object store.
/// </summary>
/// <remarks>
/// One implementation serves every catalogue entry of the family; the entry's preset decides the endpoint
/// (typed, fixed, built from a pattern or picked from a table), the region source, the addressing style and
/// whether private certificates may be accepted. Backblaze B2 is served through its S3-compatible endpoint.
/// </remarks>
public sealed class S3ProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.S3);

    private readonly S3TestHooks? _hooks;

    /// <summary>Creates the factory.</summary>
    public S3ProviderFactory()
    {
    }

    /// <summary>Creates a factory whose providers use the given test hooks.</summary>
    internal S3ProviderFactory(S3TestHooks? hooks) => _hooks = hooks;

    /// <inheritdoc />
    public string Family => ProviderFamilies.S3;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new S3StorageProvider(context, _hooks);
    }

    /// <inheritdoc />
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        if (!string.Equals(fieldKey, FieldKeys.Bucket, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync) + " " + fieldKey);
        }

        if (!context.Secrets.Contains(FieldKeys.SecretKey))
        {
            throw StorageException.MissingSetting(FieldKeys.SecretKey);
        }

        ILogger logger = context.CreateLogger(S3Constants.LogCategory + ".form");
        var caller = new S3Caller(context, logger);
        S3Settings settings = S3Settings.Resolve(context, requireBucket: false);
        IReadOnlyList<RemoteChoice> choices = await S3BucketLister.ListAsync(caller, settings, _hooks, request?.Progress, cancellationToken).ConfigureAwait(false);

        if (request?.SearchText is { Length: > 0 } search)
        {
            choices = [.. choices.Where(choice => choice.Value.Contains(search, StringComparison.OrdinalIgnoreCase))];
        }

        return new RemoteChoiceList(choices);
    }

    /// <inheritdoc />
    public ProviderValidationResult Validate(ProviderContext context)
    {
        CheckFamily(context);
        var stored = new HashSet<string>(StringComparer.Ordinal);
        foreach (ProviderField field in context.Descriptor.Fields)
        {
            if (field.IsSecret && context.Secrets.Contains(field.Key))
            {
                stored.Add(field.Key);
            }
        }

        ProviderValidationResult result = ProviderForm.Validate(context.Descriptor.Fields, context.EffectiveSettings, stored);
        var errors = new List<FieldValidationError>(result.Errors);

        // A directory bucket's name carries its zone: "name--zone-id--x-s3".
        bool directory = string.Equals(context.GetString(FieldKeys.BucketType), ChoiceValues.BucketDirectory, StringComparison.Ordinal)
            || string.Equals(context.Preset.GetValue(PresetKeys.DirectoryBuckets), "true", StringComparison.OrdinalIgnoreCase);
        if (directory && context.GetString(FieldKeys.Bucket) is { } bucket && S3RegionCatalog.GetZoneId(bucket) is null
            && result.GetError(FieldKeys.Bucket) is null)
        {
            errors.Add(new FieldValidationError
            {
                FieldKey = FieldKeys.Bucket,
                Code = FieldValidationCode.PatternMismatch,
                MessageKey = ProviderStringKeys.Validation.PatternMismatch,
            });
        }

        return errors.Count == result.Errors.Count ? result : new ProviderValidationResult(errors);
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        ProviderPreset preset = context.Preset;
        string? region = context.GetString(FieldKeys.EndpointChoice) ?? context.GetString(FieldKeys.Region) ?? preset.DefaultRegion;
        string? endpoint;
        switch (preset.EndpointMode)
        {
            case EndpointMode.UserSupplied:
                endpoint = context.GetString(FieldKeys.Endpoint);
                break;

            case EndpointMode.Fixed:
                endpoint = preset.EndpointTemplate;
                break;

            case EndpointMode.Template when S3Settings.IsAmazon(context.StorageKey):
                string? bucketName = context.GetString(FieldKeys.Bucket);
                region = (bucketName is not null ? S3RegionCatalog.GetDirectoryBucketRegion(bucketName) : null) ?? region ?? S3Constants.FallbackRegion;
                endpoint = "https://s3." + region + ".amazonaws.com";
                break;

            case EndpointMode.Template:
                endpoint = preset.EndpointTemplate;
                foreach (EndpointRegion entry in preset.Regions)
                {
                    if (string.Equals(entry.Code, region, StringComparison.Ordinal) && entry.Endpoint is not null)
                    {
                        endpoint = entry.Endpoint;
                    }
                }

                endpoint = Fill(endpoint, "{region}", region);
                endpoint = Fill(endpoint, "{accountId}", context.GetString(FieldKeys.AccountId)?.ToLowerInvariant());
                endpoint = Fill(endpoint, "{namespace}", context.GetString(FieldKeys.Namespace)?.ToLowerInvariant());
                break;

            default:
                return null;
        }

        if (endpoint is null || endpoint.Contains('{', StringComparison.Ordinal))
        {
            return null;
        }

        Uri uri;
        try
        {
            uri = S3Settings.ParseEndpoint(endpoint, FieldKeys.Endpoint);
        }
        catch (StorageException)
        {
            return null;
        }

        string text = uri.GetLeftPart(UriPartial.Authority);
        return new EndpointSummary(context.GetString(FieldKeys.Bucket) is { } bucket ? text + "/" + bucket : text);
    }

    private static string? Fill(string? template, string placeholder, string? value)
    {
        if (template is null || !template.Contains(placeholder, StringComparison.Ordinal))
        {
            return template;
        }

        return value is null ? null : template.Replace(placeholder, value, StringComparison.Ordinal);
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

/// <summary>
/// The bucket list of the form: the buckets the typed keys can see, each with its region where the region
/// decides the endpoint, so that the drive stores it with the bucket.
/// </summary>
internal static class S3BucketLister
{
    private const int LocationParallelism = 8;

    public static async Task<IReadOnlyList<RemoteChoice>> ListAsync(
        S3Caller caller,
        S3Settings settings,
        S3TestHooks? hooks,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        if (settings.B2AuthorizationEndpoint is not null && !settings.RegionKnown)
        {
            B2Account account = await B2Authorization.AuthorizeAsync(settings, hooks, cancellationToken).ConfigureAwait(false);
            settings = account.Apply(settings);
            if (account.AllowedBuckets is { } allowed)
            {
                // A key restricted to buckets: those are the list (the S3 listing would answer the same).
                progress?.Report(allowed.Count);
                return [.. allowed.Select(name => Choice(name, account.Region, storeRegion: true))];
            }
        }

        using S3Session session = S3Connector.CreateSession(settings, hooks);
        IReadOnlyList<RemoteChoice>? result = null;
        await S3Connector.WithCertificateTrustAsync(
            caller,
            session,
            async () => result = await ListCoreAsync(caller, session, progress, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return result!;
    }

    private static async Task<IReadOnlyList<RemoteChoice>> ListCoreAsync(S3Caller caller, S3Session session, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        S3Settings settings = session.Settings;
        if (settings.DirectoryBucket)
        {
            return await SweepDirectoryBucketsAsync(caller, session, progress, cancellationToken).ConfigureAwait(false);
        }

        bool regionMatters = settings.RegionSelectsEndpoint;
        if (regionMatters && !settings.RegionKnown && settings.EndpointKind == S3EndpointKind.Template
            && settings.Descriptor.Preset.EndpointTemplate?.Contains("{namespace}", StringComparison.Ordinal) == true)
        {
            // Bucket lists of this kind are regional: every region is asked (slow on the first load).
            return await SweepBucketsAsync(caller, session, progress, cancellationToken).ConfigureAwait(false);
        }

        List<S3Bucket> buckets;
        try
        {
            buckets = await ListBucketsAsync(caller, session, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (regionMatters && !settings.RegionKnown && exception.Kind is not StorageErrorKind.AuthenticationRequired
            and not StorageErrorKind.UntrustedServer and not StorageErrorKind.InteractionRequired)
        {
            return await SweepBucketsAsync(caller, session, progress, cancellationToken).ConfigureAwait(false);
        }

        if (!regionMatters)
        {
            return [.. buckets.Select(bucket => Choice(bucket.BucketName, null, storeRegion: false))];
        }

        // Where the listing did not name each bucket's region, ask for each bucket's location.
        var regions = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(
            buckets,
            new ParallelOptions { MaxDegreeOfParallelism = LocationParallelism, CancellationToken = cancellationToken },
            async (bucket, token) =>
            {
                if (!string.IsNullOrEmpty(bucket.BucketRegion))
                {
                    regions[bucket.BucketName] = bucket.BucketRegion;
                    return;
                }

                try
                {
                    GetBucketLocationResponse location = await caller.CallAsync(
                        session,
                        "Reading the bucket location",
                        (client, watch) => client.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = bucket.BucketName }, watch.Token),
                        token,
                        errorContext: S3ErrorContext.Bucket,
                        followRegion: false).ConfigureAwait(false);
                    regions[bucket.BucketName] = S3RegionCatalog.NormalizeLocation(settings.StorageKey, location.Location?.Value);
                }
                catch (StorageException exception) when (!exception.Kind.AffectsConnection())
                {
                    // The bucket is still offered; connect finds its region.
                    S3Log.RegionProbeFailed(caller.Logger, bucket.BucketName, exception);
                    regions[bucket.BucketName] = null;
                }
            }).ConfigureAwait(false);

        return [.. buckets.Select(bucket => Choice(bucket.BucketName, regions.GetValueOrDefault(bucket.BucketName), storeRegion: true))];
    }

    private static async Task<List<S3Bucket>> ListBucketsAsync(S3Caller caller, S3Session session, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var buckets = new List<S3Bucket>();
        string? token = null;
        do
        {
            string? current = token;
            ListBucketsResponse response = await caller.CallAsync(
                session,
                "Listing buckets",
                (client, watch) => client.ListBucketsAsync(new ListBucketsRequest { ContinuationToken = current }, watch.Token),
                cancellationToken,
                errorContext: S3ErrorContext.Bucket,
                followRegion: false).ConfigureAwait(false);
            if (response.Buckets is { } page)
            {
                buckets.AddRange(page.Where(bucket => !string.IsNullOrEmpty(bucket.BucketName)));
            }

            progress?.Report(buckets.Count);
            token = string.IsNullOrEmpty(response.ContinuationToken) || response.ContinuationToken == current ? null : response.ContinuationToken;
        }
        while (token is not null);

        return buckets;
    }

    /// <summary>Asks every region of the entry's catalogue for its buckets and tags each bucket with its region.</summary>
    private static async Task<IReadOnlyList<RemoteChoice>> SweepBucketsAsync(S3Caller caller, S3Session session, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var found = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        int answered = 0;
        Exception? lastFailure = null;
        IReadOnlyList<string> regions = S3RegionCatalog.GetRegions(session.Settings.Descriptor);
        await Parallel.ForEachAsync(
            regions,
            new ParallelOptions { MaxDegreeOfParallelism = S3Constants.RegionSweepParallelism, CancellationToken = cancellationToken },
            async (region, token) =>
            {
                using AmazonS3Client client = session.CreateClientFor(region);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(S3Constants.RegionProbeTimeout);
                try
                {
                    ListBucketsResponse response = await client.ListBucketsAsync(new ListBucketsRequest(), limit.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref answered);
                    foreach (S3Bucket bucket in response.Buckets ?? [])
                    {
                        if (!string.IsNullOrEmpty(bucket.BucketName))
                        {
                            found.TryAdd(bucket.BucketName, string.IsNullOrEmpty(bucket.BucketRegion) ? region : bucket.BucketRegion);
                        }
                    }

                    progress?.Report(found.Count);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    lastFailure = exception;
                    S3Log.RegionProbeFailed(caller.Logger, region, exception);
                }
                catch (Exception exception) when (exception is AmazonS3Exception or HttpRequestException or IOException or Amazon.Runtime.AmazonClientException)
                {
                    lastFailure = exception;
                    S3Log.RegionProbeFailed(caller.Logger, region, exception);
                }
            }).ConfigureAwait(false);

        if (answered == 0 && lastFailure is not null)
        {
            throw S3Errors.Map(lastFailure, "Listing buckets", context: S3ErrorContext.Bucket);
        }

        return [.. found.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => Choice(pair.Key, pair.Value, storeRegion: true))];
    }

    /// <summary>Directory buckets are listed per region; every region that offers them is asked.</summary>
    private static async Task<IReadOnlyList<RemoteChoice>> SweepDirectoryBucketsAsync(S3Caller caller, S3Session session, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var found = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        int answered = 0;
        Exception? lastFailure = null;
        await Parallel.ForEachAsync(
            S3RegionCatalog.DirectoryBucketRegions,
            new ParallelOptions { MaxDegreeOfParallelism = S3Constants.RegionSweepParallelism, CancellationToken = cancellationToken },
            async (region, token) =>
            {
                using AmazonS3Client client = session.CreateClientFor(region);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(S3Constants.RegionProbeTimeout);
                try
                {
                    string? continuation = null;
                    do
                    {
                        ListDirectoryBucketsResponse response = await client.ListDirectoryBucketsAsync(
                            new ListDirectoryBucketsRequest { ContinuationToken = continuation },
                            limit.Token).ConfigureAwait(false);
                        foreach (S3Bucket bucket in response.Buckets ?? [])
                        {
                            if (!string.IsNullOrEmpty(bucket.BucketName))
                            {
                                found.TryAdd(bucket.BucketName, S3RegionCatalog.GetDirectoryBucketRegion(bucket.BucketName) ?? region);
                            }
                        }

                        continuation = string.IsNullOrEmpty(response.ContinuationToken) || response.ContinuationToken == continuation ? null : response.ContinuationToken;
                    }
                    while (continuation is not null);

                    Interlocked.Increment(ref answered);
                    progress?.Report(found.Count);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    lastFailure = exception;
                    S3Log.RegionProbeFailed(caller.Logger, region, exception);
                }
                catch (Exception exception) when (exception is AmazonS3Exception or HttpRequestException or IOException or Amazon.Runtime.AmazonClientException)
                {
                    lastFailure = exception;
                    S3Log.RegionProbeFailed(caller.Logger, region, exception);
                }
            }).ConfigureAwait(false);

        if (answered == 0 && lastFailure is not null)
        {
            throw S3Errors.Map(lastFailure, "Listing directory buckets", context: S3ErrorContext.Bucket);
        }

        return [.. found.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => Choice(pair.Key, pair.Value, storeRegion: true))];
    }

    private static RemoteChoice Choice(string name, string? region, bool storeRegion) => new()
    {
        Value = name,
        Label = name,
        Detail = region,
        Settings = storeRegion && region is not null
            ? new Dictionary<string, string>(StringComparer.Ordinal) { [FieldKeys.Region] = region }
            : System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
    };
}
