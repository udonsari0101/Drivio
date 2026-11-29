using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using FluentFTP;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

internal sealed partial class FtpStorageProvider
{
    private const int MaxPageSize = 1000;

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath relative = RelativePath(id);
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        return await WithConnectionAsync(
            "Reading an item",
            (lease, token) => StatAsync(lease, state, relative, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath parent = RelativePath(folder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (!StoragePath.IsValidSegment(name) || HasLineBreak(name))
        {
            return null;
        }

        ConnectedState state = RequireConnected();
        StoragePath child = parent.Child(name);
        return await WithConnectionAsync(
            "Looking up an item",
            async (lease, token) =>
            {
                StorageItem? item = await StatAsync(lease, state, child, token).ConfigureAwait(false);
                if (item is null || state.Features.CaseSensitive)
                {
                    return item;
                }

                // A server that ignores letter case finds the item under any spelling; the handle carries the
                // spelling the server lists, so that one item has one handle.
                List<FtpListItem>? entries = await TryListAsync(lease, state, ServerPath(state, parent), token).ConfigureAwait(false);
                FtpListItem? match = entries?.FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.Ordinal))
                    ?? entries?.FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
                return match is null ? item : await ToItemAsync(lease, state, parent, match, token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath relative = RelativePath(folder);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        if (options.ContinuationToken is not null)
        {
            throw new StorageException(StorageErrorKind.Conflict, "FTP listings cannot be resumed; list the folder from the start.") { ItemId = folder };
        }

        int pageSize = Math.Clamp(options.PageSize ?? MaxPageSize, 1, MaxPageSize);
        ConnectedState state = RequireConnected();
        List<StorageItem> items = await WithConnectionAsync(
            "Listing a folder",
            async (lease, token) =>
            {
                StoragePath path = ServerPath(state, relative);
                List<FtpListItem>? entries = await TryListAsync(lease, state, path, token).ConfigureAwait(false);
                if (entries is null)
                {
                    StorageItem? self = await StatAsync(lease, state, relative, token).ConfigureAwait(false);
                    throw self switch
                    {
                        null => StorageException.NotFound(folder),
                        { IsFolder: false } => StorageException.WrongItemType(folder, ItemKind.Folder),
                        _ => StorageException.AccessDenied("listing the folder", folder),
                    };
                }

                var result = new List<StorageItem>(entries.Count);
                foreach (FtpListItem entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (IsTemporaryName(entry.Name))
                    {
                        // An upload of this drive in progress (or a session waiting to be resumed): not a file yet.
                        continue;
                    }

                    StorageItem item = await ToItemAsync(lease, state, relative, entry, token).ConfigureAwait(false);
                    if (!options.FoldersOnly || item.IsFolder)
                    {
                        result.Add(item);
                    }
                }

                return result;
            },
            cancellationToken).ConfigureAwait(false);

        if (items.Count == 0)
        {
            yield return ItemPage.Empty;
            yield break;
        }

        for (int start = 0; start < items.Count; start += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(pageSize, items.Count - start);
            yield return new ItemPage(items.GetRange(start, count).AsReadOnly(), null);
        }
    }

    // ------------------------------------------------------------------ handles and paths

    /// <summary>The path below the drive's root that a handle names.</summary>
    /// <exception cref="ArgumentException">The handle is empty or was not issued by this provider.</exception>
    private static StoragePath RelativePath(ItemId id)
    {
        if (id.IsEmpty || id.Value[0] != '/')
        {
            throw new ArgumentException($"'{id}' is not a handle of the FTP provider.", nameof(id));
        }

        return StoragePath.Parse(id.Value);
    }

    /// <summary>The server path of a path below the drive's root.</summary>
    private static StoragePath ServerPath(ConnectedState state, StoragePath relative)
    {
        StoragePath root = state.Settings.RootPath;
        if (relative.IsRoot)
        {
            return root;
        }

        return root.IsRoot ? relative : StoragePath.FromNames(root.Segments.Concat(relative.Segments));
    }

    /// <summary>A path as the argument of a command; refuses what would end the command line early.</summary>
    private static string Command(StoragePath path)
    {
        if (HasLineBreak(path.Value))
        {
            throw StorageException.InvalidName(path.Name, "FTP cannot carry line breaks or NUL characters in names");
        }

        return path.Value;
    }

    private static bool HasLineBreak(string text) =>
        text.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0;

    /// <summary>
    /// Checks a name the provider is about to create: a single path segment, no characters FTP cannot carry,
    /// the server's naming rules, and representable in the drive's file-name encoding.
    /// </summary>
    private static void ValidateNewName(ConnectedState state, string name, ProviderInfo info)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!StoragePath.IsValidSegment(name))
        {
            throw StorageException.InvalidName(name);
        }

        if (HasLineBreak(name))
        {
            throw StorageException.InvalidName(name, "FTP cannot carry line breaks or NUL characters in names");
        }

        NameProblem problem = info.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        try
        {
            _ = state.Settings.Encoding.GetByteCount(name);
        }
        catch (EncoderFallbackException)
        {
            throw StorageException.InvalidName(name, "the drive's file-name encoding cannot represent it");
        }
    }

    private static StorageItem RootItem() => StorageItem.Folder(StoragePath.Root.ToItemId(), string.Empty);

    // ------------------------------------------------------------------ stat

    /// <summary>The current state of the item at a path below the root, or <c>null</c> when nothing is there.</summary>
    private async Task<StorageItem?> StatAsync(FtpLease lease, ConnectedState state, StoragePath relative, CancellationToken cancellationToken)
    {
        StoragePath path = ServerPath(state, relative);
        if (relative.IsRoot)
        {
            FtpReply cwd = await lease.Client.Execute("CWD " + Command(path), cancellationToken).ConfigureAwait(false);
            return cwd.Success ? RootItem() : null;
        }

        ItemId parentId = relative.Parent.ToItemId();
        if (state.Features.Mlst)
        {
            FtpReply reply = await lease.Client.Execute("MLST " + Command(path), cancellationToken).ConfigureAwait(false);
            if (!reply.Success)
            {
                return null;
            }

            if (ParseMlst(reply) is { } facts)
            {
                return await FromFactsAsync(lease, state, relative, facts, cancellationToken).ConfigureAwait(false);
            }
        }

        return await StatClassicAsync(lease, state, relative, path, parentId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stat without machine listings: <c>SIZE</c> and <c>MDTM</c> for files, <c>CWD</c> for folders.</summary>
    private async Task<StorageItem?> StatClassicAsync(FtpLease lease, ConnectedState state, StoragePath relative, StoragePath path, ItemId parentId, CancellationToken cancellationToken)
    {
        FtpServerFeatures features = state.Features;
        if (!features.Size && !features.Mdtm)
        {
            // Nothing answers for one item: find it in its folder's listing.
            List<FtpListItem>? entries = await TryListAsync(lease, state, path.Parent, cancellationToken).ConfigureAwait(false);
            FtpListItem? entry = entries?.FirstOrDefault(candidate => string.Equals(candidate.Name, relative.Name, StringComparison.Ordinal))
                ?? (features.CaseSensitive ? null : entries?.FirstOrDefault(candidate => string.Equals(candidate.Name, relative.Name, StringComparison.OrdinalIgnoreCase)));
            return entry is null ? null : await ToItemAsync(lease, state, relative.Parent, entry, cancellationToken).ConfigureAwait(false);
        }

        long? size = null;
        if (features.Size)
        {
            size = await SizeAsync(lease, path, cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset? modified = null;
        if (features.Mdtm && (size is not null || !features.Size))
        {
            modified = await ModifiedTimeAsync(lease, path, cancellationToken).ConfigureAwait(false);
        }

        if (size is not null || modified is not null)
        {
            return new StorageItem
            {
                Id = relative.ToItemId(),
                ParentId = parentId,
                Name = relative.Name,
                Kind = ItemKind.File,
                Size = size,
                ModifiedUtc = modified,
            };
        }

        FtpReply cwd = await lease.Client.Execute("CWD " + Command(path), cancellationToken).ConfigureAwait(false);
        return cwd.Success ? StorageItem.Folder(relative.ToItemId(), relative.Name, parentId) : null;
    }

    /// <summary>The size of a file by <c>SIZE</c>; <c>null</c> when the server refuses (missing, a folder).</summary>
    private static async Task<long?> SizeAsync(FtpLease lease, StoragePath path, CancellationToken cancellationToken)
    {
        FtpReply reply = await lease.Client.Execute("SIZE " + Command(path), cancellationToken).ConfigureAwait(false);
        return reply.Success && long.TryParse(reply.Message.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long size) ? size : null;
    }

    /// <summary>The exact modification time of a file by <c>MDTM</c>; <c>null</c> when the server refuses.</summary>
    private static async Task<DateTimeOffset?> ModifiedTimeAsync(FtpLease lease, StoragePath path, CancellationToken cancellationToken)
    {
        FtpReply reply = await lease.Client.Execute("MDTM " + Command(path), cancellationToken).ConfigureAwait(false);
        return reply.Success && FtpServerFeatures.TryParseTimeValue(reply.Message.Trim(), out DateTimeOffset value) ? value : null;
    }

    /// <summary>The facts of an <c>MLST</c> reply: the line that carries <c>fact=value;</c> pairs and the path.</summary>
    internal static Dictionary<string, string>? ParseMlst(FtpReply reply)
    {
        string text = (reply.InfoMessages ?? string.Empty) + "\n" + reply.Message;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("250", StringComparison.Ordinal))
            {
                continue;
            }

            line = line.TrimStart();
            int space = line.IndexOf(' ', StringComparison.Ordinal);
            string factText = space < 0 ? line : line[..space];
            if (!factText.Contains('=', StringComparison.Ordinal))
            {
                continue;
            }

            var facts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in factText.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0)
                {
                    facts[pair[..equals].Trim().ToLowerInvariant()] = pair[(equals + 1)..];
                }
            }

            if (facts.ContainsKey("type"))
            {
                return facts;
            }
        }

        return null;
    }

    private async Task<StorageItem?> FromFactsAsync(FtpLease lease, ConnectedState state, StoragePath relative, Dictionary<string, string> facts, CancellationToken cancellationToken)
    {
        string type = facts["type"].ToLowerInvariant();
        ItemId id = relative.ToItemId();
        ItemId parentId = relative.Parent.ToItemId();
        DateTimeOffset? modified = facts.TryGetValue("modify", out string? modify) && FtpServerFeatures.TryParseTimeValue(modify, out DateTimeOffset m) ? m : null;
        DateTimeOffset? created = facts.TryGetValue("create", out string? create) && FtpServerFeatures.TryParseTimeValue(create, out DateTimeOffset c) ? c : null;
        UnixFileInfo? unix = UnixFromFacts(facts);
        if (type is "dir" or "cdir" or "pdir")
        {
            return new StorageItem { Id = id, ParentId = parentId, Name = relative.Name, Kind = ItemKind.Folder, ModifiedUtc = modified, CreatedUtc = created, Unix = unix };
        }

        if (type == "file")
        {
            long? size = facts.TryGetValue("size", out string? sizeText) && long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out long s) ? s : null;
            return new StorageItem { Id = id, ParentId = parentId, Name = relative.Name, Kind = ItemKind.File, Size = size, ModifiedUtc = modified, CreatedUtc = created, Unix = unix };
        }

        if (type.StartsWith("os.unix=slink", StringComparison.Ordinal) || type.StartsWith("os.unix=symlink", StringComparison.Ordinal))
        {
            int colon = facts["type"].IndexOf(':', StringComparison.Ordinal);
            string? target = colon > 0 ? facts["type"][(colon + 1)..] : null;
            return await ResolveLinkAsync(lease, state, relative, target, modified, cancellationToken).ConfigureAwait(false);
        }

        return new StorageItem { Id = id, ParentId = parentId, Name = relative.Name, Kind = ItemKind.File, ModifiedUtc = modified, Flags = ItemFlags.Special, Unix = unix };
    }

    private static UnixFileInfo? UnixFromFacts(Dictionary<string, string> facts)
    {
        int? mode = facts.TryGetValue("unix.mode", out string? modeText) && TryParseOctal(modeText, out int parsed) ? parsed & 0xFFF : null;
        string? owner = facts.TryGetValue("unix.owner", out string? o) ? o : facts.TryGetValue("unix.ownername", out string? on) ? on : null;
        string? group = facts.TryGetValue("unix.group", out string? g) ? g : facts.TryGetValue("unix.groupname", out string? gn) ? gn : null;
        return mode is null && owner is null && group is null ? null : new UnixFileInfo { Permissions = mode, Owner = owner, Group = group };
    }

    private static bool TryParseOctal(string text, out int value)
    {
        value = 0;
        string trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 6)
        {
            return false;
        }

        foreach (char c in trimmed)
        {
            if (c is < '0' or > '7')
            {
                return false;
            }

            value = (value * 8) + (c - '0');
        }

        return true;
    }

    // ------------------------------------------------------------------ listing

    /// <summary>
    /// Lists a server folder after changing into it, so that the folder's name never appears as an argument
    /// a server could mistake for options or wildcards. Returns <c>null</c> when the folder cannot be entered
    /// (missing, a file, or not allowed); the caller decides which.
    /// </summary>
    private async Task<List<FtpListItem>?> TryListAsync(FtpLease lease, ConnectedState state, StoragePath path, CancellationToken cancellationToken)
    {
        await EnsureModeAsync(lease, state, compressed: false, cancellationToken).ConfigureAwait(false);
        FtpReply cwd = await lease.Client.Execute("CWD " + Command(path), cancellationToken).ConfigureAwait(false);
        if (!cwd.Success)
        {
            return null;
        }

        FtpServerFeatures features = state.Features;
        if (features.ListingMode == FtpListingMode.Machine)
        {
            // The machine listing is parsed here rather than by the client library, which drops the entries
            // of symbolic links ("type=OS.unix=slink") and devices.
            List<string> lines = await lease.Client.ExecuteDownloadText("MLSD", cancellationToken).ConfigureAwait(false);
            var entries = new List<FtpListItem>(lines.Count);
            foreach (string line in lines)
            {
                if (ParseMachineLine(line) is { } entry)
                {
                    entries.Add(entry);
                }
            }

            return Usable([.. entries]);
        }

        // Classic listings: "LIST -a" shows hidden files on Unix servers. Servers that take "-a" for a name
        // answer with an error or an empty list; then plain LIST decides, and the answer is kept.
        List<FtpListItem>? all = null;
        if (features.ListAllFiles != false)
        {
            try
            {
                all = Usable(await lease.Client.GetListing(string.Empty, FtpListOption.ForceList | FtpListOption.NoPath | FtpListOption.AllFiles, cancellationToken).ConfigureAwait(false));
            }
            catch (FluentFTP.Exceptions.FtpCommandException)
            {
                all = null;
            }

            if (all is { Count: > 0 })
            {
                features.LearnListAllFiles(true);
                await LearnListTimeOffsetAsync(lease, state, path, all, cancellationToken).ConfigureAwait(false);
                return all;
            }
        }

        List<FtpListItem> plain = Usable(await lease.Client.GetListing(string.Empty, FtpListOption.ForceList | FtpListOption.NoPath, cancellationToken).ConfigureAwait(false));
        if (plain.Count > 0 && features.ListAllFiles != true)
        {
            features.LearnListAllFiles(false);
            FtpLog.ListAllFilesUnsupported(_logger);
        }

        await LearnListTimeOffsetAsync(lease, state, path, plain, cancellationToken).ConfigureAwait(false);
        return plain;
    }

    private static List<FtpListItem> Usable(FtpListItem[] items)
    {
        var usable = new List<FtpListItem>(items.Length);
        foreach (FtpListItem item in items)
        {
            RestoreListedName(item);
            if (StoragePath.IsValidSegment(item.Name) && !HasLineBreak(item.Name))
            {
                usable.Add(item);
            }
        }

        return usable;
    }

    /// <summary>
    /// Parses one line of a machine listing (RFC 3659: <c>fact=value;...</c>, one space, the name). Returns
    /// <c>null</c> for the folder itself, its parent and lines that are not entries. Times are UTC.
    /// </summary>
    internal static FtpListItem? ParseMachineLine(string line)
    {
        string text = line.TrimEnd('\r', '\n');
        int space = text.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0 || space == text.Length - 1)
        {
            return null;
        }

        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in text[..space].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                facts[pair[..equals].Trim().ToLowerInvariant()] = pair[(equals + 1)..];
            }
        }

        if (!facts.TryGetValue("type", out string? type))
        {
            return null;
        }

        var item = new FtpListItem { Name = text[(space + 1)..], Input = text };
        string lower = type.ToLowerInvariant();
        switch (lower)
        {
            case "cdir" or "pdir":
                return null;
            case "dir":
                item.Type = FtpObjectType.Directory;
                break;
            case "file":
                item.Type = FtpObjectType.File;
                break;
            default:
                if (lower.StartsWith("os.unix=slink", StringComparison.Ordinal) || lower.StartsWith("os.unix=symlink", StringComparison.Ordinal))
                {
                    item.Type = FtpObjectType.Link;
                    int colon = type.IndexOf(':', StringComparison.Ordinal);
                    item.LinkTarget = colon > 0 ? type[(colon + 1)..] : null!;
                }
                else
                {
                    // Devices, pipes and sockets: shown as special files without content.
                    item.Type = FtpObjectType.File;
                    item.RawPermissions = lower.Contains("blk", StringComparison.Ordinal) ? "b" : lower.Contains("fifo", StringComparison.Ordinal) ? "p" : lower.Contains("sock", StringComparison.Ordinal) ? "s" : "c";
                }

                break;
        }

        item.Size = facts.TryGetValue("size", out string? size) && long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out long length) ? length : -1;
        item.Modified = facts.TryGetValue("modify", out string? modify) && FtpServerFeatures.TryParseTimeValue(modify, out DateTimeOffset modified) ? modified.UtcDateTime : DateTime.MinValue;
        item.Created = facts.TryGetValue("create", out string? create) && FtpServerFeatures.TryParseTimeValue(create, out DateTimeOffset created) ? created.UtcDateTime : DateTime.MinValue;
        if (facts.TryGetValue("unix.mode", out string? mode) && TryParseOctal(mode, out int bits))
        {
            item.Chmod = int.Parse(Convert.ToString(bits & 0xFFF, 8), NumberStyles.None, CultureInfo.InvariantCulture);
        }

        item.RawOwner = facts.TryGetValue("unix.owner", out string? owner) ? owner : facts.TryGetValue("unix.ownername", out string? ownerName) ? ownerName : null!;
        item.RawGroup = facts.TryGetValue("unix.group", out string? group) ? group : facts.TryGetValue("unix.groupname", out string? groupName) ? groupName : null!;
        return item;
    }

    [GeneratedRegex(
        @"^[\-dlcbpsD][rwxsStTl\-]{9}[+.@]?\s+\d+\s+\S+\s+(?:\S+\s+)?\d+\s+[A-Za-z]{3}\s+\d{1,2}\s+(?:\d{1,2}:\d{2}|\d{4}) (?<name>.+)$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex UnixListLine();

    /// <summary>
    /// Takes the name of a classic Unix listing line from the line itself: everything after the single space
    /// that follows the time column. Column parsers lose leading spaces and squeeze runs of spaces, which
    /// would turn " name" into "name" - a different file.
    /// </summary>
    internal static void RestoreListedName(FtpListItem item)
    {
        if (item.Input is not { Length: > 0 } line)
        {
            return;
        }

        Match match = UnixListLine().Match(line.TrimEnd('\r', '\n'));
        if (!match.Success)
        {
            return;
        }

        string name = match.Groups["name"].Value;
        if (line[0] == 'l')
        {
            // "name -> target": the target is reported as the server wrote it, not resolved by the parser.
            int arrow = name.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrow > 0)
            {
                item.LinkTarget = name[(arrow + 4)..];
                name = name[..arrow];
            }
        }

        if (name.Length > 0 && !string.Equals(name, item.Name, StringComparison.Ordinal) && string.Equals(name.Replace(" ", string.Empty, StringComparison.Ordinal), item.Name.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal))
        {
            item.Name = name;
        }
    }

    [GeneratedRegex(@"\b\d{1,2}:\d{2}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex ClockTime();

    [GeneratedRegex(@"^\.drivio-[0-9a-f]{32}\.(tmp|part)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex TemporaryNamePattern();

    /// <summary>Whether a name is one of the hidden names this provider uploads to before renaming (see <see cref="TemporaryName"/>).</summary>
    internal static bool IsTemporaryName(string name) => TemporaryNamePattern().IsMatch(name);

    /// <summary>
    /// Classic listings show the server's local time to the minute. The first listing with a file that
    /// shows a clock time is compared with that file's exact UTC time (<c>MDTM</c>); the difference, rounded
    /// to a quarter hour, is the server's time-zone offset and is applied to every classic listing.
    /// </summary>
    private async Task LearnListTimeOffsetAsync(FtpLease lease, ConnectedState state, StoragePath folder, List<FtpListItem> entries, CancellationToken cancellationToken)
    {
        FtpServerFeatures features = state.Features;
        if (features.ListTimeOffset is not null)
        {
            return;
        }

        if (!features.Mdtm)
        {
            features.LearnListTimeOffset(TimeSpan.Zero);
            return;
        }

        FtpListItem? sample = entries.FirstOrDefault(entry =>
            entry.Type == FtpObjectType.File && entry.Modified != DateTime.MinValue && entry.Input is { } raw && ClockTime().IsMatch(raw));
        if (sample is null)
        {
            return;
        }

        DateTimeOffset? exact = await ModifiedTimeAsync(lease, folder.Child(sample.Name), cancellationToken).ConfigureAwait(false);
        if (exact is null)
        {
            return;
        }

        TimeSpan offset = FtpServerFeatures.RoundToQuarterHour(DateTime.SpecifyKind(sample.Modified, DateTimeKind.Utc) - exact.Value.UtcDateTime);
        if (offset.Duration() > TimeSpan.FromHours(14))
        {
            offset = TimeSpan.Zero;
        }

        features.LearnListTimeOffset(offset);
        FtpLog.ListTimeOffsetLearned(_logger, offset);
    }

    /// <summary>Turns a listing entry into an item; symbolic links are resolved to what they point at.</summary>
    private async Task<StorageItem> ToItemAsync(FtpLease lease, ConnectedState state, StoragePath parent, FtpListItem entry, CancellationToken cancellationToken)
    {
        StoragePath relative = parent.Child(entry.Name);
        DateTimeOffset? modified = ListedTime(state, entry.Modified);
        if (entry.Type == FtpObjectType.Link)
        {
            return await ResolveLinkAsync(lease, state, relative, entry.LinkTarget, modified, cancellationToken).ConfigureAwait(false);
        }

        bool folder = entry.Type == FtpObjectType.Directory;
        ItemFlags flags = entry.RawPermissions is { Length: > 0 } permissions && permissions[0] is 'c' or 'b' or 'p' or 's' ? ItemFlags.Special : ItemFlags.None;
        return new StorageItem
        {
            Id = relative.ToItemId(),
            ParentId = parent.ToItemId(),
            Name = entry.Name,
            Kind = folder ? ItemKind.Folder : ItemKind.File,
            Size = folder || entry.Size < 0 ? null : entry.Size,
            ModifiedUtc = modified,
            CreatedUtc = entry.Created == DateTime.MinValue ? null : new DateTimeOffset(DateTime.SpecifyKind(entry.Created, DateTimeKind.Utc)),
            Flags = flags,
            Unix = UnixOf(entry),
        };
    }

    private static DateTimeOffset? ListedTime(ConnectedState state, DateTime listed)
    {
        if (listed == DateTime.MinValue)
        {
            return null;
        }

        if (state.Features.ListingMode == FtpListingMode.Machine || listed.Kind == DateTimeKind.Utc)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(listed, DateTimeKind.Utc));
        }

        DateTime utc = DateTime.SpecifyKind(listed, DateTimeKind.Utc);
        if (state.Features.ListTimeOffset is { } offset && utc.Ticks - offset.Ticks > 0)
        {
            utc -= offset;
        }

        return new DateTimeOffset(utc);
    }

    private static UnixFileInfo? UnixOf(FtpListItem entry)
    {
        int? permissions = entry.Chmod > 0 && TryParseOctal(entry.Chmod.ToString(CultureInfo.InvariantCulture), out int mode) ? mode & 0xFFF : null;
        string? owner = string.IsNullOrWhiteSpace(entry.RawOwner) ? null : entry.RawOwner;
        string? group = string.IsNullOrWhiteSpace(entry.RawGroup) ? null : entry.RawGroup;
        return permissions is null && owner is null && group is null ? null : new UnixFileInfo { Permissions = permissions, Owner = owner, Group = group };
    }

    /// <summary>
    /// Resolves a symbolic link through the server, which follows links for <c>SIZE</c> and <c>CWD</c>: a file
    /// when its size can be read, a folder when it can be entered, otherwise a broken link.
    /// </summary>
    private async Task<StorageItem> ResolveLinkAsync(FtpLease lease, ConnectedState state, StoragePath relative, string? target, DateTimeOffset? modified, CancellationToken cancellationToken)
    {
        StoragePath path = ServerPath(state, relative);
        var item = new StorageItem
        {
            Id = relative.ToItemId(),
            ParentId = relative.Parent.ToItemId(),
            Name = relative.Name,
            Kind = ItemKind.Link,
            LinkTarget = string.IsNullOrEmpty(target) ? null : target,
            ModifiedUtc = modified,
        };

        long? size = await SizeAsync(lease, path, cancellationToken).ConfigureAwait(false);
        if (size is not null)
        {
            return item with { Kind = ItemKind.File, Size = size };
        }

        FtpReply cwd = await lease.Client.Execute("CWD " + Command(path), cancellationToken).ConfigureAwait(false);
        if (cwd.Success)
        {
            return item with { Kind = ItemKind.Folder };
        }

        if (!state.Features.Size)
        {
            // Without SIZE a link to a file cannot be told from a broken one; offer it as a file.
            return item with { Kind = ItemKind.File };
        }

        FtpLog.BrokenLink(_logger, path.Value);
        return item with { Flags = ItemFlags.BrokenLink };
    }

    /// <summary>Switches a connection between stream and compressed transfer mode when needed.</summary>
    private static async Task<bool> EnsureModeAsync(FtpLease lease, ConnectedState state, bool compressed, CancellationToken cancellationToken)
    {
        bool wanted = compressed && state.Settings.ModeZ && state.Features.ModeZ;
        if (lease.Connection.Compressed == wanted)
        {
            return wanted;
        }

        FtpReply reply = await lease.Client.Execute(wanted ? "MODE Z" : "MODE S", cancellationToken).ConfigureAwait(false);
        if (reply.Success)
        {
            lease.Connection.Compressed = wanted;
            return wanted;
        }

        if (wanted)
        {
            return false;
        }

        throw FtpErrors.FromReply(reply, "Switching to stream mode");
    }

}
