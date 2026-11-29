using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// The authorised calls of the service: attaches the access token, signs in again once when the service no
/// longer accepts it and repeats the call, and turns failure answers into <see cref="StorageException"/>s.
/// </summary>
/// <remarks>Thread-safe; one instance per connection.</remarks>
internal sealed class DirectCloudApi
{
    private readonly ILogger _logger;

    public DirectCloudApi(DirectCloudTransport transport, DirectCloudAuthenticator authenticator, ILogger logger)
    {
        Transport = transport;
        Authenticator = authenticator;
        _logger = logger;
    }

    /// <summary>The HTTP side.</summary>
    public DirectCloudTransport Transport { get; }

    /// <summary>The token keeper.</summary>
    public DirectCloudAuthenticator Authenticator { get; }

    /// <summary>A GET call with query parameters.</summary>
    public Task<JsonElement> GetAsync(
        string path,
        IReadOnlyList<KeyValuePair<string, string>>? query,
        string operation,
        DirectCloudCallKind call,
        ItemId? item,
        CancellationToken cancellationToken) =>
        CallAsync(token => Transport.CreateRequest(HttpMethod.Get, Transport.Address(path, query), token), operation, call, item, cancellationToken);

    /// <summary>
    /// A POST call with a <c>multipart/form-data</c> body of text fields; a call whose documentation has no
    /// body (the folder deletion) is sent without one.
    /// </summary>
    public Task<JsonElement> PostAsync(
        string path,
        IReadOnlyList<KeyValuePair<string, string>> form,
        string operation,
        DirectCloudCallKind call,
        ItemId? item,
        CancellationToken cancellationToken) =>
        CallAsync(
            token =>
            {
                HttpRequestMessage request = Transport.CreateRequest(HttpMethod.Post, Transport.Address(path), token);
                if (form.Count > 0)
                {
                    request.Content = DirectCloudTransport.Form(form);
                }

                return request;
            },
            operation,
            call,
            item,
            cancellationToken);

    /// <summary>
    /// The upload call: the body is sent once; when the service turns the token down, the provider signs in
    /// again and sends the body a second time if its source can be rewound, else it reports a transient
    /// failure so that the caller repeats the upload with the new session.
    /// </summary>
    public async Task<JsonElement> UploadAsync(string path, MultipartUploadContent body, ItemId? item, CancellationToken cancellationToken)
    {
        const string Operation = "upload";
        for (int attempt = 0; ; attempt++)
        {
            DirectCloudToken token = await Authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            HttpRequestMessage request = Transport.CreateRequest(HttpMethod.Post, Transport.Address(path), token.Value);
            request.Content = body;
            using var watch = new RequestWatch(Transport.RequestTimeout, Transport.Clock, cancellationToken);
            body.Attach(watch);
            DirectCloudAnswer answer;
            try
            {
                // The content belongs to the caller; the request must not dispose it with itself.
                answer = await Transport.SendAsync(Transport.Upload, new NonDisposingRequest(request), Operation, item, watch, body, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                body.Attach(null);
            }

            if (!answer.Rejected)
            {
                return Check(answer.Root, Operation, DirectCloudCallKind.Name, item);
            }

            DirectCloudLog.TokenRejected(_logger, answer.Root.ValueKind == JsonValueKind.Object ? DirectCloudErrors.CodeOf(answer.Root) : "401");
            if (attempt > 0)
            {
                throw Rejected(answer, Operation, item);
            }

            await Authenticator.RenewAsync(token, discardStale: false, cancellationToken).ConfigureAwait(false);
            if (!body.CanReplay)
            {
                throw new StorageException(StorageErrorKind.Transient, "DirectCloud upload: the session was renewed while the content was sent; the upload has to be repeated.")
                {
                    ItemId = item,
                    ProviderCode = "01",
                };
            }
        }
    }

    /// <summary>Sends a call built for a token; signs in again once when the token is turned down.</summary>
    private async Task<JsonElement> CallAsync(
        Func<string, HttpRequestMessage> build,
        string operation,
        DirectCloudCallKind call,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (int attempt = 0; ; attempt++)
        {
            DirectCloudToken token = await Authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            DirectCloudAnswer answer = await Transport.SendAsync(Transport.Http, build(token.Value), operation, item, null, null, cancellationToken).ConfigureAwait(false);
            if (!answer.Rejected)
            {
                return Check(answer.Root, operation, call, item);
            }

            DirectCloudLog.TokenRejected(_logger, answer.Root.ValueKind == JsonValueKind.Object ? DirectCloudErrors.CodeOf(answer.Root) : "401");
            if (attempt > 0)
            {
                throw Rejected(answer, operation, item);
            }

            await Authenticator.RenewAsync(token, discardStale: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private JsonElement Check(JsonElement root, string operation, DirectCloudCallKind call, ItemId? item)
    {
        if (DirectCloudErrors.IsSuccess(root))
        {
            return root;
        }

        StorageException failure = DirectCloudErrors.FromAnswer(root, operation, call, item);
        DirectCloudLog.RequestFailed(_logger, operation, failure.ProviderCode, failure.Kind);
        throw failure;
    }

    private static StorageException Rejected(DirectCloudAnswer answer, string operation, ItemId? item) =>
        answer.Root.ValueKind == JsonValueKind.Object
            ? new StorageException(StorageErrorKind.AuthenticationRequired, $"DirectCloud {operation}: the service does not accept a newly issued access token.")
            {
                ProviderCode = DirectCloudErrors.CodeOf(answer.Root),
                ProviderMessage = DirectCloudJson.Trim(DirectCloudErrors.MessageOf(answer.Root)),
                ItemId = item,
            }
            : new StorageException(StorageErrorKind.AuthenticationRequired, $"DirectCloud {operation}: the service answered HTTP 401 to a newly issued access token.")
            {
                ProviderCode = "401",
                ItemId = item,
            };

    /// <summary>A request whose disposal leaves its content alone, so that an upload body can be sent again.</summary>
    private sealed class NonDisposingRequest : HttpRequestMessage
    {
        public NonDisposingRequest(HttpRequestMessage inner)
            : base(inner.Method, inner.RequestUri)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            Content = inner.Content;
            inner.Content = null;
            inner.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            Content = null;
            base.Dispose(disposing);
        }
    }
}
