using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drivio.Core.Storage;

/// <summary>
/// A provider-neutral, rooted path inside a remote store, for providers that address items by path.
/// </summary>
/// <remarks>
/// <para>
/// Always '/'-separated, always starts with '/', never ends with '/' (except the root itself, which is "/").
/// Segments are kept exactly as given: nothing is escaped, trimmed, case-folded or Unicode-normalised.
/// Comparison is ordinal; case handling and the substitution of names that Windows cannot represent are the
/// job of the virtual file system above the provider, never of this type.
/// </para>
/// <para>
/// The provider contract itself is addressed by <see cref="ItemId"/>. Path-addressed providers use this type
/// to build and take apart their handles (<see cref="ItemId.FromPath"/>, <see cref="ItemId.ToPath"/>).
/// <c>default(StoragePath)</c> is the root. The type is immutable and safe to share between threads.
/// Serialises to and from a plain JSON string.
/// </para>
/// </remarks>
[JsonConverter(typeof(StoragePathJsonConverter))]
public readonly struct StoragePath : IEquatable<StoragePath>, IComparable<StoragePath>
{
    /// <summary>The root of the store, "/".</summary>
    public static readonly StoragePath Root = new("/");

    private readonly string? _value;

    private StoragePath(string value) => _value = value;

    /// <summary>The normalised text of the path, for example <c>/folder/file.txt</c>; "/" for the root.</summary>
    public string Value => _value ?? "/";

    /// <summary><c>true</c> for the root.</summary>
    public bool IsRoot => Value.Length == 1;

    /// <summary>Last segment, or an empty string for the root.</summary>
    public string Name => IsRoot ? string.Empty : Value[(Value.LastIndexOf('/') + 1)..];

    /// <summary>The containing folder; the root is its own parent.</summary>
    public StoragePath Parent
    {
        get
        {
            if (IsRoot)
            {
                return Root;
            }

            int index = Value.LastIndexOf('/');
            return index == 0 ? Root : new StoragePath(Value[..index]);
        }
    }

    /// <summary>Number of segments; 0 for the root.</summary>
    public int Depth => IsRoot ? 0 : Value.AsSpan().Count('/');

    /// <summary>The segments from the root downwards; empty for the root. A new array on every call.</summary>
    public string[] Segments =>
        IsRoot ? Array.Empty<string>() : Value.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Parses a '/'-separated path. Empty segments and "." segments are dropped and ".." never escapes the
    /// root. <c>null</c> and the empty string give the root. A leading '/' is optional.
    /// </summary>
    public static StoragePath Parse(string? path) => FromSegments(path, '/');

    /// <summary>
    /// Parses a Windows-style path such as <c>\folder\file.txt</c> with the same rules as <see cref="Parse"/>,
    /// splitting at '\'. Windows names cannot contain '/', so a '/' is not expected in the input; if one is
    /// present it ends up as a further separator in <see cref="Value"/>.
    /// </summary>
    public static StoragePath FromWindowsPath(string? path) => FromSegments(path, '\\');

    /// <summary>
    /// Builds a path from segments that are already separate names. Unlike <see cref="Parse"/> nothing is
    /// interpreted: each segment is validated with the rules of <see cref="Child"/>.
    /// </summary>
    /// <exception cref="ArgumentException">A segment is empty, ".", ".." or contains '/'.</exception>
    public static StoragePath FromNames(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        StoragePath result = Root;
        foreach (string name in names)
        {
            result = result.Child(name);
        }

        return result;
    }

    private static StoragePath FromSegments(string? path, char separator)
    {
        if (string.IsNullOrEmpty(path))
        {
            return Root;
        }

        string[] parts = path.Split(separator, StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (kept.Count > 0)
                {
                    kept.RemoveAt(kept.Count - 1);
                }

                continue;
            }

            kept.Add(part);
        }

        return kept.Count == 0 ? Root : new StoragePath("/" + string.Join('/', kept));
    }

    /// <summary>
    /// Appends one or more segments ('/'-separated) to this path, with the rules of <see cref="Parse"/>:
    /// "." is dropped and ".." walks up but never above the root. An empty or <c>null</c> argument returns this path.
    /// </summary>
    public StoragePath Combine(string relative)
    {
        if (string.IsNullOrEmpty(relative))
        {
            return this;
        }

        return Parse(IsRoot ? "/" + relative : Value + "/" + relative);
    }

    /// <summary>
    /// Appends exactly one segment without interpreting it. Use this for names that came from a listing or
    /// from the file system, where the text is a name and not a relative path.
    /// </summary>
    /// <param name="name">The child name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty, ".", ".." or contains '/'.</exception>
    public StoragePath Child(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!IsValidSegment(name))
        {
            throw new ArgumentException($"'{name}' is not a valid single path segment.", nameof(name));
        }

        return new StoragePath(IsRoot ? "/" + name : Value + "/" + name);
    }

    /// <summary>
    /// Whether <paramref name="name"/> can be one segment of a path: not empty, not "." or "..", no '/'.
    /// This says nothing about what a particular store or Windows accepts.
    /// </summary>
    public static bool IsValidSegment([NotNullWhen(true)] string? name) =>
        !string.IsNullOrEmpty(name) && name != "." && name != ".." && !name.Contains('/');

    /// <summary>True when <paramref name="other"/> lies strictly below this path.</summary>
    public bool IsAncestorOf(StoragePath other)
    {
        if (IsRoot)
        {
            return !other.IsRoot;
        }

        return other.Value.Length > Value.Length
            && other.Value.StartsWith(Value, StringComparison.Ordinal)
            && other.Value[Value.Length] == '/';
    }

    /// <summary>True when <paramref name="other"/> is this path or lies below it.</summary>
    public bool IsAncestorOrSelf(StoragePath other) => Equals(other) || IsAncestorOf(other);

    /// <summary>Moves a path that lies at or below <paramref name="oldBase"/> to the same place below <paramref name="newBase"/>.</summary>
    /// <exception cref="ArgumentException">This path is neither <paramref name="oldBase"/> nor below it.</exception>
    public StoragePath Rebase(StoragePath oldBase, StoragePath newBase)
    {
        if (Equals(oldBase))
        {
            return newBase;
        }

        if (!oldBase.IsAncestorOf(this))
        {
            throw new ArgumentException($"'{Value}' is not below '{oldBase.Value}'.", nameof(oldBase));
        }

        string tail = oldBase.IsRoot ? Value[1..] : Value[(oldBase.Value.Length + 1)..];
        return newBase.Combine(tail);
    }

    /// <summary>
    /// The part of this path below <paramref name="ancestor"/>, without a leading '/'; empty when both are equal.
    /// </summary>
    /// <exception cref="ArgumentException">This path is neither <paramref name="ancestor"/> nor below it.</exception>
    public string GetRelativeTo(StoragePath ancestor)
    {
        if (Equals(ancestor))
        {
            return string.Empty;
        }

        if (!ancestor.IsAncestorOf(this))
        {
            throw new ArgumentException($"'{Value}' is not below '{ancestor.Value}'.", nameof(ancestor));
        }

        return ancestor.IsRoot ? Value[1..] : Value[(ancestor.Value.Length + 1)..];
    }

    /// <summary>Windows-style rendering: <c>\folder\file.txt</c>, root is <c>\</c>. Names are not escaped.</summary>
    public string ToWindowsPath() => Value.Replace('/', '\\');

    /// <summary>
    /// The path with every segment percent-encoded for use in a URL path (RFC 3986 unreserved characters are
    /// kept, everything else is encoded as UTF-8). The root gives "/".
    /// </summary>
    public string ToUrlPath() =>
        IsRoot ? "/" : "/" + string.Join('/', Segments.Select(Uri.EscapeDataString));

    /// <summary>The handle a path-addressed provider uses when it adopts <see cref="Value"/> as its spelling.</summary>
    public ItemId ToItemId() => new(Value);

    /// <inheritdoc />
    public bool Equals(StoragePath other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <summary>Equality under the given comparison, for stores that are not case-sensitive.</summary>
    public bool Equals(StoragePath other, StringComparison comparison) => string.Equals(Value, other.Value, comparison);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is StoragePath other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <summary>Ordinal comparison of <see cref="Value"/>.</summary>
    public int CompareTo(StoragePath other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>Returns <see cref="Value"/>.</summary>
    public override string ToString() => Value;

    /// <summary>Ordinal equality.</summary>
    public static bool operator ==(StoragePath left, StoragePath right) => left.Equals(right);

    /// <summary>Ordinal inequality.</summary>
    public static bool operator !=(StoragePath left, StoragePath right) => !left.Equals(right);

    /// <summary>Ordinal ordering.</summary>
    public static bool operator <(StoragePath left, StoragePath right) => left.CompareTo(right) < 0;

    /// <summary>Ordinal ordering.</summary>
    public static bool operator <=(StoragePath left, StoragePath right) => left.CompareTo(right) <= 0;

    /// <summary>Ordinal ordering.</summary>
    public static bool operator >(StoragePath left, StoragePath right) => left.CompareTo(right) > 0;

    /// <summary>Ordinal ordering.</summary>
    public static bool operator >=(StoragePath left, StoragePath right) => left.CompareTo(right) >= 0;
}

/// <summary>Writes a <see cref="StoragePath"/> as a JSON string and reads it back through <see cref="StoragePath.Parse"/>.</summary>
public sealed class StoragePathJsonConverter : JsonConverter<StoragePath>
{
    /// <inheritdoc />
    public override StoragePath Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? StoragePath.Root : StoragePath.Parse(reader.GetString());

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, StoragePath value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }
}
