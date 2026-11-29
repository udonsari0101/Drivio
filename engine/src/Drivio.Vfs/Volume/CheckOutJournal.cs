using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Volume;

/// <summary>A local record of check-outs acquired by this volume, separate from upload records.</summary>
/// <remarks>An uncertain pending record is never automatically checked in after a crash.</remarks>
internal sealed class CheckOutJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new();
    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CheckOutRecord> _records = new(StringComparer.Ordinal);

    public CheckOutJournal(string stagingDirectory, ILogger logger)
    {
        _directory = Path.Combine(stagingDirectory, "checkouts");
        _logger = logger;
        Directory.CreateDirectory(_directory);
        AtomicFile.DeleteLeftovers(_directory);
        foreach (string file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            CheckOutRecord? record = AtomicFile.ReadJson<CheckOutRecord>(file, JsonOptions);
            if (record is { ItemId.Length: > 0, Path.Length: > 0 })
                _records[record.ItemId] = record;
            else
                _logger.LogWarning("A collaboration check-out record could not be read; the remote check-out is left untouched.");
        }
    }

    public IReadOnlyList<CheckOutRecord> Snapshot()
    {
        lock (_gate)
            return [.. _records.Values];
    }

    public CheckOutRecord? Get(ItemId item)
    {
        lock (_gate)
            return _records.GetValueOrDefault(item.Value);
    }

    public void RecordPending(ItemId item, string path) => Save(new CheckOutRecord(item.Value, path, false));

    public void RecordOwned(ItemId item, string path) => Save(new CheckOutRecord(item.Value, path, true));

    public void Forget(ItemId item)
    {
        lock (_gate)
        {
            if (AtomicFile.TryDelete(GetPath(item.Value)))
                _records.Remove(item.Value);
        }
    }

    private void Save(CheckOutRecord record)
    {
        lock (_gate)
            SaveLocked(record);
    }

    private void SaveLocked(CheckOutRecord record)
    {
        AtomicFile.WriteJson(GetPath(record.ItemId), record, JsonOptions);
        _records[record.ItemId] = record;
    }

    private string GetPath(string itemId)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(itemId));
        return Path.Combine(_directory, Convert.ToHexString(digest) + ".json");
    }
}

/// <summary>Whether the volume received confirmation that it acquired this check-out.</summary>
internal sealed record CheckOutRecord(string ItemId, string Path, bool Owned);
