using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth.Http;

/// <summary>
/// Handles the service asking the client to slow down: HTTP 429 and 509, and 503 with a <c>Retry-After</c>
/// header. A request with a short <c>Retry-After</c> is sent again after that wait, a bounded number of
/// times; otherwise the failure is reported as <see cref="StorageErrorKind.Throttled"/> with
/// <see cref="StorageException.RetryAfter"/>, so that the caller's retry policy waits as long as the service asked.
/// </summary>
/// <remarks>
/// <para>A 503 without <c>Retry-After</c> is passed through untouched (it is a transient server failure the
/// provider maps). Only requests that can be sent again (<see cref="ProviderHttpRequestOptions.CanResend"/>) are
/// repeated.</para>
/// <para>The reported failure carries what the service said: the first <see cref="MaxBodyBytes"/> bytes of the
/// answer are read, and the error id of a JSON answer becomes <see cref="StorageException.ProviderCode"/> (the
/// HTTP status when it names none) and its message <see cref="StorageException.ProviderMessage"/> (at most
/// 300 characters; a short plain-text answer is taken as the message). The access token of the request is
/// removed from that text. The common shapes are understood: <c>{"error": "id", "error_description" |
/// "description" | "message": "..."}</c> (in that order of preference), <c>{"error": {"errors": [{"reason"}], "code", "status", "message"}}</c>,
/// <c>{"code", "message"}</c> and <c>{"error_summary"}</c>.</para>
/// </remarks>
public sealed class RetryAfterHandler : DelegatingHandler
{
    /// <summary>How much of a rate-limit answer is read for the service's error id and message.</summary>
    public const int MaxBodyBytes = 8 * 1024;

    private const int MaxMessageLength = 300;
    private const int MaxCodeLength = 64;

    private readonly TimeProvider _clock;
    private readonly int _maxRetries;
    private readonly TimeSpan _maxDelay;
    private readonly ILogger _logger;

    /// <summary>Creates the handler.</summary>
    /// <param name="maxRetries">How often a request is sent again after a <c>Retry-After</c>; 0 reports at once.</param>
    /// <param name="maxDelay">The longest <c>Retry-After</c> that is waited out here; longer waits are reported.</param>
    /// <param name="clock">The clock the waits run on.</param>
    /// <param name="logger">The logger; <c>null</c> for none.</param>
    public RetryAfterHandler(int maxRetries, TimeSpan maxDelay, TimeProvider? clock = null, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDelay, TimeSpan.Zero);
        _maxRetries = maxRetries;
        _maxDelay = maxDelay;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Whether a response is the service asking to slow down.</summary>
    /// <param name="response">The response.</param>
    internal static bool IsThrottle(HttpResponseMessage response) =>
        (int)response.StatusCode is 429 or 509
        || (response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter is not null);

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        for (int attempt = 0; ; attempt++)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!IsThrottle(response))
            {
                return response;
            }

            int status = (int)response.StatusCode;
            TimeSpan? retryAfter = RequestTimeoutHandler.GetRetryAfter(response, _clock);
            string operation = RequestTimeoutHandler.Describe(request);

            if (attempt < _maxRetries && retryAfter is { } delay && delay <= _maxDelay && ProviderHttpRequestOptions.CanResend(request))
            {
                response.Dispose();
                Log.RetryAfterWait(_logger, operation, status, delay.TotalSeconds);
                await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            (string? code, string? message) details;
            using (response)
            {
                details = await ReadDetailsAsync(response, request, operation, cancellationToken).ConfigureAwait(false);
            }

            StorageException failure = StorageException.FromHttpStatus(status, operation, retryAfter, providerMessage: details.message);
            if (details.code is { } code)
            {
                failure = new StorageException(failure.Kind, failure.Message)
                {
                    ProviderCode = code,
                    ProviderMessage = failure.ProviderMessage,
                    RetryAfter = failure.RetryAfter,
                };
            }

            Log.Throttled(_logger, operation, status, failure.ProviderCode, retryAfter?.TotalSeconds);
            throw failure;
        }
    }

    /// <summary>Reads the start of a rate-limit answer for the service's error id and message; the status alone is reported when it cannot be read.</summary>
    private async Task<(string? Code, string? Message)> ReadDetailsAsync(
        HttpResponseMessage response,
        HttpRequestMessage request,
        string operation,
        CancellationToken cancellationToken)
    {
        byte[] body;
        try
        {
            body = await ReadStartAsync(response.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is IOException or HttpRequestException or StorageException or OperationCanceledException or ObjectDisposedException)
        {
            // The answer is only a detail of the failure the status already classifies.
            Log.ThrottleBodyUnreadable(_logger, operation, exception);
            return (null, null);
        }

        (string? code, string? message) = Parse(body, response.Content.Headers.ContentType?.MediaType);
        return (code, Trim(OAuthErrors.Redact(message, request.Headers.Authorization?.Parameter)));
    }

    private static async Task<byte[]> ReadStartAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is 0)
        {
            return [];
        }

        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            byte[] buffer = new byte[MaxBodyBytes];
            int filled = 0;
            while (filled < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            return buffer.AsSpan(0, filled).ToArray();
        }
    }

    /// <summary>The service's error id and message of an answer; <c>(null, null)</c> when it has neither.</summary>
    internal static (string? Code, string? Message) Parse(ReadOnlySpan<byte> body, string? mediaType)
    {
        ReadOnlySpan<byte> trimmed = body.Trim(" \t\r\n"u8);
        if (trimmed.IsEmpty)
        {
            return (null, null);
        }

        if (trimmed[0] == (byte)'{')
        {
            return ParseJson(trimmed);
        }

        bool text = mediaType is null || mediaType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase);
        if (!text || trimmed[0] == (byte)'<')
        {
            // Markup or a binary answer says nothing worth carrying.
            return (null, null);
        }

        string value = Encoding.UTF8.GetString(trimmed);
        return (null, value.Any(char.IsControl) ? new string([.. value.Select(c => char.IsControl(c) ? ' ' : c)]) : value);
    }

    private static (string? Code, string? Message) ParseJson(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Skip });
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? code = null;
            string? message = null;
            if (root.TryGetProperty("error", out JsonElement error))
            {
                if (error.ValueKind == JsonValueKind.Object)
                {
                    // {"error": {"code": 429, "message": "...", "status": "RESOURCE_EXHAUSTED", "errors": [{"reason": "rateLimitExceeded"}]}}
                    if (error.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array
                        && errors.GetArrayLength() > 0 && errors[0].ValueKind == JsonValueKind.Object)
                    {
                        code = AsCode(Text(errors[0], "reason"));
                    }

                    // The code before the status: Google repeats the HTTP status there, Microsoft Graph names the error.
                    code ??= AsCode(Text(error, "code")) ?? AsCode(Text(error, "status"));
                    message = Text(error, "message");
                }
                else if (error.ValueKind == JsonValueKind.String)
                {
                    string? value = error.GetString();
                    code = AsCode(value);
                    if (code is null)
                    {
                        message = value;
                    }
                }
            }

            code ??= AsCode(Text(root, "code")) ?? AsCode(Text(root, "error_code")) ?? AsCode(Text(root, "errorCode")) ?? AsCode(Text(root, "error_summary"));
            // A plain description before a message: services that send both localise the message (Yandex Disk).
            message ??= Text(root, "error_description") ?? Text(root, "description") ?? Text(root, "message")
                ?? Text(root, "error_message") ?? Text(root, "detail") ?? Text(root, "error_summary");
            return (code, message);
        }
        catch (JsonException)
        {
            // A cut-off or malformed answer: the status alone is reported.
            return (null, null);
        }
    }

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    /// <summary>The value when it has the shape of an error id (letters, digits, '_', '-', '.', '/', ':'); <c>null</c> for free text.</summary>
    private static string? AsCode(string? value)
    {
        string? trimmed = value?.Trim().TrimEnd('/', '.');
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxCodeLength)
        {
            return null;
        }

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.' and not '/' and not ':')
            {
                return null;
            }
        }

        return trimmed;
    }

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();
        return value.Length <= MaxMessageLength ? value : value[..MaxMessageLength];
    }
}
