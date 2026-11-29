using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// Crash-safe, drive-scoped record of multipart uploads started by this provider. A bucket listing cannot
/// identify which client started an upload, so cleanup only ever aborts IDs previously saved here.
/// </summary>
internal sealed class S3MultipartJournal(Guid driveId, ISecretAccessor secrets, TimeProvider clock, ILogger logger)
{
    internal const string SecretKey = "s3.multipart-journal.v1";
    internal static readonly TimeSpan AbandonAfter = TimeSpan.FromDays(30);
    private const int MaxCleanupPerConnect = 4;
    private static readonly TimeSpan CleanupRequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly ConcurrentDictionary<Guid, object> Gates = new();
    private static readonly ConcurrentDictionary<string, byte> OpenUploads = new(StringComparer.Ordinal);
    private readonly object _gate = Gates.GetOrAdd(driveId, static _ => new object());

    public void Track(S3Session session, string key, string uploadId, bool open)
    {
        var entry = new S3PendingUpload(Scope(session), key, uploadId, clock.GetUtcNow());
        lock (_gate)
        {
            List<S3PendingUpload> entries = Read();
            entries.RemoveAll(candidate => candidate.Scope == entry.Scope && candidate.Key == key && candidate.UploadId == uploadId);
            if (entries.Count >= 4096)
            {
                throw new InvalidOperationException("The S3 multipart journal is full; cleanup must succeed before another upload starts.");
            }

            entries.Add(entry);
            Write(entries);
        }

        if (open)
        {
            OpenUploads[OpenKey(entry.Scope, key, uploadId)] = 0;
        }
    }

    public void Open(S3Session session, string key, string uploadId)
    {
        OpenUploads[OpenKey(Scope(session), key, uploadId)] = 0;
        Touch(session, key, uploadId);
    }

    public void Close(S3Session session, string key, string uploadId) =>
        OpenUploads.TryRemove(OpenKey(Scope(session), key, uploadId), out _);

    /// <summary>Refreshes a tracked upload at most once a day; foreign resume tokens are never enrolled.</summary>
    public void Touch(S3Session session, string key, string uploadId)
    {
        try
        {
            lock (_gate)
            {
                List<S3PendingUpload> entries = Read();
                int index = entries.FindIndex(entry => entry.Scope == Scope(session) && entry.Key == key && entry.UploadId == uploadId);
                if (index < 0 || clock.GetUtcNow() - entries[index].LastActivityUtc < TimeSpan.FromDays(1))
                {
                    return;
                }

                entries[index] = entries[index] with { LastActivityUtc = clock.GetUtcNow() };
                Write(entries);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            S3Log.MultipartJournalFailed(logger, exception);
        }
    }

    public void Forget(S3Session session, string key, string uploadId)
    {
        Close(session, key, uploadId);
        try
        {
            lock (_gate)
            {
                List<S3PendingUpload> entries = Read();
                if (entries.RemoveAll(entry => entry.Scope == Scope(session) && entry.Key == key && entry.UploadId == uploadId) > 0)
                {
                    Write(entries);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A completed upload is harmless in the journal: a later abort returns NoSuchUpload.
            S3Log.MultipartJournalFailed(logger, exception);
        }
    }

    public async Task CleanupAsync(S3StorageProvider provider, S3Session session)
    {
        List<S3PendingUpload> expired;
        try
        {
            lock (_gate)
            {
                DateTimeOffset before = clock.GetUtcNow() - AbandonAfter;
                string scope = Scope(session);
                expired = Read()
                    .Where(entry => entry.Scope == scope
                        && entry.LastActivityUtc <= before
                        && !OpenUploads.ContainsKey(OpenKey(entry.Scope, entry.Key, entry.UploadId))
                        && session.Keys.FromKey(entry.Key, isFolder: false) is not null)
                    .Take(MaxCleanupPerConnect)
                    .ToList();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            S3Log.MultipartJournalFailed(logger, exception);
            return;
        }

        foreach (S3PendingUpload entry in expired)
        {
            ItemId item = session.Keys.FromKey(entry.Key, isFolder: false)!.Value;
            using var timeout = new CancellationTokenSource(CleanupRequestTimeout);
            try
            {
                await provider.CallAsync(
                    session,
                    "Cleaning up an abandoned multipart upload",
                    (client, watch) => client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
                    {
                        BucketName = session.Bucket,
                        Key = entry.Key,
                        UploadId = entry.UploadId,
                    }, watch.Token),
                    timeout.Token,
                    item,
                    S3ErrorContext.UploadSession).ConfigureAwait(false);
                Forget(session, entry.Key, entry.UploadId);
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
            {
                Forget(session, entry.Key, entry.UploadId);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                S3Log.AbortFailed(logger, exception);
            }
        }
    }

    private List<S3PendingUpload> Read()
    {
        string? json = secrets.Get(SecretKey);
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        List<S3PendingUpload>? entries = JsonSerializer.Deserialize(json, S3MultipartJournalJson.Default.ListS3PendingUpload);
        if (entries is null || entries.Count > 4096 || entries.Any(entry =>
                string.IsNullOrEmpty(entry.Scope) || string.IsNullOrEmpty(entry.Key) || string.IsNullOrEmpty(entry.UploadId)))
        {
            throw new JsonException("The S3 multipart journal is malformed.");
        }

        return entries;
    }

    private void Write(List<S3PendingUpload> entries) =>
        secrets.Set(SecretKey, entries.Count == 0 ? null : JsonSerializer.Serialize(entries, S3MultipartJournalJson.Default.ListS3PendingUpload));

    private static string OpenKey(string scope, string key, string uploadId) =>
        string.Join('\0', scope, key, uploadId);

    private static string Scope(S3Session session)
    {
        S3Settings settings = session.Settings;
        string endpoint = settings.EndpointKind switch
        {
            S3EndpointKind.AwsRegional => "aws-regional",
            S3EndpointKind.Fixed => settings.FixedEndpoint!.AbsoluteUri,
            _ => settings.EndpointTemplate ?? string.Join(';', settings.RegionEndpoints
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + "=" + pair.Value.Endpoint.AbsoluteUri)),
        };
        string value = string.Join('\0', settings.StorageKey, settings.AccessKeyId, session.Bucket, settings.RootPrefix, endpoint);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}

internal sealed record S3PendingUpload(string Scope, string Key, string UploadId, DateTimeOffset LastActivityUtc);

[JsonSerializable(typeof(List<S3PendingUpload>))]
internal sealed partial class S3MultipartJournalJson : JsonSerializerContext
{
}
