using System.Globalization;
using System.Xml.Linq;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Blob;
using Drivio.Providers.AzureStorage.Files;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.AzureStorage"/>: Azure Storage: blob containers and file shares.
/// </summary>
/// <remarks>
/// One implementation serves every catalogue entry of the family - the global cloud and the national clouds
/// the catalogue lists - whose presets differ only in the host suffix of the storage endpoints. The
/// storage-type field decides between the Blob service (containers, prefixes shown as folders) and the File
/// service (shares with real directories); the container or share field roots the drive, or, left empty,
/// shows every container or share as a top-level folder. Requests are signed with the account key (Shared
/// Key); no client library of the vendor is used.
/// </remarks>
public sealed class AzureStorageProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.AzureStorage);

    private readonly AzureTestHooks? _hooks;

    /// <summary>Creates the factory.</summary>
    public AzureStorageProviderFactory()
    {
    }

    /// <summary>Creates a factory whose providers use the given test hooks.</summary>
    internal AzureStorageProviderFactory(AzureTestHooks? hooks) => _hooks = hooks;

    /// <inheritdoc />
    public string Family => ProviderFamilies.AzureStorage;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        AzureServiceKind kind;
        try
        {
            kind = AzureSettings.ParseKind(context.GetString(FieldKeys.AzureKind));
        }
        catch (StorageException)
        {
            // Reported by ConnectAsync, which resolves the settings again.
            kind = AzureServiceKind.Blob;
        }

        return kind == AzureServiceKind.File
            ? new FileShareProvider(context, _hooks)
            : new BlobStorageProvider(context, _hooks);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Serves the container-or-share field: the containers (storage type "blob") or shares (storage type
    /// "file") the typed account name and key can list, every page of them, in the service's order.
    /// </remarks>
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        if (!string.Equals(fieldKey, FieldKeys.AzureContainer, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync) + " " + fieldKey);
        }

        if (!context.Secrets.Contains(FieldKeys.AzureKey))
        {
            throw StorageException.MissingSetting(FieldKeys.AzureKey);
        }

        AzureSettings settings = AzureSettings.Resolve(context, ignoreContainer: true);
        bool shares = settings.Kind == AzureServiceKind.File;
        using var client = new AzureClient(settings, _hooks, context.CreateLogger(AzureConstants.LogCategory + ".form"), context.Clock);
        var choices = new List<RemoteChoice>();
        string? marker = null;
        do
        {
            AzureRequest list = new AzureRequest(HttpMethod.Get, null)
                .WithQuery("comp", "list")
                .WithQuery("maxresults", AzureConstants.MaxListResults.ToString(CultureInfo.InvariantCulture))
                .WithQuery("marker", marker);
            XDocument document;
            try
            {
                (document, _) = await client.SendForXmlAsync(list, AzureOperation.ListContainers, null, cancellationToken).ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Status is 400 or 404 && marker is null)
            {
                throw new StorageException(StorageErrorKind.InvalidConfiguration, "The account does not answer as a storage account.", exception)
                {
                    SettingKey = FieldKeys.AzureAccount,
                    ProviderCode = exception.ProviderCode,
                };
            }

            (List<ContainerEntry> entries, string? next) = AzureXml.ParseContainers(document, shares);
            foreach (ContainerEntry entry in entries)
            {
                choices.Add(new RemoteChoice
                {
                    Value = entry.Name,
                    Label = entry.Name,
                    Detail = shares && entry.QuotaGiB is { } quota ? string.Create(CultureInfo.InvariantCulture, $"{quota} GiB") : null,
                });
            }

            request?.Progress?.Report(choices.Count);
            marker = next;
        }
        while (marker is not null);

        if (request?.SearchText is { Length: > 0 } search)
        {
            choices = [.. choices.Where(choice => choice.Value.Contains(search, StringComparison.OrdinalIgnoreCase))];
        }

        return new RemoteChoiceList(choices);
    }

    /// <inheritdoc />
    /// <remarks>Adds to the form's own rules: a container or share name, when given, follows the service's naming rules.</remarks>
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
        if (result.GetError(FieldKeys.AzureContainer) is not null || context.GetString(FieldKeys.AzureContainer) is not { } container)
        {
            return result;
        }

        AzureServiceKind kind = string.Equals(context.GetString(FieldKeys.AzureKind), ChoiceValues.AzureFile, StringComparison.Ordinal)
            ? AzureServiceKind.File
            : AzureServiceKind.Blob;
        if (AzureSettings.IsValidContainerName(container.ToLowerInvariant(), kind))
        {
            return result;
        }

        var errors = new List<FieldValidationError>(result.Errors)
        {
            new()
            {
                FieldKey = FieldKeys.AzureContainer,
                Code = FieldValidationCode.PatternMismatch,
                MessageKey = ProviderStringKeys.Validation.PatternMismatch,
            },
        };
        return new ProviderValidationResult(errors);
    }

    /// <inheritdoc />
    /// <remarks>The service endpoint of the account with the container or share, for example <c>https://account.blob.core.windows.net/photos</c>.</remarks>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? account = context.GetString(FieldKeys.AzureAccount)?.ToLowerInvariant();
        if (account is null)
        {
            return null;
        }

        try
        {
            AzureServiceKind kind = AzureSettings.ParseKind(context.GetString(FieldKeys.AzureKind));
            ProviderPreset preset = context.Preset;
            string template = preset.EndpointTemplate
                ?? "https://{account}.{service}." + (preset.GetValue(PresetKeys.EndpointSuffix) ?? AzureConstants.DefaultEndpointSuffix);
            Uri endpoint = AzureSettings.BuildServiceUri(template, account, kind);
            string text = endpoint.GetLeftPart(UriPartial.Authority);
            return new EndpointSummary(context.GetString(FieldKeys.AzureContainer) is { } container ? text + "/" + container.ToLowerInvariant() : text);
        }
        catch (StorageException)
        {
            return null;
        }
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
