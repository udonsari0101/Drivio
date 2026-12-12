using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Configuration;
using Drivio.Providers.WebDav.Http;
using Drivio.Providers.WebDav.Protocol;

namespace Drivio.Providers.WebDav;

internal sealed partial class WebDavStorageProvider
{
    /// <summary>How often a rejected sign-in is asked for again within one connect.</summary>
    private const int MaxCredentialPrompts = 3;

    /// <summary>Nextcloud keeps unfinished chunked uploads for a day.</summary>
    private static readonly TimeSpan NextcloudUploadLifetime = TimeSpan.FromHours(24);

    /// <summary>Nextcloud accepts at most 10,000 chunks per upload.</summary>
    internal const int NextcloudMaxChunks = 10_000;

    private static readonly IReadOnlyList<string> WindowsReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Enter(cancellationToken);
            WebDavConnectionSettings settings = _settings ??= WebDavConnectionSettings.Resolve(_context, _composition?.RootPath);
            _trust ??= new CertificateTrust(settings.PinnedThumbprint);
            await PrepareCredentialsAsync(settings, cancellationToken).ConfigureAwait(false);

            StorageException? unreachable = null;
            foreach (WebDavAddress address in settings.Addresses)
            {
                try
                {
                    WebDavSession session = await ConnectToAddressAsync(settings, address, cancellationToken).ConfigureAwait(false);
                    Install(settings, session);
                    return;
                }
                catch (StorageException exception) when (exception.Kind is StorageErrorKind.Offline or StorageErrorKind.Timeout)
                {
                    unreachable = exception;
                    WebDavLog.AddressUnreachable(_logger, address.Index, address.Display, exception.Kind.ToString());
                }
            }

            throw unreachable ?? StorageException.Offline("no address of the drive could be reached");
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private void Install(WebDavConnectionSettings settings, WebDavSession session)
    {
        WebDavServerProfile profile = session.Profile;
        WebDavSession? previous = Interlocked.Exchange(ref _session, session);
        previous?.Transport.Retire();
        Volatile.Write(ref _info, BuildInfo(settings, session));
        Volatile.Write(ref _connection, new WebDavConnectionView(
            session.Transport.Address.Index,
            session.Transport.Address.ServerUri,
            session.RootPath,
            settings.TlsProtocols,
            settings.Proxy,
            _credentials,
            _trust!));

        WebDavAddress address = session.Transport.Address;
        _context.Remember(FieldKeys.LastAddressIndex, address.Index.ToString(CultureInfo.InvariantCulture));
        _context.Remember(FieldKeys.ServerPlatform, profile.Description);
        _context.Remember(FieldKeys.ServerSupportsLocks, profile.SupportsLocks ? "true" : "false");
        WebDavLog.Connected(
            _logger,
            address.Display,
            address.Index,
            profile.Description,
            string.Join(",", profile.DavClasses.Order(StringComparer.Ordinal)),
            profile.SupportsLocks,
            profile.ChunkedUploads,
            profile.QuotaReported);
    }

    private ProviderInfo BuildInfo(WebDavConnectionSettings settings, WebDavSession session)
    {
        WebDavServerProfile profile = session.Profile;
        WebDavQuirks quirks = KnownQuirks;
        ProviderCapabilities capabilities = ProviderCapabilities.RealFolders;
        if ((quirks & WebDavQuirks.NoRange) == 0)
        {
            // A server known to ignore Range is still read correctly (by skipping), but not without the bytes before the offset.
            capabilities |= ProviderCapabilities.RangedRead;
        }

        if (profile.Writable)
        {
            capabilities |= ProviderCapabilities.Write | ProviderCapabilities.EmptyFiles
                | ProviderCapabilities.AtomicFileMove | ProviderCapabilities.AtomicFolderMove | ProviderCapabilities.MoveOverwrite
                | ProviderCapabilities.ServerSideCopy | ProviderCapabilities.ServerSideFolderCopy | ProviderCapabilities.RecursiveDelete
                | ProviderCapabilities.UploadUnknownLength | ProviderCapabilities.ConditionalWrite;

            // A Nextcloud delete may land in the server's trash bin, which this provider cannot bypass.
            if (!profile.IsNextcloud)
            {
                capabilities |= ProviderCapabilities.PermanentDelete;
            }

            capabilities |= profile.Times switch
            {
                TimeConvention.UnixLastModified => ProviderCapabilities.SetModifiedTime | ProviderCapabilities.ModifiedTimeOnUpload,
                TimeConvention.Win32Properties => ProviderCapabilities.SetModifiedTime | ProviderCapabilities.SetCreatedTime,
                _ => ProviderCapabilities.None,
            };

            if ((quirks & WebDavQuirks.TimesIgnored) != 0)
            {
                // The server stored the time properties but kept its own times on an earlier connection.
                capabilities &= ~(ProviderCapabilities.SetModifiedTime | ProviderCapabilities.SetCreatedTime);
            }

            if (profile.SupportsLocks)
            {
                capabilities |= ProviderCapabilities.Locking;
            }

            if (profile.ChunkedUploads)
            {
                capabilities |= ProviderCapabilities.UploadSessions | ProviderCapabilities.ResumableUpload
                    | ProviderCapabilities.PersistentUploadSession | ProviderCapabilities.ParallelParts;
            }
        }

        if (profile.CaseSensitive)
        {
            capabilities |= ProviderCapabilities.CaseSensitiveNames;
        }

        if (profile.QuotaReported)
        {
            capabilities |= ProviderCapabilities.SpaceInfo;
        }

        if (!settings.Anonymous)
        {
            capabilities |= ProviderCapabilities.AccountInfo;
        }

        if (profile.IsNextcloud)
        {
            // Nextcloud propagates entity tags to every folder above a change.
            capabilities |= ProviderCapabilities.FolderVersion | ProviderCapabilities.RecursiveFolderVersion;
        }

        ProviderLimits limits = ProviderLimits.Default with
        {
            MaxConcurrency = MaxConcurrency,
            MaxListPageSize = MaxListPageSize,
            TimestampResolution = TimeSpan.FromSeconds(1),
        };

        if ((capabilities & ProviderCapabilities.UploadSessions) != 0)
        {
            limits = limits with
            {
                MinPartSize = EngineLimits.MinChunkSizeBytes,
                MaxPartSize = EngineLimits.MaxChunkSizeBytes,
                PreferredPartSize = settings.ChunkSizeBytes,
                MaxParts = NextcloudMaxChunks,
                MaxParallelParts = settings.ChunkParallelism,
                UploadSessionLifetime = NextcloudUploadLifetime,
            };
        }

        NameRules names = profile.IsIis
            ? new NameRules
            {
                ForbiddenChars = "\\:*?\"<>|",
                ReservedNames = WindowsReservedNames,
                AllowsLeadingOrTrailingSpaceOrDot = false,
            }
            : profile.IsNextcloud
                ? new NameRules { MaxUtf8Bytes = 250, ForbiddenChars = "\\", ReservedNames = [".htaccess"] }
                : new NameRules { MaxUtf8Bytes = 255 };

        WebDavAddress address = session.Transport.Address;
        return new ProviderInfo
        {
            Family = _family,
            StorageKey = _context.StorageKey,
            Capabilities = capabilities & ~_withheld,
            Limits = limits,
            Names = names,
            ServerDescription = profile.Description,
            AddressIndex = address.Index,
            Address = address.Display,
        };
    }

    // ------------------------------------------------------------------------------------------ credentials

    private async Task PrepareCredentialsAsync(WebDavConnectionSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Anonymous)
        {
            _credentials.Set(null);
            return;
        }

        string? user = settings.UserName;
        string? password = _context.GetSecret(FieldKeys.Password);
        if (user is not null && password is not null)
        {
            NetworkCredential? current = _credentials.Current;
            if (current is null || !string.Equals(current.UserName, user, StringComparison.Ordinal) || !string.Equals(current.Password, password, StringComparison.Ordinal))
            {
                // A credential the user typed into a prompt for this provider stays in force over the stored one.
                if (current is null || !_credentialsFromPrompt)
                {
                    _credentials.Set(new NetworkCredential(user, password));
                }
            }

            return;
        }

        if (_credentials.Current is not null)
        {
            return;
        }

        if (_context.Prompt is null)
        {
            if (user is null)
            {
                throw StorageException.MissingSetting(FieldKeys.UserName);
            }

            throw new StorageException(StorageErrorKind.AuthenticationRequired, "No password is stored for this drive.")
            {
                SettingKey = FieldKeys.Password,
            };
        }

        await PromptCredentialsAsync(settings, user, attempt: 1, cancellationToken).ConfigureAwait(false);
    }

    private async Task PromptCredentialsAsync(WebDavConnectionSettings settings, string? user, int attempt, CancellationToken cancellationToken)
    {
        IUserPrompt prompt = _context.Prompt ?? throw StorageException.InteractionRequired("sign-in credentials");
        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.Credentials,
            Subject = settings.Addresses[0].Host,
            Attempt = attempt,
            AllowRemember = true,
            Fields =
            [
                new UserPromptField { Key = FieldKeys.UserName, LabelKey = ProviderStringKeys.Fields.UserName, InitialValue = user },
                new UserPromptField
                {
                    Key = FieldKeys.Password,
                    Kind = ProviderFieldKind.Password,
                    LabelKey = ProviderStringKeys.Fields.Password,
                    IsSecret = true,
                },
            ],
        };

        UserPromptResponse answer = await prompt.PromptAsync(request, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.AuthenticationCanceled();
        string newUser = answer.Get(FieldKeys.UserName) ?? user ?? throw StorageException.MissingSetting(FieldKeys.UserName);
        string newPassword = answer.Values.TryGetValue(FieldKeys.Password, out string? typed) ? typed : string.Empty;
        _credentials.Set(new NetworkCredential(newUser, newPassword));
        _credentialsFromPrompt = true;
        if (answer.Remember)
        {
            _context.Secrets.Set(FieldKeys.Password, newPassword);
            if (!string.Equals(newUser, settings.UserName, StringComparison.Ordinal))
            {
                _context.Remember(FieldKeys.UserName, newUser);
            }
        }
    }

    private async Task DecideCertificateAsync(CertificatePrompt refusal, CancellationToken cancellationToken)
    {
        WebDavLog.CertificateRejected(_logger, refusal.ServerName, refusal.Problems.ToString());
        IUserPrompt prompt = _context.Prompt ?? throw StorageException.InteractionRequired("a decision about the server certificate");
        TrustDecision decision = await prompt.ConfirmCertificateAsync(refusal, cancellationToken).ConfigureAwait(false);
        WebDavLog.CertificateDecision(_logger, refusal.ServerName, decision.ToString());
        switch (decision)
        {
            case TrustDecision.AcceptOnce:
                _trust!.Accept(refusal.Thumbprint);
                break;
            case TrustDecision.AcceptAndRemember:
                _trust!.Accept(refusal.Thumbprint);
                _context.Remember(FieldKeys.CertificateThumbprint, refusal.Thumbprint);
                break;
            default:
                throw StorageException.UntrustedServer($"the user rejected the certificate of {refusal.ServerName}");
        }
    }

    // ------------------------------------------------------------------------------------------ one address

    private async Task<WebDavSession> ConnectToAddressAsync(WebDavConnectionSettings settings, WebDavAddress address, CancellationToken cancellationToken)
    {
        bool platform = false;
        int credentialAttempt = 1;
        bool certificateDecided = false;
        NextcloudLayout layout = NextcloudLayout.Detect(settings.RootPath, settings.Brand);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CertificateTrust trust = _trust!;
            trust.ClearRefusal();
            WebDavTransport transport = WebDavTransport.Create(address, settings, _credentials, trust, platform, useCookies: !layout.IsNextcloud);
            try
            {
                (string rootPath, WebDavServerProfile profile) = await ProbeAsync(transport, settings, layout, cancellationToken).ConfigureAwait(false);
                return new WebDavSession(transport, rootPath, profile);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired && exception.ProviderCode == "401")
            {
                transport.Retire();
                if (!platform && transport.Authentication.PlatformSchemeRequested && _credentials.Current is not null)
                {
                    platform = true;
                    WebDavLog.PlatformAuthentication(_logger);
                    continue;
                }

                if (settings.Anonymous || _context.Prompt is null || credentialAttempt > MaxCredentialPrompts)
                {
                    throw;
                }

                credentialAttempt++;
                await PromptCredentialsAsync(settings, _credentials.Current?.UserName ?? settings.UserName, credentialAttempt, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.UntrustedServer && trust.LastRefusal is { Thumbprint.Length: > 0 } refusal && !certificateDecided)
            {
                transport.Retire();
                certificateDecided = true;
                await DecideCertificateAsync(refusal, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                transport.Retire();
                throw;
            }
        }
    }

    /// <summary>
    /// Finds out where the drive's root is and what the server can do: OPTIONS for the DAV classes and the
    /// allowed methods, PROPFIND of the root for its existence, quota, lock and time properties, and for
    /// Nextcloud the user id, product and chunked-upload endpoint.
    /// </summary>
    private async Task<(string RootPath, WebDavServerProfile Profile)> ProbeAsync(
        WebDavTransport transport,
        WebDavConnectionSettings settings,
        NextcloudLayout layout,
        CancellationToken cancellationToken)
    {
        string rootPath = layout.RootPath;
        string? userId = layout.UserId;
        string? displayName = null;
        if (layout.IsNextcloud && userId is null)
        {
            (userId, displayName) = await FindNextcloudUserAsync(transport, layout.DavRootPath!, cancellationToken).ConfigureAwait(false);
            userId ??= _credentials.Current?.UserName
                ?? throw StorageException.InvalidConfiguration(FieldKeys.UserName, "a Nextcloud drive needs an account");
        }

        if (layout.Kind == NextcloudLayoutKind.DavRoot)
        {
            rootPath = layout.DavRootPath + "files/" + userId + "/";
        }

        Uri rootUrl = ServerUrl(transport, rootPath);

        // OPTIONS: compliance classes and allowed methods. Some servers refuse it; PROPFIND decides then.
        IReadOnlySet<string> classes;
        ICollection<string>? allow;
        string? serverHeader;
        using (HttpRequestMessage request = NewRequest(HttpMethod.Options, rootUrl))
        using (HttpResponseMessage response = await ExchangeAsync(transport, request, cancellationToken, connecting: true).ConfigureAwait(false))
        {
            int status = (int)response.StatusCode;
            if (status is 401 or 407)
            {
                throw await FailureAsync(response, request, DavOperation.Connect, null, cancellationToken).ConfigureAwait(false);
            }

            serverHeader = response.Headers.Server.Count > 0 ? response.Headers.Server.ToString() : null;
            classes = response.IsSuccessStatusCode && response.Headers.TryGetValues("DAV", out IEnumerable<string>? values)
                ? values.SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            allow = response.IsSuccessStatusCode && response.Content.Headers.Allow.Count > 0 ? response.Content.Headers.Allow.ToList() : null;
        }

        bool locks = classes.Contains("2");
        var properties = new List<XName>
        {
            DavNames.ResourceType,
            DavNames.GetLastModified,
            DavNames.GetETag,
            DavNames.QuotaAvailableBytes,
            DavNames.QuotaUsedBytes,
            DavNames.Win32LastModifiedTime,
        };
        if (locks)
        {
            properties.Add(DavNames.SupportedLock);
        }

        if (layout.IsNextcloud)
        {
            properties.Add(DavNames.OcPermissions);
        }

        DavResponse root = await ProbeRootAsync(transport, rootUrl, rootPath, properties, cancellationToken).ConfigureAwait(false);
        if (!root.IsCollection)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Path, "the remote path names a file, not a folder");
        }

        long? available = DavProperties.ParseLong(root.GetText(DavNames.QuotaAvailableBytes));
        long? used = DavProperties.ParseLong(root.GetText(DavNames.QuotaUsedBytes));
        bool quota = available is >= 0 || used is >= 0;
        bool win32 = root.PropertyStatus.TryGetValue(DavNames.Win32LastModifiedTime, out int win32Status) && win32Status is >= 200 and < 300;
        (bool _, bool sharedLocks) = locks ? DavProperties.ParseSupportedLock(root.Get(DavNames.SupportedLock)) : (false, false);

        bool writable = allow is null || allow.Any(method => method.Trim().ToUpperInvariant() is "PUT" or "DELETE" or "MKCOL" or "MOVE" or "PROPPATCH");
        if (layout.IsNextcloud && root.GetText(DavNames.OcPermissions) is { } rootPermissions)
        {
            writable &= rootPermissions.IndexOfAny(['C', 'K', 'W']) >= 0;
        }

        string description = serverHeader ?? "WebDAV server";
        bool chunking = false;
        if (layout.IsNextcloud)
        {
            description = await FindNextcloudProductAsync(transport, layout.Prefix, cancellationToken).ConfigureAwait(false) ?? description;
            if (settings.ChunkedUpload && writable)
            {
                chunking = await HasUploadsCollectionAsync(transport, layout.DavRootPath + "uploads/" + userId + "/", cancellationToken).ConfigureAwait(false);
            }
        }

        bool iis = serverHeader?.Contains("Microsoft-IIS", StringComparison.OrdinalIgnoreCase) == true;
        string? brand = settings.Brand;
        TimeConvention times = layout.IsNextcloud
            ? TimeConvention.UnixLastModified
            : brand is "iptime" or "asustor"
                ? TimeConvention.None
                : iis || win32 || brand is "synology" or "qnap" or "wd"
                    ? TimeConvention.Win32Properties
                    : TimeConvention.None;

        var profile = new WebDavServerProfile
        {
            Description = description,
            DavClasses = classes.Count == 0 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "1" } : classes,
            IsIis = iis,
            IsNextcloud = layout.IsNextcloud,
            NextcloudUserId = userId,
            DavRootPath = layout.DavRootPath,
            ChunkedUploads = chunking,
            Pagination = layout.IsNextcloud,
            CaseSensitive = !iis,
            SupportsLocks = locks,
            SharedLocks = sharedLocks,
            QuotaReported = quota,
            Times = times,
            Writable = writable,
            AccountDisplayName = displayName,
        };
        return (rootPath, profile);
    }

    private async Task<DavResponse> ProbeRootAsync(WebDavTransport transport, Uri rootUrl, string rootPath, IEnumerable<XName> properties, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = NewRequest(Propfind, rootUrl);
        request.Headers.TryAddWithoutValidation("Depth", "0");
        request.Content = XmlBody(DavXml.Propfind(properties));
        using HttpResponseMessage response = await ExchangeAsync(transport, request, cancellationToken, connecting: true).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        switch (status)
        {
            case 207:
                break;
            case 404 or 410 or 409:
                throw new StorageException(StorageErrorKind.NotFound, "The configured remote path does not exist on the server.")
                {
                    SettingKey = FieldKeys.Path,
                    ProviderCode = status.ToString(CultureInfo.InvariantCulture),
                };
            case 301 or 302 or 303 or 307 or 308:
                throw RedirectFailure(response, rootUrl);
            case >= 200 and < 300 or 405 or 501:
                throw new StorageException(StorageErrorKind.NotSupported, $"The server does not speak WebDAV at this address (PROPFIND answered {status}).")
                {
                    ProviderCode = status.ToString(CultureInfo.InvariantCulture),
                };
            default:
                throw await FailureAsync(response, request, DavOperation.Connect, null, cancellationToken).ConfigureAwait(false);
        }

        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var reader = new MultiStatusReader(stream);
            DavResponse? first = null;
            while (await ReadResponseAsync(reader).ConfigureAwait(false) is { } element)
            {
                DavResponse parsed = ParseResponse(element, rootPath);
                first ??= parsed;
                if (string.Equals(parsed.Path, HrefDecoder.TrimTrailingSlash(rootPath), StringComparison.OrdinalIgnoreCase))
                {
                    return parsed;
                }
            }

            return first ?? throw new StorageException(StorageErrorKind.NotSupported, "The server answered PROPFIND without any resource.");
        }
    }

    private static StorageException RedirectFailure(HttpResponseMessage response, Uri requested)
    {
        Uri? location = response.Headers.Location;
        if (location is not null && !location.IsAbsoluteUri)
        {
            location = new Uri(requested, location);
        }

        string key = location is null
            ? FieldKeys.Path
            : !string.Equals(location.Scheme, requested.Scheme, StringComparison.OrdinalIgnoreCase)
                ? FieldKeys.Secure
                : !string.Equals(location.Host, requested.Host, StringComparison.OrdinalIgnoreCase) || location.Port != requested.Port
                    ? FieldKeys.Host
                    : FieldKeys.Path;
        return new StorageException(StorageErrorKind.InvalidConfiguration, "The server redirects the remote path elsewhere; the drive's address needs to be corrected.")
        {
            SettingKey = key,
            ProviderCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
            ProviderMessage = location is null ? null : location.GetLeftPart(UriPartial.Path),
        };
    }

    private async Task<(string? UserId, string? DisplayName)> FindNextcloudUserAsync(WebDavTransport transport, string davRootPath, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = NewRequest(Propfind, ServerUrl(transport, davRootPath));
        request.Headers.TryAddWithoutValidation("Depth", "0");
        request.Content = XmlBody(DavXml.Propfind([DavNames.CurrentUserPrincipal]));
        using HttpResponseMessage response = await ExchangeAsync(transport, request, cancellationToken, connecting: true).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is 401 or 407)
        {
            throw await FailureAsync(response, request, DavOperation.Connect, null, cancellationToken).ConfigureAwait(false);
        }

        if (status != 207)
        {
            WebDavLog.ConnectStepFailed(_logger, "current-user-principal", status.ToString(CultureInfo.InvariantCulture));
            return (null, null);
        }

        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var reader = new MultiStatusReader(stream);
            while (await ReadResponseAsync(reader).ConfigureAwait(false) is { } element)
            {
                DavResponse parsed = ParseResponse(element, davRootPath);
                string? href = parsed.Get(DavNames.CurrentUserPrincipal)?.Element(DavNames.Href)?.Value;
                if (!string.IsNullOrWhiteSpace(href))
                {
                    string principal = HrefDecoder.TrimTrailingSlash(_hrefs.Decode(href, davRootPath, out _));
                    string user = HrefDecoder.LastSegment(principal);
                    return (user.Length == 0 ? null : user, null);
                }
            }
        }

        return (null, null);
    }

    private async Task<string?> FindNextcloudProductAsync(WebDavTransport transport, string prefix, CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage request = NewRequest(HttpMethod.Get, ServerUrl(transport, prefix + "/status.php"));
            using HttpResponseMessage response = await ExchangeAsync(transport, request, cancellationToken, connecting: true).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            string? product = root.TryGetProperty("productname", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
            string? version = root.TryGetProperty("versionstring", out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return product is null ? null : version is null ? product : product + " " + version;
        }
        catch (StorageException exception) when (exception.Kind is not (StorageErrorKind.Offline or StorageErrorKind.AuthenticationRequired
            or StorageErrorKind.InteractionRequired or StorageErrorKind.UntrustedServer))
        {
            WebDavLog.ConnectStepFailed(_logger, "status", exception.Kind.ToString());
            return null;
        }
        catch (JsonException exception)
        {
            WebDavLog.ConnectStepFailed(_logger, "status", exception.Message);
            return null;
        }
    }

    private async Task<bool> HasUploadsCollectionAsync(WebDavTransport transport, string uploadsPath, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = NewRequest(Propfind, ServerUrl(transport, uploadsPath));
        request.Headers.TryAddWithoutValidation("Depth", "0");
        request.Content = XmlBody(DavXml.Propfind([DavNames.ResourceType]));
        using HttpResponseMessage response = await ExchangeAsync(transport, request, cancellationToken, connecting: true).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is 401 or 407)
        {
            throw await FailureAsync(response, request, DavOperation.Connect, null, cancellationToken).ConfigureAwait(false);
        }

        if (status != 207)
        {
            WebDavLog.ConnectStepFailed(_logger, "uploads", status.ToString(CultureInfo.InvariantCulture));
        }

        return status == 207;
    }

    private static Uri ServerUrl(WebDavTransport transport, string absolutePath) =>
        new(transport.Address.ServerUri.AbsoluteUri.TrimEnd('/') + DavPath.Encode(absolutePath), UriKind.Absolute);

    // ------------------------------------------------------------------------------------------ Nextcloud layout

    internal enum NextcloudLayoutKind
    {
        None,

        /// <summary><c>/remote.php/dav</c>: the files root is <c>/remote.php/dav/files/&lt;user id&gt;</c>.</summary>
        DavRoot,

        /// <summary><c>/remote.php/dav/files/&lt;user&gt;[/sub]</c>: already a files path.</summary>
        FilesPath,

        /// <summary><c>/remote.php/webdav[/sub]</c>: the legacy files endpoint.</summary>
        LegacyWebDav,
    }

    /// <summary>Where a Nextcloud / ownCloud drive's files and DAV root are, from the configured path.</summary>
    internal sealed record NextcloudLayout(NextcloudLayoutKind Kind, string RootPath, string Prefix, string? DavRootPath, string? UserId)
    {
        public bool IsNextcloud => Kind != NextcloudLayoutKind.None;

        public static NextcloudLayout Detect(string rootPath, string? brand)
        {
            string path = rootPath;
            if (path == "/" && brand is "nextcloud")
            {
                path = "/remote.php/dav/";
            }
            else if (path == "/" && brand is "owncloud")
            {
                path = "/remote.php/webdav/";
            }

            int index = path.IndexOf("/remote.php/", StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return new NextcloudLayout(NextcloudLayoutKind.None, rootPath, string.Empty, null, null);
            }

            string prefix = path[..index];
            string davRoot = prefix + "/remote.php/dav/";
            string rest = path[(index + "/remote.php/".Length)..].Trim('/');
            string[] segments = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 1 && segments[0].Equals("dav", StringComparison.OrdinalIgnoreCase))
            {
                return new NextcloudLayout(NextcloudLayoutKind.DavRoot, path, prefix, davRoot, null);
            }

            if (segments.Length >= 3 && segments[0].Equals("dav", StringComparison.OrdinalIgnoreCase) && segments[1].Equals("files", StringComparison.OrdinalIgnoreCase))
            {
                return new NextcloudLayout(NextcloudLayoutKind.FilesPath, path, prefix, davRoot, segments[2]);
            }

            if (segments.Length >= 1 && segments[0].Equals("webdav", StringComparison.OrdinalIgnoreCase))
            {
                return new NextcloudLayout(NextcloudLayoutKind.LegacyWebDav, path, prefix, davRoot, null);
            }

            return new NextcloudLayout(NextcloudLayoutKind.None, rootPath, string.Empty, null, null);
        }
    }
}
