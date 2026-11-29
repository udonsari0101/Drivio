using System.Text.Json;

namespace Drivio.Core.Settings;

/// <summary>The client identifier and secret from a Google Cloud Desktop app OAuth credential file.</summary>
public sealed class GoogleDesktopOAuthClientFile
{
    private const int MaxFileBytes = 64 * 1024;
    private const string ClientIdSuffix = ".apps.googleusercontent.com";

    private GoogleDesktopOAuthClientFile(string clientId, string clientSecret)
    {
        ClientId = clientId;
        ClientSecret = clientSecret;
    }

    /// <summary>The installed OAuth client's identifier.</summary>
    public string ClientId { get; }

    /// <summary>The installed OAuth client's secret.</summary>
    public string ClientSecret { get; }

    /// <summary>
    /// Reads a selected credential file. Returns null for invalid files. File access errors and cancellation
    /// are reported to the caller. The file cannot override the provider's endpoints or redirect configuration.
    /// </summary>
    public static async Task<GoogleDesktopOAuthClientFile?> TryReadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (length is <= 0 or > MaxFileBytes)
        {
            return null;
        }

        byte[] buffer = new byte[(int)length];
        try
        {
            int count = await file.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken)
                .ConfigureAwait(false);
            return count == buffer.Length ? Parse(buffer) : null;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static GoogleDesktopOAuthClientFile? Parse(ReadOnlyMemory<byte> json)
    {
        if (json.Span.StartsWith("\uFEFF"u8))
        {
            json = json[3..];
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("installed", out JsonElement installed)
                || installed.ValueKind != JsonValueKind.Object
                || root.TryGetProperty("web", out _))
            {
                return null;
            }

            string? clientId = ReadField(installed, "client_id");
            string? clientSecret = ReadField(installed, "client_secret");
            if (clientId is null || !IsGoogleClientId(clientId) || clientSecret is null)
            {
                return null;
            }

            return new GoogleDesktopOAuthClientFile(clientId, clientSecret);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // GetString may encounter a malformed encoded value in an otherwise parseable document.
            return null;
        }
    }

    private static string? ReadField(JsonElement installed, string name)
    {
        if (!installed.TryGetProperty(name, out JsonElement field) || field.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = field.GetString();
        return value is not null
            && value.Length is > 0 and <= ApplicationRegistration.MaxValueLength
            && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            ? value
            : null;
    }

    private static bool IsGoogleClientId(string clientId)
    {
        if (clientId.Length <= ClientIdSuffix.Length || !clientId.EndsWith(ClientIdSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in clientId.AsSpan(0, clientId.Length - ClientIdSuffix.Length))
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        return true;
    }
}
