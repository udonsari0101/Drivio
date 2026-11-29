using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Keystone;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Swift"/>: OpenStack Swift object storage with Keystone sign-in.
/// </summary>
/// <remarks>
/// One implementation serves every catalogue entry of the family; the entry's preset names the identity
/// endpoint, and the object-store address of each region comes from the service catalogue the identity
/// service returns at sign-in. The container list of the form spans every region of the account; picking a
/// container stores its region with the drive.
/// </remarks>
public sealed class SwiftProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Swift);

    /// <inheritdoc />
    public string Family => ProviderFamilies.Swift;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new SwiftStorageProvider(context);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Serves the container field: signs in with the typed tenant id, user name and API password and lists the
    /// containers of every object-store region of the service catalogue. Each entry carries its region as
    /// detail and as a setting to store with the drive.
    /// </remarks>
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        if (!string.Equals(fieldKey, FieldKeys.Container, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync) + " " + fieldKey);
        }

        if (context.GetString(FieldKeys.TenantId) is null)
        {
            throw StorageException.MissingSetting(FieldKeys.TenantId);
        }

        if (context.GetString(FieldKeys.UserName) is null)
        {
            throw StorageException.MissingSetting(FieldKeys.UserName);
        }

        if (!context.Secrets.Contains(FieldKeys.ApiPassword))
        {
            throw StorageException.MissingSetting(FieldKeys.ApiPassword);
        }

        SwiftSettings settings = SwiftSettings.Resolve(context, requireContainer: false);
        ILogger logger = context.CreateLogger(SwiftConstants.LogCategory + ".form");
        using SwiftTransport transport = SwiftTransport.Create(settings);
        using var authenticator = new SwiftAuthenticator(transport, settings, context.Clock, logger);
        KeystoneToken token = await authenticator.SignInAsync(cancellationToken).ConfigureAwait(false);
        if (token.ObjectStores.Count == 0)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The service catalogue of the account offers no object store.");
        }

        IReadOnlyList<RemoteChoice> choices = await ListContainersAsync(transport, authenticator, settings, token, logger, request?.Progress, cancellationToken)
            .ConfigureAwait(false);
        if (request?.SearchText is { Length: > 0 } search)
        {
            choices = [.. choices.Where(choice => choice.Value.Contains(search, StringComparison.OrdinalIgnoreCase))];
        }

        return new RemoteChoiceList(choices);
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? container = context.GetString(FieldKeys.Container);
        if (container is null)
        {
            return null;
        }

        string? region = context.GetString(FieldKeys.Region);
        return new EndpointSummary(region is null ? container : region + " / " + container);
    }

    private static async Task<IReadOnlyList<RemoteChoice>> ListContainersAsync(
        SwiftTransport transport,
        SwiftAuthenticator authenticator,
        SwiftSettings settings,
        KeystoneToken token,
        ILogger logger,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SwiftEndpoint> stores = token.ObjectStores;
        var perRegion = new List<RemoteChoice>?[stores.Count];
        var failures = new Exception?[stores.Count];
        int found = 0;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, stores.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (index, cancel) =>
            {
                SwiftEndpoint store = stores[index];
                var session = new SwiftSession(transport, authenticator, settings with { Container = "-" }, store, SwiftServerInfo.Unknown, logger);
                try
                {
                    var choices = new List<RemoteChoice>();
                    string? marker = null;
                    while (true)
                    {
                        var query = new StringBuilder("format=json&limit=").Append(SwiftConstants.DefaultListingLimit.ToString(CultureInfo.InvariantCulture));
                        if (marker is not null)
                        {
                            query.Append("&marker=").Append(Uri.EscapeDataString(marker));
                        }

                        HttpResponseMessage response = await session.SendAsync(
                            new SwiftRequest
                            {
                                Method = HttpMethod.Get,
                                Path = string.Empty,
                                Query = query.ToString(),
                                Operation = "Listing containers",
                                ErrorContext = SwiftErrorContext.Account,
                                Configure = message => message.Headers.Accept.ParseAdd("application/json"),
                            },
                            cancel).ConfigureAwait(false);
                        List<SwiftContainerEntry> page = await session.ReadJsonAsync(response, SwiftJsonContext.Default.ListSwiftContainerEntry, "Listing containers", cancel)
                            .ConfigureAwait(false) ?? [];
                        foreach (SwiftContainerEntry entry in page)
                        {
                            if (entry.Name is { Length: > 0 } name)
                            {
                                choices.Add(Choice(name, store.Region, stores.Count > 1 || store.Region.Length > 0));
                            }
                        }

                        progress?.Report(Interlocked.Add(ref found, page.Count));
                        if (page.Count < SwiftConstants.DefaultListingLimit || page[^1].Name is not { } last || last == marker)
                        {
                            break;
                        }

                        marker = last;
                    }

                    perRegion[index] = choices;
                }
                catch (StorageException exception) when (stores.Count > 1 && !exception.Kind.RequiresUserAction())
                {
                    // A region the account cannot use (not enabled, unreachable) is left out.
                    failures[index] = exception;
                    SwiftLog.RegionProbeFailed(logger, store.Region, exception);
                }
            }).ConfigureAwait(false);

        if (perRegion.All(list => list is null) && failures.FirstOrDefault(failure => failure is not null) is StorageException failure)
        {
            throw failure;
        }

        return [.. perRegion.Where(list => list is not null).SelectMany(list => list!)];
    }

    private static RemoteChoice Choice(string name, string region, bool storeRegion) => new()
    {
        Value = name,
        Label = name,
        Detail = region.Length == 0 ? null : region,
        Settings = storeRegion && region.Length > 0
            ? new Dictionary<string, string>(StringComparer.Ordinal) { [FieldKeys.Region] = region }
            : System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
    };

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
