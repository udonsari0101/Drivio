using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drivio.Core.Storage;

/// <summary>
/// Opaque, provider-native handle of one item (file, folder, link or native document) inside one store.
/// </summary>
/// <remarks>
/// <para>
/// For path-addressed stores (WebDAV, SFTP, FTP, object storage) the handle is whatever spelling of the remote
/// path the provider chose; for id-addressed stores (Google Drive, Microsoft Graph, Box, ...) it is the native
/// identifier, combined with a container identifier where the service needs one. Code outside the provider that
/// issued a handle must never parse, build or modify it: the only supported operations are equality, hashing,
/// storing it and handing it back to the same provider.
/// </para>
/// <para>
/// Comparison is ordinal and case-sensitive. <c>default(ItemId)</c> is the empty handle: it never identifies an
/// item and equals <c>new ItemId("")</c>. A handle is only meaningful for the provider instance (drive) it came
/// from; whether it survives a rename or move is told by <see cref="ProviderCapabilities.StableIds"/>.
/// </para>
/// <para>Serialises to and from a plain JSON string, and may be used as a JSON dictionary key.</para>
/// </remarks>
[JsonConverter(typeof(ItemIdJsonConverter))]
public readonly struct ItemId : IEquatable<ItemId>
{
    private readonly string? _value;

    /// <summary>Wraps a provider-native handle.</summary>
    /// <param name="value">The handle text. Must not be <c>null</c>; an empty string gives the empty handle.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <c>null</c>.</exception>
    public ItemId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _value = value;
    }

    /// <summary>The empty handle; identical to <c>default(ItemId)</c>.</summary>
    public static ItemId Empty => default;

    /// <summary>The handle text; never <c>null</c>, empty for the empty handle.</summary>
    public string Value => _value ?? string.Empty;

    /// <summary><c>true</c> for the empty handle, which identifies nothing.</summary>
    public bool IsEmpty => string.IsNullOrEmpty(_value);

    /// <summary>
    /// Builds the handle a path-addressed provider uses for <paramref name="path"/> when it adopts the
    /// plain <see cref="StoragePath.Value"/> spelling. Providers are free to use another spelling.
    /// </summary>
    public static ItemId FromPath(StoragePath path) => new(path.Value);

    /// <summary>
    /// Interprets the handle as a rooted remote path. Only the provider that issued the handle may call this,
    /// and only when it built the handle from a path; the text is normalised by <see cref="StoragePath.Parse"/>.
    /// </summary>
    public StoragePath ToPath() => StoragePath.Parse(Value);

    /// <inheritdoc />
    public bool Equals(ItemId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ItemId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <summary>Returns <see cref="Value"/>.</summary>
    public override string ToString() => Value;

    /// <summary>Ordinal equality of the handle text.</summary>
    public static bool operator ==(ItemId left, ItemId right) => left.Equals(right);

    /// <summary>Ordinal inequality of the handle text.</summary>
    public static bool operator !=(ItemId left, ItemId right) => !left.Equals(right);
}

/// <summary>Writes an <see cref="ItemId"/> as a JSON string (also as a property name) and reads it back.</summary>
public sealed class ItemIdJsonConverter : JsonConverter<ItemId>
{
    /// <inheritdoc />
    public override ItemId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? default : new ItemId(reader.GetString() ?? string.Empty);

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ItemId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }

    /// <inheritdoc />
    public override ItemId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetString() ?? string.Empty);

    /// <inheritdoc />
    public override void WriteAsPropertyName(Utf8JsonWriter writer, ItemId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePropertyName(value.Value);
    }
}
