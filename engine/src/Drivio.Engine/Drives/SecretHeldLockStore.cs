using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The engine's <see cref="IHeldLockStore"/>: keeps the server-side locks a drive's volume holds in the drive's
/// protected secret scope (<see cref="SecretScope.ForDrive"/>), because the lock tokens are credentials. All
/// records of a drive are one value (<see cref="Key"/>), so that every change is one protected write.
/// </summary>
/// <remarks>
/// The value is engine bookkeeping, not a credential the user entered: it is never exported with the drive's
/// credentials (<see cref="IsEngineKey"/>) and is removed together with the drive's other secrets. A failure of
/// the secret store is logged and leaves the records as they were; members never throw for it.
/// </remarks>
internal sealed class SecretHeldLockStore : IHeldLockStore
{
    /// <summary>The key of the records in the drive's secret scope.</summary>
    public const string Key = EngineKeyPrefix + "heldLocks";

    /// <summary>The prefix of the keys the engine itself keeps in a drive's secret scope.</summary>
    public const string EngineKeyPrefix = "engine.";

    private readonly ISecretStore _secrets;
    private readonly SecretScope _scope;
    private readonly Guid _driveId;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Dictionary<ItemId, HeldItemLock>? _records;

    /// <summary>Creates the store of one drive.</summary>
    /// <param name="secrets">The engine's secret store.</param>
    /// <param name="driveId">The drive.</param>
    /// <param name="logger">The logger.</param>
    public SecretHeldLockStore(ISecretStore secrets, Guid driveId, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(logger);
        _secrets = secrets;
        _driveId = driveId;
        _scope = SecretScope.ForDrive(driveId);
        _logger = logger;
    }

    /// <summary>Tells whether a key of a drive's secret scope is the engine's own bookkeeping (never exported or imported).</summary>
    /// <param name="key">The key.</param>
    /// <returns>True for such a key.</returns>
    public static bool IsEngineKey(string key) => key is not null && key.StartsWith(EngineKeyPrefix, StringComparison.Ordinal);

    /// <inheritdoc />
    public void Record(HeldItemLock held)
    {
        ArgumentNullException.ThrowIfNull(held);
        lock (_gate)
        {
            Dictionary<ItemId, HeldItemLock> records = LoadLocked();
            var next = new Dictionary<ItemId, HeldItemLock>(records) { [held.Item] = held };
            SaveLocked(next);
        }
    }

    /// <inheritdoc />
    public void Forget(ItemId item)
    {
        lock (_gate)
        {
            Dictionary<ItemId, HeldItemLock> records = LoadLocked();
            if (!records.ContainsKey(item))
            {
                return;
            }

            var next = new Dictionary<ItemId, HeldItemLock>(records);
            next.Remove(item);
            SaveLocked(next);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<HeldItemLock> GetLeftovers()
    {
        lock (_gate)
        {
            return [.. LoadLocked().Values];
        }
    }

    /// <summary>Writes the records as the value of <see cref="Key"/>; for tests of the format.</summary>
    /// <param name="records">The records.</param>
    /// <returns>The value; <see langword="null"/> for none.</returns>
    internal static string? Encode(IReadOnlyCollection<HeldItemLock> records)
    {
        if (records.Count == 0)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteStartArray("locks");
            foreach (HeldItemLock held in records)
            {
                writer.WriteStartObject();
                writer.WriteString("item", held.Item.Value);
                if (held.Path is { } path)
                {
                    writer.WriteString("path", path);
                }

                writer.WriteString("token", held.Token);
                if (held.ExpiresUtc is { } expires)
                {
                    writer.WriteString("expires", expires.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Reads the value of <see cref="Key"/>; damaged entries are skipped.</summary>
    /// <param name="value">The value; <see langword="null"/> for none.</param>
    /// <returns>The records.</returns>
    internal static Dictionary<ItemId, HeldItemLock> Decode(string? value)
    {
        var records = new Dictionary<ItemId, HeldItemLock>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return records;
        }

        using JsonDocument document = JsonDocument.Parse(value);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("locks", out JsonElement locks) || locks.ValueKind != JsonValueKind.Array)
        {
            return records;
        }

        foreach (JsonElement entry in locks.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("item", out JsonElement item) || item.ValueKind != JsonValueKind.String
                || !entry.TryGetProperty("token", out JsonElement token) || token.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(item.GetString()) || string.IsNullOrEmpty(token.GetString()))
            {
                continue;
            }

            string? path = entry.TryGetProperty("path", out JsonElement pathValue) && pathValue.ValueKind == JsonValueKind.String ? pathValue.GetString() : null;
            DateTimeOffset? expires = entry.TryGetProperty("expires", out JsonElement expiresValue) && expiresValue.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(expiresValue.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
                    ? parsed
                    : null;
            var id = new ItemId(item.GetString()!);
            records[id] = new HeldItemLock { Item = id, Path = path, Token = token.GetString()!, ExpiresUtc = expires };
        }

        return records;
    }

    private Dictionary<ItemId, HeldItemLock> LoadLocked()
    {
        if (_records is { } loaded)
        {
            return loaded;
        }

        try
        {
            _records = Decode(_secrets.Get(_scope, Key));
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning("The held locks of drive {DriveId} could not be read ({Kind}).", _driveId, exception.Kind);
            return [];
        }
        catch (JsonException)
        {
            _logger.LogWarning("The record of held locks of drive {DriveId} is damaged and is ignored.", _driveId);
            _records = [];
        }

        return _records;
    }

    private void SaveLocked(Dictionary<ItemId, HeldItemLock> next)
    {
        try
        {
            _secrets.Set(_scope, Key, Encode(next.Values));
            _records = next;
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning("The held locks of drive {DriveId} could not be written ({Kind}).", _driveId, exception.Kind);
        }
    }
}
