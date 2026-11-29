using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

/// <summary>The independent B2 Native API provider factory.</summary>
public sealed class BackblazeB2ProviderFactory : IProviderFactory
{
    /// <summary>Whether this package contains a working provider.</summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.BackblazeB2);
    private readonly Uri? _authorizationEndpoint;

    /// <summary>Creates the provider factory for B2's public Native API.</summary>
    public BackblazeB2ProviderFactory()
    {
    }

    internal BackblazeB2ProviderFactory(Uri authorizationEndpoint) => _authorizationEndpoint = authorizationEndpoint;

    /// <inheritdoc />
    public string Family => ProviderFamilies.BackblazeB2;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new B2NativeStorageProvider(context, _authorizationEndpoint);
    }

    /// <inheritdoc />
    public ProviderValidationResult Validate(ProviderContext context)
    {
        CheckFamily(context);
        var stored = new HashSet<string>(StringComparer.Ordinal);
        if (context.Secrets.Contains(FieldKeys.SecretKey))
        {
            stored.Add(FieldKeys.SecretKey);
        }

        return ProviderForm.Validate(context.Descriptor.Fields, context.EffectiveSettings, stored);
    }

    /// <inheritdoc />
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey,
        RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        if (!string.Equals(fieldKey, FieldKeys.Bucket, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync));
        }

        using var client = new B2NativeClient(context, _authorizationEndpoint);
        B2Session session = await client.AuthorizeAsync(force: false, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<B2Bucket> buckets = session.AllowedBuckets ??
            (await client.CallAsync<B2BucketList>("b2_list_buckets", new { accountId = session.AccountId }, cancellationToken)
                .ConfigureAwait(false)).Buckets;
        IEnumerable<B2Bucket> choices = buckets;
        if (request?.SearchText is { Length: > 0 } search)
        {
            choices = choices.Where(bucket => (bucket.Name ?? bucket.Id).Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        List<RemoteChoice> result = [.. choices.OrderBy(bucket => bucket.Name ?? bucket.Id, StringComparer.Ordinal)
            .Select(bucket => new RemoteChoice { Value = bucket.Name ?? bucket.Id, Label = bucket.Name ?? bucket.Id })];
        request?.Progress?.Report(result.Count);
        return new RemoteChoiceList(result);
    }

    private static void CheckFamily(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Family, ProviderFamilies.BackblazeB2, StringComparison.Ordinal))
        {
            throw new ArgumentException("The descriptor does not belong to the B2 Native provider family.", nameof(context));
        }
    }
}
