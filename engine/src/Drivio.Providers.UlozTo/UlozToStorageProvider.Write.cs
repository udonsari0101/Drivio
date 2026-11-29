using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.UlozTo;

/// <summary>Where an upload ends up: folder, name, and the file it replaces.</summary>
/// <param name="ParentSlug">The destination folder.</param>
/// <param name="Name">The name the file gets.</param>
/// <param name="Replaced">The live file the upload replaces (moved to the trash after the commit); <c>null</c> for none.</param>
internal sealed record UlozToUploadPlan(string ParentSlug, string Name, StorageItem? Replaced);

internal sealed partial class UlozToStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// Up to <see cref="UlozToConstants.MaxSimpleUploadSize"/> the single-request upload of the service's upload
    /// guide: an upload link (a new batch), the file as <c>multipart/form-data</c> to the link's address, then
    /// the file's folder and name through the bulk property update with the file's upload token, then the
    /// commit of the batch. The service reports the MD5 of what it received, which is checked against what was
    /// sent. Larger bodies go through the resumable upload (<see cref="BeginUploadAsync"/>). Until the commit
    /// the file is invisible, so a failed or cancelled upload leaves nothing under the target name.
    /// </remarks>
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        target.Validate();
        options ??= UploadOptions.Default;
        long size = CheckLength(length);
        UlozToUploadPlan plan = await PlanUploadAsync(connection, target, options.Conflict, cancellationToken).ConfigureAwait(false);
        if (size > UlozToConstants.MaxSimpleUploadSize)
        {
            return await UploadThroughSessionAsync(connection, plan, content, size, progress, cancellationToken).ConfigureAwait(false);
        }

        return await UploadSimpleAsync(connection, plan, content, size, options, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The resumable upload of the service's guide: a batch, one registered file with a chunk size the service
    /// accepts (4, 32 or 128 MiB, chosen by the file's size), chunks sent in order, a status poll until the
    /// service assembled the file, then property update and commit as for the single-request upload.
    /// </remarks>
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        target.Validate();
        options ??= UploadOptions.Default;
        long size = CheckLength(totalLength);
        UlozToUploadPlan plan = await PlanUploadAsync(connection, target, options.Conflict, cancellationToken).ConfigureAwait(false);
        return await UlozToUploadSession.StartAsync(this, connection, plan, size, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        ArgumentNullException.ThrowIfNull(resumeToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await UlozToUploadSession.ResumeAsync(this, connection, resumeToken, cancellationToken).ConfigureAwait(false);
    }

    private static long CheckLength(long? length)
    {
        if (length is not { } size)
        {
            throw StorageException.NotSupported("uploads of unknown length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(size, nameof(length));
        if (size == 0)
        {
            // Neither upload of the service takes an empty body (the resumable one needs at least one chunk).
            throw StorageException.NotSupported("empty files");
        }

        return size;
    }

    /// <summary>
    /// Decides folder and name of an upload and enforces the conflict rule: the service itself keeps two files
    /// of one name side by side, so the provider looks first.
    /// </summary>
    internal async Task<UlozToUploadPlan> PlanUploadAsync(UlozToConnection connection, UploadTarget target, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            string slug = FileSlug(existing);
            UlozToFile file = await GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { IsLive: true } live
                ? live
                : throw StorageException.NotFound(existing);
            return new UlozToUploadPlan(file.FolderSlug ?? connection.RootSlug, file.Name, file.ToItem());
        }

        string parentSlug = FolderSlug(target.Parent!.Value);
        string name = target.Name!;
        CheckName(name);
        StorageItem? taken = await FindChildAsync(connection, parentSlug, name, cancellationToken).ConfigureAwait(false);
        if (taken is null)
        {
            return new UlozToUploadPlan(parentSlug, name, null);
        }

        return conflict switch
        {
            ConflictPolicy.Fail => throw StorageException.AlreadyExists(target.Parent.Value, name),
            ConflictPolicy.Rename => new UlozToUploadPlan(parentSlug, await FreeNameAsync(connection, parentSlug, name, cancellationToken).ConfigureAwait(false), null),
            _ when taken.IsFolder => throw StorageException.WrongItemType(taken.Id, ItemKind.File),
            _ => new UlozToUploadPlan(parentSlug, name, taken),
        };
    }

    private async Task<StorageItem> UploadSimpleAsync(
        UlozToConnection connection,
        UlozToUploadPlan plan,
        Stream content,
        long size,
        UploadOptions options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        UlozToApi api = connection.Api;
        UlozToUploadLink link = await CreateUploadLinkAsync(connection, null, cancellationToken).ConfigureAwait(false);
        if (link.UploadUrl is not { } uploadUrl)
        {
            throw UlozToErrors.InvalidResponse("POST upload link", "names no upload address");
        }

        // Documented: the batch file id and the "not explicit content" flag are appended to the link's address.
        var address = new UriBuilder(uploadUrl);
        string query = address.Query.TrimStart('?');
        address.Query = (query.Length == 0 ? string.Empty : query + "&")
            + "batch_file_id=" + UlozToConstants.BatchFileId.ToString(CultureInfo.InvariantCulture) + "&is_porn=false";

        using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var body = new UploadBodyContent(content, size, new ProgressThrottle(progress, _clock), digest);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Headers.TryAddWithoutValidation(
            "Content-Disposition",
            "form-data; name=\"file\"; filename=\"" + AsciiName(plan.Name) + "\"; filename*=utf-8''" + Uri.EscapeDataString(plan.Name));
        var form = new MultipartContent("form-data", "drivio-" + Guid.NewGuid().ToString("N")) { body };
        var request = new HttpRequestMessage(HttpMethod.Post, address.Uri) { Content = form };
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);

        using var watch = new RequestWatch(api.RequestTimeout, _clock, cancellationToken);
        body.Attach(watch);
        using HttpResponseMessage response = await api.SendExternalAsync(api.Transfer, request, "upload", watch, body, cancellationToken).ConfigureAwait(false);
        byte[] bytes = await api.ReadExternalAsync(response, "upload", watch, cancellationToken).ConfigureAwait(false);
        JsonElement? answer = TryParse(bytes);
        int returnCode = answer is { } parsed && UlozToJson.GetInt64(parsed, "return_code") is { } code and >= 100 and <= 599 ? (int)code : (int)response.StatusCode;
        if (!response.IsSuccessStatusCode || returnCode is < 200 or > 299)
        {
            StorageException failure = UploadServiceFailure(response.IsSuccessStatusCode ? returnCode : (int)response.StatusCode, answer, "upload", UlozToApi.GetRetryAfter(response, _clock));

            // A refused link of a one-shot upload is not a session the caller could restart: a new attempt gets a new link.
            throw failure.Kind == StorageErrorKind.SessionExpired
                ? new StorageException(StorageErrorKind.Transient, failure.Message, failure) { ProviderCode = failure.ProviderCode, ProviderMessage = failure.ProviderMessage }
                : failure;
        }

        string? slug = answer is { } ok ? UlozToJson.GetString(ok, "slug") : null;
        if (!UlozToIds.IsValidSlug(slug))
        {
            throw UlozToErrors.InvalidResponse("upload", "names no file");
        }

        if (answer is { } result && UlozToJson.GetInt64(result, "size") is { } stored && stored != size)
        {
            throw StorageException.Integrity(string.Create(CultureInfo.InvariantCulture, $"the service stored {stored} of {size} bytes"));
        }

        string? md5 = body.SentOnce ? Convert.ToHexStringLower(digest.GetHashAndReset()) : null;
        string? reported = answer is { } withDigest ? UlozToJson.GetString(withDigest, "md5") : null;
        if (md5 is not null && reported is not null && !string.Equals(md5, reported, StringComparison.OrdinalIgnoreCase))
        {
            UlozToLog.DigestMismatch(_logger);
            throw StorageException.Integrity("the service's MD5 of the upload differs from the content that was sent");
        }

        if (options.ExpectedHash is { Algorithm: HashAlgorithms.Md5 } expected && (md5 ?? reported) is { } actual && !expected.Matches(new ContentHash(HashAlgorithms.Md5, actual)))
        {
            throw StorageException.Integrity("the content does not have the expected MD5 digest");
        }

        return await CommitUploadAsync(connection, link.PrivateSlug, UlozToConstants.BatchFileId, slug!, plan, md5 ?? reported?.ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<StorageItem> UploadThroughSessionAsync(UlozToConnection connection, UlozToUploadPlan plan, Stream content, long size, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        UlozToUploadSession session = await UlozToUploadSession.StartAsync(this, connection, plan, size, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            try
            {
                foreach (UploadPart part in UploadPlan.Create(size, session.PartSize!.Value))
                {
                    IProgress<long>? partProgress = progress is null ? null : new OffsetProgress(progress, part.Offset);
                    await session.WritePartAsync(part.Offset, content, part.Length, part.IsLast, partProgress, cancellationToken).ConfigureAwait(false);
                }

                return await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is StorageException or OperationCanceledException)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await session.AbortAsync(cleanup.Token).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>
    /// <c>POST /v6/upload/link</c>: a new batch, or (with <paramref name="privateSlug"/>) a renewed link and
    /// signature of an existing one.
    /// </summary>
    internal async Task<UlozToUploadLink> CreateUploadLinkAsync(UlozToConnection connection, string? privateSlug, CancellationToken cancellationToken)
    {
        byte[] body = UlozToJson.Write(writer =>
        {
            writer.WriteString("user_login", connection.Login);
            if (privateSlug is not null)
            {
                writer.WriteString("private_slug", privateSlug);
            }
        });
        JsonElement answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Post, "v6/upload/link", "POST upload link") { Json = body, Call = UlozToCall.Upload },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("POST upload link", "is empty");

        string? slug = UlozToJson.GetString(answer, "private_slug") ?? privateSlug;
        if (!UlozToIds.IsValidSlug(slug))
        {
            throw UlozToErrors.InvalidResponse("POST upload link", "names no batch");
        }

        Uri? upload = Uri.TryCreate(UlozToJson.GetString(answer, "upload_url"), UriKind.Absolute, out Uri? u) && connection.Api.Endpoints.Accepts(u) ? u : null;
        Uri? resumable = Uri.TryCreate(UlozToJson.GetString(answer, "upload_resumable_base_url"), UriKind.Absolute, out Uri? r) && connection.Api.Endpoints.Accepts(r)
            ? (r.AbsoluteUri.EndsWith('/') ? r : new Uri(r.AbsoluteUri + "/"))
            : null;
        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset? expires = UlozToJson.GetInt64(answer, "validity_interval") is { } seconds and > 0
            ? now + TimeSpan.FromSeconds(seconds)
            : UlozToJson.GetTime(answer, "valid_until");
        return new UlozToUploadLink
        {
            UploadUrl = upload,
            PrivateSlug = slug!,
            Signature = UlozToJson.GetString(answer, "upload_signature") is { Length: > 0 } signature ? signature : null,
            ResumableBase = resumable,
            ExpiresUtc = expires,
        };
    }

    /// <summary>
    /// Puts an uploaded file of an uncommitted batch where it belongs and commits the batch: the bulk property
    /// update with the file's upload token (folder and name), then <c>PATCH /v8/upload-batch/private/{slug}</c>
    /// with status <c>confirmed</c> and the account as owner. A replaced file goes to the trash afterwards; a
    /// name the service changed is set again.
    /// </summary>
    internal async Task<StorageItem> CommitUploadAsync(UlozToConnection connection, string privateSlug, int batchFileId, string fileSlug, UlozToUploadPlan plan, string? md5, CancellationToken cancellationToken)
    {
        string uploadToken = privateSlug + ":" + batchFileId.ToString(CultureInfo.InvariantCulture);
        byte[] properties = UlozToJson.Write(writer =>
        {
            UlozToJson.WriteStrings(writer, "slugs", [fileSlug]);
            writer.WriteStartObject("upload_tokens");
            writer.WriteString(fileSlug, uploadToken);
            writer.WriteEndObject();
            writer.WriteString("folder_slug", plan.ParentSlug);
            writer.WriteString("name", plan.Name);
        });
        await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Patch, "v8/file-list/private", "PATCH file list") { Json = properties, Item = UlozToIds.File(fileSlug), Call = UlozToCall.Upload },
            cancellationToken).ConfigureAwait(false);

        byte[] commit = UlozToJson.Write(writer =>
        {
            writer.WriteString("status", "confirmed");
            writer.WriteString("owner_login", connection.Login);
        });
        try
        {
            await connection.Api.SendAsync(
                new UlozToRequest(HttpMethod.Patch, $"v8/upload-batch/private/{UlozToApi.Segment(privateSlug)}", "PATCH upload batch") { Json = commit, Call = UlozToCall.Upload },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict
            && exception.ProviderCode == UlozToErrors.BatchInvalidStatus.ToString(CultureInfo.InvariantCulture))
        {
            // A repeated commit (the first answer was lost): fine when the file is there.
            if (await GetFileAsync(connection, fileSlug, cancellationToken).ConfigureAwait(false) is not { IsLive: true })
            {
                throw;
            }
        }

        if (plan.Replaced is { } replaced)
        {
            await ReplaceCleanupAsync(connection, replaced).ConfigureAwait(false);
        }

        UlozToFile file = await GetFileAsync(connection, fileSlug, cancellationToken).ConfigureAwait(false) is { IsLive: true } live
            ? live
            : throw new StorageException(StorageErrorKind.Transient, "The committed file is not visible yet.") { ItemId = UlozToIds.File(fileSlug) };
        if (!string.Equals(file.Name, plan.Name, StringComparison.Ordinal))
        {
            UlozToLog.NameChangedByService(_logger);
            file = await UpdateFileAsync(connection, fileSlug, UlozToJson.Write(writer => writer.WriteString("name", plan.Name)), null, cancellationToken).ConfigureAwait(false);
        }

        if (md5 is not null)
        {
            _links.SetDigest(fileSlug, md5);
        }

        return file.ToItem(md5);
    }

    /// <summary>The failure of an answer of the upload service (its bodies carry <c>return_code</c> and <c>message</c>).</summary>
    internal static StorageException UploadServiceFailure(int status, JsonElement? answer, string operation, TimeSpan? retryAfter)
    {
        string? message = answer is { } body ? UlozToJson.GetString(body, "message") : null;
        long? error = answer is { } withCode ? UlozToJson.GetInt64(withCode, "error") : null;
        var parsed = new UlozToErrors.ErrorBody(error is >= int.MinValue and <= int.MaxValue ? (int)error : null, message, null);
        return UlozToErrors.FromResponse(status, parsed, retryAfter, operation, null, UlozToCall.Upload);
    }

    /// <summary>Parses a body as JSON; <c>null</c> when it is not.</summary>
    internal static JsonElement? TryParse(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The name as plain ASCII for the quoted <c>filename</c> parameter; the exact name travels in <c>filename*</c> and in the property update.</summary>
    private static string AsciiName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            builder.Append(c is >= ' ' and < '\u007f' and not '"' and not '\\' ? c : '_');
        }

        return builder.ToString();
    }

    /// <summary>Reports the progress of one part as progress of the whole file.</summary>
    private sealed class OffsetProgress(IProgress<long> inner, long offset) : IProgress<long>
    {
        public void Report(long value) => inner.Report(offset + value);
    }
}
