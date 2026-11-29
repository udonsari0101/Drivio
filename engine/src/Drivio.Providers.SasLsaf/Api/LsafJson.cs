using System.Globalization;
using System.Text.Json;

namespace Drivio.Providers.SasLsaf.Api;

/// <summary>An item of the repository or the workspace as the REST interface describes it.</summary>
internal sealed record LsafItem
{
    /// <summary>The item's path inside its area, starting with '/'.</summary>
    public required string Path { get; init; }

    /// <summary>The item's name; empty for the area's root.</summary>
    public required string Name { get; init; }

    /// <summary>The kind of object as the service names it (<c>file</c>, <c>folder</c>, ...).</summary>
    public string? SchemaType { get; init; }

    /// <summary>Whether the object is a container of other objects (anything that is not a file).</summary>
    public bool IsFolder { get; init; }

    /// <summary>The file is under version control.</summary>
    public bool Versioned { get; init; }

    /// <summary>The current version label (for example "1.2"); <c>null</c> for unversioned items.</summary>
    public string? Version { get; init; }

    /// <summary>The file is checked out.</summary>
    public bool CheckedOut { get; init; }

    /// <summary>Who holds the check-out, as the service names the account.</summary>
    public string? CheckedOutBy { get; init; }

    /// <summary>The service locks the item against changes.</summary>
    public bool Locked { get; init; }

    /// <summary>The service's state of the item, for diagnostics.</summary>
    public string? State { get; init; }

    /// <summary>The electronic-signature state, for diagnostics.</summary>
    public string? SigningStatus { get; init; }
}

/// <summary>One version of a repository file.</summary>
internal sealed record LsafVersion
{
    /// <summary>The version label ("1.0", "1.1", "2.0"); identifies the version within its file.</summary>
    public required string Label { get; init; }

    /// <summary>The check-in comment.</summary>
    public string? Comment { get; init; }

    /// <summary>This is the file's current version.</summary>
    public bool Latest { get; init; }

    /// <summary>When the version was created (UTC).</summary>
    public DateTimeOffset? Created { get; init; }

    /// <summary>Who created the version.</summary>
    public string? CreatedBy { get; init; }

    /// <summary>The size of the version's content in bytes.</summary>
    public long? Size { get; init; }
}

/// <summary>The answer to an action (check-out, check-in, undo).</summary>
/// <param name="Action">The action the service performed.</param>
/// <param name="Status">The service's outcome text.</param>
/// <param name="Item">The item as it is after the action, when the service returned it.</param>
internal sealed record LsafActionResult(string? Action, string? Status, LsafItem? Item);

/// <summary>The error envelope of the REST interface.</summary>
/// <param name="SchemaVersion">Version of the envelope's schema.</param>
/// <param name="HttpStatusCode">The status the service meant (normally the response's status).</param>
/// <param name="ErrorCode">The service's error identifier.</param>
/// <param name="Message">The service's message.</param>
/// <param name="Remediation">What the service suggests doing.</param>
internal sealed record LsafErrorEnvelope(string? SchemaVersion, int? HttpStatusCode, string? ErrorCode, string? Message, string? Remediation)
{
    /// <summary>No envelope could be read.</summary>
    public static LsafErrorEnvelope None { get; } = new(null, null, null, null, null);
}

/// <summary>
/// Tolerant readers of the REST interface's JSON: members are matched without regard to case, booleans and
/// numbers may come as text, lists may come bare or wrapped in an object with an <c>items</c> member, and
/// unknown members are ignored.
/// </summary>
internal static class LsafJson
{
    /// <summary>Reads one item; <paramref name="fallbackPath"/> is used when the record carries no path.</summary>
    public static LsafItem ParseItem(JsonElement element, string? fallbackPath = null)
    {
        string path = GetString(element, "path") ?? fallbackPath ?? "/";
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        string trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        string name = GetString(element, "name") ?? (trimmed == "/" ? string.Empty : trimmed[(trimmed.LastIndexOf('/') + 1)..]);
        string? schemaType = GetString(element, "schemaType") ?? GetString(element, "type");
        string? typeId = GetString(element, "typeId");
        string? kind = schemaType ?? typeId;
        bool folder = kind is null ? path.EndsWith('/') : !kind.Equals("file", StringComparison.OrdinalIgnoreCase);

        return new LsafItem
        {
            Path = trimmed,
            Name = name,
            SchemaType = kind,
            IsFolder = folder,
            Versioned = GetBoolean(element, "versioned") ?? false,
            Version = GetText(element, "version"),
            CheckedOut = GetBoolean(element, "checkedOut") ?? false,
            CheckedOutBy = GetAccount(element, "checkedOutBy"),
            Locked = GetBoolean(element, "locked") ?? false,
            State = GetText(element, "state"),
            SigningStatus = GetText(element, "signingStatus"),
        };
    }

    /// <summary>The entries of a list answer: a bare array, or an object whose <c>items</c> member is one.</summary>
    public static IEnumerable<JsonElement> Entries(JsonElement root)
    {
        JsonElement list = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (!TryGet(root, "items", out list))
            {
                yield break;
            }
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement entry in list.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object)
            {
                yield return entry;
            }
        }
    }

    /// <summary>The total count of a paged list answer; <c>null</c> when it does not say.</summary>
    public static long? TotalCount(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object ? GetInt64(root, "totalCount") ?? GetInt64(root, "total") : null;

    /// <summary>Reads one version record; <c>null</c> when it has no label.</summary>
    public static LsafVersion? ParseVersion(JsonElement element)
    {
        string? label = GetText(element, "version");
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        return new LsafVersion
        {
            Label = label.Trim(),
            Comment = GetText(element, "comment"),
            Latest = GetBoolean(element, "latest") ?? false,
            Created = GetTime(element, "created"),
            CreatedBy = GetAccount(element, "createdBy"),
            Size = GetInt64(element, "size"),
        };
    }

    /// <summary>Reads the answer to an action.</summary>
    public static LsafActionResult ParseAction(JsonElement root, string fallbackPath)
    {
        LsafItem? item = TryGet(root, "item", out JsonElement value) && value.ValueKind == JsonValueKind.Object
            ? ParseItem(value, fallbackPath)
            : null;
        return new LsafActionResult(GetText(root, "action"), GetText(root, "status"), item);
    }

    /// <summary>Reads an error envelope from a response body; <see cref="LsafErrorEnvelope.None"/> when the body is not one.</summary>
    public static LsafErrorEnvelope ParseError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{'))
        {
            return LsafErrorEnvelope.None;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return LsafErrorEnvelope.None;
            }

            long? status = GetInt64(root, "httpStatusCode");
            return new LsafErrorEnvelope(
                GetText(root, "schemaVersion"),
                status is >= 100 and <= 999 ? (int)status.Value : null,
                GetText(root, "errorCode"),
                GetText(root, "message"),
                GetText(root, "remediation"));
        }
        catch (JsonException)
        {
            return LsafErrorEnvelope.None;
        }
    }

    /// <summary>A member as text: strings as they are, numbers and booleans in their JSON spelling.</summary>
    public static string? GetText(JsonElement element, string name)
    {
        if (!TryGet(element, name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static string? GetString(JsonElement element, string name)
    {
        string? text = GetText(element, name);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool? GetBoolean(JsonElement element, string name)
    {
        if (!TryGet(element, name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetInt64(out long number) ? number != 0 : null,
            JsonValueKind.String => value.GetString()?.Trim().ToUpperInvariant() switch
            {
                "TRUE" or "YES" or "Y" or "1" => true,
                "FALSE" or "NO" or "N" or "0" or "" => false,
                _ => null,
            },
            _ => null,
        };
    }

    private static long? GetInt64(JsonElement element, string name)
    {
        if (!TryGet(element, name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out long number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>An account member: a name as text, or an object with an id or a name.</summary>
    private static string? GetAccount(JsonElement element, string name)
    {
        if (!TryGet(element, name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            return GetString(value, "userId") ?? GetString(value, "id") ?? GetString(value, "name") ?? GetString(value, "displayName");
        }

        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
    }

    /// <summary>A time member: ISO 8601 text (UTC unless it says otherwise) or Unix time in seconds or milliseconds.</summary>
    private static DateTimeOffset? GetTime(JsonElement element, string name)
    {
        if (!TryGet(element, name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return DateTimeOffset.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed)
                ? parsed.ToUniversalTime()
                : null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) && number > 0)
        {
            // Values beyond the year 5138 in seconds are milliseconds.
            return number > 100_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(number)
                : DateTimeOffset.FromUnixTimeSeconds(number);
        }

        return null;
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (element.TryGetProperty(name, out value))
        {
            return value.ValueKind != JsonValueKind.Null;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return value.ValueKind != JsonValueKind.Null;
            }
        }

        return false;
    }
}
