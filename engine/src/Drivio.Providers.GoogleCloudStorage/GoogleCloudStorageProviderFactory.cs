using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.GoogleCloudStorage"/>: Google Cloud Storage.
/// </summary>
/// <remarks>
/// The drive signs in through the browser (authorisation code with PKCE on a loopback address, the user's own
/// application registration), then picks a project and one of its buckets. Everything else is learned from the
/// bucket when the drive connects: versioning (generations become revisions), hierarchical namespace (real
/// folders and one-operation renames) and requester pays (the project is billed).
/// </remarks>
public sealed class GoogleCloudStorageProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.GoogleCloudStorage);

    private readonly GcsTestHooks? _hooks;

    /// <summary>Creates the factory.</summary>
    public GoogleCloudStorageProviderFactory()
    {
    }

    /// <summary>Creates a factory whose providers use the given test hooks.</summary>
    internal GoogleCloudStorageProviderFactory(GcsTestHooks? hooks) => _hooks = hooks;

    /// <inheritdoc />
    public string Family => ProviderFamilies.GoogleCloudStorage;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    private GcsEndpoints Endpoints => _hooks?.Endpoints ?? GcsEndpoints.Default;

    private OAuthServiceDescription Service => _hooks?.Service ?? GcsSignIn.Service;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new GcsStorageProvider(context, _hooks);
    }

    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        OAuthSignInResult result = await OAuthSignIn.AuthorizeAsync(context, authorizer, Service, null, cancellationToken).ConfigureAwait(false);

        // The account is shown on the drive; a sign-in that cannot tell it is still a sign-in.
        ILogger logger = context.CreateLogger(GcsConstants.LogCategory + ".form");
        AccountInfo? account = null;
        try
        {
            using HttpClient http = Drivio.Providers.OAuth.Http.ProviderHttp.CreateClient(context);
            account = await new GcsAccountReader(http, Endpoints, logger).ReadAsync(cancellationToken, result.Token.AccessToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (!exception.Kind.RequiresUserAction())
        {
            GcsLog.AccountUnavailable(logger, exception);
        }

        return new AuthorizationResult
        {
            Account = account,
            Settings = account is null
                ? ReadOnlyDictionary<string, string>.Empty
                : new Dictionary<string, string>(StringComparer.Ordinal) { [FieldKeys.AccountName] = account.DisplayName }.AsReadOnly(),
        };
    }

    /// <inheritdoc />
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        bool projects = string.Equals(fieldKey, FieldKeys.Project, StringComparison.Ordinal);
        if (!projects && !string.Equals(fieldKey, FieldKeys.Bucket, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync) + " " + fieldKey);
        }

        string? project = null;
        if (!projects)
        {
            project = context.GetString(FieldKeys.Project) ?? throw StorageException.MissingSetting(FieldKeys.Project);
            if (!GcsNames.IsPlausibleProjectId(project))
            {
                throw StorageException.InvalidConfiguration(FieldKeys.Project, "the text is not a project id");
            }
        }

        ILogger logger = context.CreateLogger(GcsConstants.LogCategory + ".form");
        OAuthSession session = OAuthSession.Create(context, Service);
        await using (session.ConfigureAwait(false))
        {
            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var client = new GcsClient(session.Http, Endpoints, null, logger, context.Clock, _hooks?.RetryDelays);
            IReadOnlyList<RemoteChoice> choices = projects
                ? await ListProjectsAsync(client, request?.Progress, cancellationToken).ConfigureAwait(false)
                : await ListBucketsAsync(client, project!, request?.Progress, cancellationToken).ConfigureAwait(false);

            if (request?.SearchText is { Length: > 0 } search)
            {
                choices = [.. choices.Where(choice =>
                    choice.Value.Contains(search, StringComparison.OrdinalIgnoreCase) || choice.Label.Contains(search, StringComparison.OrdinalIgnoreCase))];
            }

            return new RemoteChoiceList(choices);
        }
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
        if (context.GetString(FieldKeys.Bucket) is { } bucket && result.GetError(FieldKeys.Bucket) is null && !GcsNames.IsValidBucketName(bucket))
        {
            errors.Add(new FieldValidationError
            {
                FieldKey = FieldKeys.Bucket,
                Code = FieldValidationCode.PatternMismatch,
                MessageKey = ProviderStringKeys.Validation.PatternMismatch,
            });
        }

        if (context.GetString(FieldKeys.Project) is { } project && result.GetError(FieldKeys.Project) is null && !GcsNames.IsPlausibleProjectId(project))
        {
            errors.Add(new FieldValidationError
            {
                FieldKey = FieldKeys.Project,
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
        if (context.GetString(FieldKeys.Bucket) is not { } bucket || !GcsNames.IsValidBucketName(bucket))
        {
            return null;
        }

        string address = new Uri(Endpoints.Console, "storage/browser/" + GcsKeys.Escape(bucket)).AbsoluteUri;
        if (context.GetString(FieldKeys.Project) is { } project && GcsNames.IsPlausibleProjectId(project))
        {
            address += "?project=" + Uri.EscapeDataString(project);
        }

        return new EndpointSummary("gs://" + bucket, new Uri(address));
    }

    // ------------------------------------------------------------------------------------------------------

    /// <summary>The account's active projects (Resource Manager v1), labelled with their names.</summary>
    private static async Task<IReadOnlyList<RemoteChoice>> ListProjectsAsync(GcsClient client, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var choices = new List<RemoteChoice>();
        string? token = null;
        do
        {
            string? current = token;
            Uri address = GcsClient.Service(
                client.Endpoints.ResourceManager,
                "v1/projects",
                new GcsQuery().Add("filter", "lifecycleState:ACTIVE").Add("pageSize", 500).Add("pageToken", current));
            GcsProjectList page = await client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, address),
                GcsJsonContext.Default.GcsProjectList,
                new GcsRequest { Operation = "Listing projects", Context = GcsErrorContext.Service, Idempotent = true },
                cancellationToken).ConfigureAwait(false);

            foreach (GcsProject project in page.Projects ?? [])
            {
                if (string.IsNullOrEmpty(project.ProjectId)
                    || (project.LifecycleState is { } state && !string.Equals(state, "ACTIVE", StringComparison.Ordinal)))
                {
                    continue;
                }

                choices.Add(new RemoteChoice
                {
                    Value = project.ProjectId,
                    Label = string.IsNullOrWhiteSpace(project.Name) ? project.ProjectId : project.Name,
                    Detail = string.IsNullOrWhiteSpace(project.Name) || project.Name == project.ProjectId
                        ? project.ProjectNumber?.ToString(CultureInfo.InvariantCulture)
                        : project.ProjectId,
                });
            }

            progress?.Report(choices.Count);
            token = string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == current ? null : page.NextPageToken;
        }
        while (token is not null);

        return [.. choices.OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The buckets of a project, with location and default storage class as detail.</summary>
    private static async Task<IReadOnlyList<RemoteChoice>> ListBucketsAsync(GcsClient client, string project, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var choices = new List<RemoteChoice>();
        string? token = null;
        do
        {
            string? current = token;
            Uri address = client.Api("b", new GcsQuery().Add("project", project).Add("maxResults", GcsConstants.MaxListResults).Add("pageToken", current));
            GcsBucketList page;
            try
            {
                page = await client.SendJsonAsync(
                    () => new HttpRequestMessage(HttpMethod.Get, address),
                    GcsJsonContext.Default.GcsBucketList,
                    new GcsRequest { Operation = "Listing buckets", Context = GcsErrorContext.Service, Idempotent = true },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.NotFound || (exception.Kind is StorageErrorKind.Unknown && GcsErrors.GetStatus(exception) == 400))
            {
                throw new StorageException(StorageErrorKind.InvalidConfiguration, "The project does not exist or cannot be used.", exception)
                {
                    SettingKey = FieldKeys.Project,
                    ProviderCode = exception.ProviderCode,
                    ProviderMessage = exception.ProviderMessage,
                };
            }

            foreach (GcsBucket bucket in page.Items ?? [])
            {
                if (string.IsNullOrEmpty(bucket.Name))
                {
                    continue;
                }

                string? detail = (bucket.Location, bucket.StorageClass) switch
                {
                    ({ } location, { } storageClass) => location + " · " + storageClass,
                    ({ } location, null) => location,
                    (null, { } storageClass) => storageClass,
                    _ => null,
                };
                choices.Add(new RemoteChoice { Value = bucket.Name, Label = bucket.Name, Detail = detail });
            }

            progress?.Report(choices.Count);
            token = string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == current ? null : page.NextPageToken;
        }
        while (token is not null);

        return [.. choices.OrderBy(choice => choice.Value, StringComparer.Ordinal)];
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
