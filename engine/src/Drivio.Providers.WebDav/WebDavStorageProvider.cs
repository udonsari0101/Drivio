using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Configuration;
using Drivio.Providers.WebDav.Http;
using Drivio.Providers.WebDav.Protocol;

namespace Drivio.Providers.WebDav;

/// <summary>
/// The WebDAV provider (RFC 4918 with the RFC 4331 quota properties), for generic servers, IIS, the NAS
/// presets and Nextcloud / ownCloud. Items are addressed by their path below the drive's root.
/// </summary>
/// <remarks>
/// <para>
/// Server abilities are detected at connect and reported truthfully in <see cref="Info"/>: class 2 locks,
/// quota, how modification times can be kept, case sensitivity, Nextcloud chunked uploads. Quirks are learned
/// while the connection runs: a server that ignores Range is read by skipping, one that refuses chunked
/// transfer-encoding gets lengths (unknown lengths are spooled), one that refuses "Expect: 100-continue" no
/// longer gets the header, one that keeps its own times is not asked to set them again. What was learned is
/// stored with the drive (<see cref="FieldKeys.ServerQuirks"/>, <see cref="WebDavQuirks"/>) and applied from
/// the next connect on, so that <see cref="Info"/> leaves out what the server does not really do (no
/// <see cref="ProviderCapabilities.RangedRead"/> for a server that ignores Range, no time setting for one that
/// ignores the time properties). A server that later honours Range is noticed and that quirk is forgotten.
/// </para>
/// <para>
/// Thread-safe for concurrent calls on all members. Every request runs on the pooled connections of the
/// current transport under an inactivity limit (the drive's time-out); nothing blocks a thread on I/O.
/// </para>
/// </remarks>
internal sealed partial class WebDavStorageProvider : IComposedWebDavProvider, IFileLockOperations
{
    /// <summary>Largest page of a listing.</summary>
    internal const int MaxListPageSize = 1000;

    /// <summary>Simultaneous requests the provider wants from its callers.</summary>
    internal const int MaxConcurrency = 8;

    private const string XmlContentType = "application/xml";

    private static readonly HttpMethod Propfind = new("PROPFIND");
    private static readonly HttpMethod Proppatch = new("PROPPATCH");
    private static readonly HttpMethod Mkcol = new("MKCOL");
    private static readonly HttpMethod MoveMethod = new("MOVE");
    private static readonly HttpMethod CopyMethod = new("COPY");
    private static readonly HttpMethod LockMethod = new("LOCK");
    private static readonly HttpMethod UnlockMethod = new("UNLOCK");

    private readonly ProviderContext _context;
    private readonly WebDavCompositionOptions? _composition;
    private readonly string _family;
    private readonly ProviderCapabilities _withheld;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly WebDavCredentials _credentials = new();
    private readonly HrefDecoder _hrefs = new();
    private readonly LockRegistry _locks = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    private WebDavConnectionSettings? _settings;
    private CertificateTrust? _trust;
    private WebDavSession? _session;
    private WebDavConnectionView? _connection;
    private ProviderInfo _info;
    private int _disposed;
    private int _lengthRequired;
    private int _chunkedAccepted;
    private int _expectRejected;
    private int _rangeIgnored;
    private int _timesIneffective;

    /// <summary>Serialises <see cref="StoreQuirks"/>, so that the newest set of quirks is the one stored last.</summary>
    private readonly Lock _quirkGate = new();

    /// <summary>The quirks stored with the drive (read at construction, written by <see cref="StoreQuirks"/>); guarded by <see cref="_quirkGate"/>.</summary>
    private WebDavQuirks _storedQuirks;

    /// <summary>The credential in force was typed into a prompt for this provider (used only under the connect gate).</summary>
    private bool _credentialsFromPrompt;

    /// <summary>Creates the provider; performs no I/O.</summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="composition">How another family composes this provider; <c>null</c> for a WebDAV drive.</param>
    public WebDavStorageProvider(ProviderContext context, WebDavCompositionOptions? composition = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _composition = composition;
        _family = composition?.Family ?? context.Family;
        _withheld = composition?.WithheldCapabilities ?? ProviderCapabilities.None;
        _logger = context.CreateLogger(WebDavLog.Category);
        _clock = context.Clock;
        ApplyStoredQuirks(WebDavQuirkTokens.Parse(context.GetString(FieldKeys.ServerQuirks)));
        _info = new ProviderInfo
        {
            Family = _family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities & ~_withheld,
            Limits = ProviderLimits.Default with { MaxConcurrency = MaxConcurrency, MaxListPageSize = MaxListPageSize },
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <inheritdoc />
    public WebDavConnectionView? Connection => Volatile.Read(ref _connection);

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature =>
        typeof(TFeature) == typeof(IFileLockOperations) && Info.Can(ProviderCapabilities.Locking) ? this as TFeature : null;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _session, null)?.Transport.Retire();
        }
        finally
        {
            _connectGate.Release();
        }
    }

    // ------------------------------------------------------------------------------------------ quirks

    /// <summary>The quirks known now.</summary>
    internal WebDavQuirks KnownQuirks =>
        (Volatile.Read(ref _rangeIgnored) == 1 ? WebDavQuirks.NoRange : WebDavQuirks.None)
        | (Volatile.Read(ref _lengthRequired) == 1 ? WebDavQuirks.NeedsContentLength : WebDavQuirks.None)
        | (Volatile.Read(ref _expectRejected) == 1 ? WebDavQuirks.NoExpectContinue : WebDavQuirks.None)
        | (Volatile.Read(ref _timesIneffective) == 1 ? WebDavQuirks.TimesIgnored : WebDavQuirks.None);

    private void ApplyStoredQuirks(WebDavQuirks stored)
    {
        _storedQuirks = stored;
        _rangeIgnored = (stored & WebDavQuirks.NoRange) != 0 ? 1 : 0;
        _lengthRequired = (stored & WebDavQuirks.NeedsContentLength) != 0 ? 1 : 0;
        _expectRejected = (stored & WebDavQuirks.NoExpectContinue) != 0 ? 1 : 0;
        _timesIneffective = (stored & WebDavQuirks.TimesIgnored) != 0 ? 1 : 0;
    }

    /// <summary>
    /// Stores the quirks known now with the drive when they differ from what is stored; does nothing without a
    /// settings sink. Called after a quirk was learned or forgotten.
    /// </summary>
    private void StoreQuirks()
    {
        lock (_quirkGate)
        {
            WebDavQuirks known = KnownQuirks;
            if (known == _storedQuirks)
            {
                return;
            }

            _storedQuirks = known;
            _context.Remember(FieldKeys.ServerQuirks, WebDavQuirkTokens.Format(known));
        }
    }

    // ------------------------------------------------------------------------------------------ sessions

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

    /// <summary>The entry check of every member: not disposed, not cancelled before anything happened.</summary>
    private void Enter(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private SessionLease AcquireSession()
    {
        while (true)
        {
            ThrowIfDisposed();
            WebDavSession session = Volatile.Read(ref _session)
                ?? throw new InvalidOperationException("The WebDAV provider is not connected; call ConnectAsync first.");
            if (session.Transport.TryAcquire())
            {
                if (Volatile.Read(ref _disposed) == 1)
                {
                    session.Transport.Release();
                    ThrowIfDisposed();
                }

                return new SessionLease(session);
            }
        }
    }

    private WebDavServerProfile Profile => Volatile.Read(ref _session)?.Profile
        ?? throw new InvalidOperationException("The WebDAV provider is not connected; call ConnectAsync first.");

    private TimeSpan RequestTimeout => _settings?.RequestTimeout ?? ProviderTimeouts.Default.Request;

    // ------------------------------------------------------------------------------------------ requests

    private static HttpRequestMessage NewRequest(HttpMethod method, Uri url) => new(method, url)
    {
        Version = HttpVersion.Version11,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    private static ByteArrayContent XmlBody(string xml)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(xml));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(XmlContentType) { CharSet = "utf-8" };
        return content;
    }

    /// <summary>
    /// Sends a request and maps transport failures. The watchdog limits the time without progress; it is
    /// kicked by upload bodies while they move.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        WebDavTransport transport,
        HttpRequestMessage request,
        HttpCompletionOption completion,
        InactivityWatchdog watchdog,
        bool connecting,
        CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            HttpResponseMessage response = await transport.Client.SendAsync(request, completion, watchdog.Token).ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                WebDavLog.Exchange(
                    _logger,
                    request.Method.Method,
                    request.RequestUri?.AbsolutePath ?? string.Empty,
                    (int)response.StatusCode,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            return response;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            throw MapTransportFailure(exception, request.Method.Method, watchdog, connecting);
        }
    }

    private StorageException MapTransportFailure(Exception exception, string method, InactivityWatchdog? watchdog, bool connecting)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is StorageException storage)
            {
                return storage;
            }
        }

        if (exception is OperationCanceledException && (watchdog is null || watchdog.Expired))
        {
            return StorageException.Timeout(method, exception);
        }

        bool tls = exception is AuthenticationException
            || exception.InnerException is AuthenticationException
            || exception is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError };
        if (tls)
        {
            if (_trust?.LastRefusal is { } refusal)
            {
                return StorageException.UntrustedServer($"the certificate of {refusal.ServerName} failed validation ({refusal.Problems})", exception);
            }

            if (connecting)
            {
                WebDavConnectionSettings? settings = _settings;
                string key = settings?.TlsMinimumExplicit == true ? FieldKeys.TlsVersion : FieldKeys.Secure;
                return new StorageException(
                    StorageErrorKind.InvalidConfiguration,
                    $"The secure connection could not be established ({exception.Message}).",
                    exception)
                {
                    SettingKey = key,
                };
            }

            return StorageException.Offline("the secure connection could not be established", exception);
        }

        if (exception is HttpRequestException http)
        {
            if (http.HttpRequestError == HttpRequestError.ProxyTunnelError)
            {
                return http.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                    ? new StorageException(StorageErrorKind.ProxyAuthenticationRequired, "The proxy refused the credentials.", exception) { ProviderCode = "407" }
                    : StorageException.Offline("the proxy could not open a tunnel", exception);
            }

            if (http.HttpRequestError == HttpRequestError.InvalidResponse)
            {
                return StorageException.Transient($"{method} got an invalid response.", exception);
            }

            return StorageException.Offline($"{method} could not be sent ({http.HttpRequestError})", exception);
        }

        if (exception is IOException or SocketException)
        {
            return StorageException.Offline($"{method} broke off", exception);
        }

        return StorageException.From(exception, method);
    }

    /// <summary>The failure for an unsuccessful response; reads the start of the body for the server's message.</summary>
    private async Task<StorageException> FailureAsync(
        HttpResponseMessage response,
        HttpRequestMessage request,
        DavOperation operation,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        int status = (int)response.StatusCode;
        if (status == 401
            && request.Options.TryGetValue(WebDavAuthenticationHandler.ReplayImpossible, out bool replayImpossible)
            && replayImpossible)
        {
            return new StorageException(
                StorageErrorKind.Transient,
                $"{request.Method.Method} was asked to sign in again after its body had been sent; the request has to be repeated.")
            {
                ProviderCode = "401",
                ItemId = item,
            };
        }

        DavErrorBody body = await DavErrors.ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        TimeSpan? retryAfter = DavErrors.GetRetryAfter(response, _clock.GetUtcNow());
        return DavErrors.Create(status, operation, request.Method.Method, body, retryAfter, item);
    }

    /// <summary>
    /// Sends a request whose answer is small and read completely: the response is buffered under the
    /// inactivity limit and returned for inspection. The caller disposes it.
    /// </summary>
    private async Task<HttpResponseMessage> ExchangeAsync(
        WebDavTransport transport,
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        bool connecting = false)
    {
        using var watchdog = new InactivityWatchdog(RequestTimeout, cancellationToken);
        if (request.Content is UploadContent upload)
        {
            upload.Attach(watchdog);
        }

        return await SendAsync(transport, request, HttpCompletionOption.ResponseContentRead, watchdog, connecting, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------ PROPFIND

    private IEnumerable<XName> ItemProperties(WebDavServerProfile profile, bool withLocks)
    {
        yield return DavNames.ResourceType;
        yield return DavNames.GetContentLength;
        yield return DavNames.GetLastModified;
        yield return DavNames.CreationDate;
        yield return DavNames.GetETag;
        yield return DavNames.GetContentType;
        if (profile.Times == TimeConvention.Win32Properties || profile.IsIis)
        {
            yield return DavNames.Win32FileAttributes;
        }

        if (!profile.CaseSensitive)
        {
            // Servers that match names without regard to case may echo the asked spelling in the href.
            yield return DavNames.DisplayName;
        }

        if (withLocks && profile.SupportsLocks)
        {
            yield return DavNames.LockDiscovery;
        }

        if (profile.IsNextcloud)
        {
            yield return DavNames.OcPermissions;
            yield return DavNames.OcChecksums;
        }
    }

    /// <summary>
    /// PROPFIND depth 0 of one handle. Returns <c>null</c> on 404 (and 409, which some servers send for a
    /// missing parent). A collection addressed without its trailing slash is asked for again with it when the
    /// server redirects.
    /// </summary>
    private async Task<DavResponse?> StatAsync(WebDavSession session, string handle, IEnumerable<XName> properties, CancellationToken cancellationToken)
    {
        string body = DavXml.Propfind(properties);
        Uri url = session.Url(handle);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = NewRequest(Propfind, url);
            request.Headers.TryAddWithoutValidation("Depth", "0");
            request.Content = XmlBody(body);
            using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is 404 or 410 or 409)
            {
                return null;
            }

            if (status is 301 or 302 or 307 or 308 && attempt == 0 && !DavPath.IsFolder(handle))
            {
                url = session.Url(DavPath.AsFolder(handle));
                continue;
            }

            if (status != 207)
            {
                throw await FailureAsync(response, request, DavOperation.Stat, new ItemId(handle), cancellationToken).ConfigureAwait(false);
            }

            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var reader = new MultiStatusReader(stream);
                string requestPath = session.ServerPath(handle);
                DavResponse? first = null;
                DavResponse? match = null;
                while (await ReadResponseAsync(reader).ConfigureAwait(false) is { } element)
                {
                    DavResponse parsed = ParseResponse(element, requestPath);
                    first ??= parsed;
                    if (string.Equals(parsed.Path, HrefDecoder.TrimTrailingSlash(requestPath), session.Profile.PathComparison))
                    {
                        match = parsed;
                        break;
                    }
                }

                DavResponse? result = match ?? first;

                // Some servers answer a missing item with a multistatus whose only response says 404.
                return result is null || (result.Status is >= 400 && result.Properties.Count == 0) ? null : result;
            }
        }

        return null;
    }

    private DavResponse ParseResponse(XElement element, string requestPath)
    {
        DavResponse parsed = DavResponse.Parse(element, _hrefs, requestPath, out bool learnedUnencoded);
        if (learnedUnencoded)
        {
            WebDavLog.UnencodedHrefs(_logger);
        }

        return parsed;
    }

    private static async Task<XElement?> ReadResponseAsync(MultiStatusReader reader)
    {
        try
        {
            return await reader.ReadNextAsync().ConfigureAwait(false);
        }
        catch (System.Xml.XmlException exception)
        {
            throw StorageException.Transient("The server sent a malformed multistatus body.", exception);
        }
    }

    // ------------------------------------------------------------------------------------------ items

    /// <summary>Builds an item from a response.</summary>
    /// <param name="response">The parsed response.</param>
    /// <param name="handle">The item's handle; its trailing slash is corrected to the kind the server reported.</param>
    /// <param name="name">The item's name ("" for the root).</param>
    private static StorageItem ToItem(DavResponse response, string handle, string name)
    {
        bool folder = response.IsCollection;
        string id = handle == DavPath.Root ? DavPath.Root : folder ? DavPath.AsFolder(handle) : DavPath.AsFile(handle);
        ItemFlags flags = ItemFlags.None;
        if (DavProperties.ParseWin32Attributes(response.GetText(DavNames.Win32FileAttributes)) is { } attributes)
        {
            flags |= DavProperties.FlagsFromWin32Attributes(attributes);
        }

        ItemPermissions? permissions = DavProperties.ParseOcPermissions(response.GetText(DavNames.OcPermissions), folder, out bool shared);
        if (shared)
        {
            flags |= ItemFlags.Shared;
        }

        if (response.Get(DavNames.LockDiscovery)?.Element(DavNames.ActiveLock) is not null)
        {
            flags |= ItemFlags.Locked;
        }

        return new StorageItem
        {
            Id = new ItemId(id),
            ParentId = id == DavPath.Root ? null : new ItemId(DavPath.Parent(id)),
            Name = id == DavPath.Root ? string.Empty : name,
            Kind = folder ? ItemKind.Folder : ItemKind.File,
            Size = folder ? null : DavProperties.ParseLong(response.GetText(DavNames.GetContentLength)),
            ModifiedUtc = DavProperties.ParseHttpDate(response.GetText(DavNames.GetLastModified))
                ?? DavProperties.ParseHttpDate(response.GetText(DavNames.Win32LastModifiedTime)),
            CreatedUtc = DavProperties.ParseIsoDate(response.GetText(DavNames.CreationDate))
                ?? DavProperties.ParseHttpDate(response.GetText(DavNames.Win32CreationTime)),
            Version = response.GetText(DavNames.GetETag),
            MimeType = folder ? null : response.GetText(DavNames.GetContentType),
            Hashes = folder ? [] : DavProperties.ParseOcChecksums(response.Get(DavNames.OcChecksums)),
            Flags = flags,
            Permissions = permissions,
        };
    }

    /// <summary>The current state of the item at a handle, or <c>null</c>.</summary>
    private async Task<StorageItem?> StatItemAsync(WebDavSession session, string handle, CancellationToken cancellationToken)
    {
        DavResponse? response = await StatAsync(session, handle, ItemProperties(session.Profile, withLocks: true), cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return null;
        }

        string name = DavPath.Name(handle);
        if (handle != DavPath.Root && !session.Profile.CaseSensitive)
        {
            // A server that matches names without regard to case: report the stored spelling, which the
            // href or the display name tells (the href may just echo the spelling that was asked for).
            foreach (string? candidate in new[] { HrefDecoder.LastSegment(response.Path), response.GetText(DavNames.DisplayName) })
            {
                if (candidate is { Length: > 0 }
                    && !string.Equals(candidate, name, StringComparison.Ordinal)
                    && string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
                {
                    name = candidate;
                    handle = DavPath.Child(DavPath.Parent(handle), name, DavPath.IsFolder(handle));
                    break;
                }
            }
        }

        return ToItem(response, handle, name);
    }

    /// <summary>Checks a name against the store's rules; throws <see cref="StorageErrorKind.InvalidName"/>.</summary>
    private void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Info.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }

    // ------------------------------------------------------------------------------------------ preconditions and lock tokens

    /// <summary>Whether a version can go into If-Match (weak tags never match there).</summary>
    private static bool IsStrongTag(string version) => !version.StartsWith("W/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Compares a version with the item's current one where the server cannot do it in the request (weak
    /// tags); fails with <see cref="StorageErrorKind.Conflict"/> or <see cref="StorageErrorKind.NotFound"/>.
    /// </summary>
    private async Task CheckVersionAsync(WebDavSession session, string handle, string expected, CancellationToken cancellationToken)
    {
        StorageItem current = await StatItemAsync(session, handle, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(new ItemId(handle));
        if (!string.Equals(current.Version, expected, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(new ItemId(handle), "its version no longer matches");
        }
    }

    /// <summary>Adds If-Match for a version: in the request when the tag is strong, by a check before it otherwise.</summary>
    private async Task ApplyIfVersionAsync(WebDavSession session, HttpRequestMessage request, string handle, string? ifVersion, CancellationToken cancellationToken)
    {
        if (ifVersion is null)
        {
            return;
        }

        if (IsStrongTag(ifVersion))
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifVersion);
        }
        else
        {
            await CheckVersionAsync(session, handle, ifVersion, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds the If header with the tokens of the locks this provider holds on the request's item and, for
    /// MOVE and COPY, on the destination. Returns the number of tokens added.
    /// </summary>
    private int ApplyLockTokens(WebDavSession session, HttpRequestMessage request, string handle, bool includeBelow, string? destinationHandle = null)
    {
        if (_locks.IsEmpty)
        {
            return 0;
        }

        StringComparison comparison = session.Profile.PathComparison;
        IReadOnlyList<HeldLock> source = _locks.Covering(handle, includeBelow, comparison);
        IReadOnlyList<HeldLock> destination = destinationHandle is null ? [] : _locks.Covering(destinationHandle, includeBelow: true, comparison);
        if (source.Count == 0 && destination.Count == 0)
        {
            return 0;
        }

        var builder = new StringBuilder();
        AppendTagged(builder, session.Url(handle), source);
        if (destinationHandle is not null)
        {
            AppendTagged(builder, session.Url(destinationHandle), destination);
        }

        request.Headers.TryAddWithoutValidation("If", builder.ToString());
        return source.Count + destination.Count;

        static void AppendTagged(StringBuilder builder, Uri url, IReadOnlyList<HeldLock> locks)
        {
            foreach (HeldLock heldLock in locks)
            {
                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append('<').Append(url.AbsoluteUri).Append("> (<").Append(heldLock.Token).Append(">)");
            }
        }
    }

    /// <summary>Whether a 412 was caused by lock tokens that the server no longer knows.</summary>
    private static bool IsLockTokenFailure(HttpResponseMessage response, int tokensSent) =>
        tokensSent > 0 && response.StatusCode == HttpStatusCode.PreconditionFailed;

    private void NoteLockTokensRejected(int count) => WebDavLog.LockTokensRejected(_logger, count);
}
