using System.Diagnostics;
using System.Text.Json;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Cli;

internal static class DriveManagement
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static bool Offline(ManagementArguments cmd)
    {
        if (cmd.Verb == "help") Console.WriteLine(ManagementArguments.Help(cmd.HelpTopic));
        else if (cmd.Verb == "version") Console.WriteLine(typeof(DriveManagement).Assembly.GetName().Version?.ToString(3));
        else if (cmd.Verb == "providers")
        {
            if (cmd.Targets.Count == 0)
            {
                var rows = StorageCatalog.All.Where(d => d.IsImplementable).Select(d => new { d.Key, d.DisplayName, d.Category });
                if (cmd.Json) Print(rows); else foreach (var row in rows) Console.WriteLine($"{row.Key,-24} {row.DisplayName}");
            }
            else
            {
                var fields = Descriptor(cmd.Targets[0]).Fields.Where(f => f.IsPersisted && (!f.IsReadOnly || f.Key == FieldKeys.HostKey))
                    .Select(f => new { f.Key, kind = f.Kind.ToString(), secret = f.IsSecret, choices = f.Choices.Select(c => c.Value) });
                if (cmd.Json) Print(fields); else foreach (var f in fields) Console.WriteLine($"{f.Key,-24} {(f.secret ? "--secret-stdin" : "--field")}  {f.kind}  {string.Join(", ", f.choices)}");
            }
        }
        else return false;
        return true;
    }

    internal static async Task<int> ExecuteAsync(ManagementArguments cmd, IDrivioEngine engine, CancellationToken ct)
    {
        if (cmd.Verb == "status")
        {
            var s = await engine.Lifetime.GetStatusAsync(ct);
            Display(cmd.Json, new { version = engine.Lifetime.Info?.ProductVersion, driver = s.Facts.Driver.ToString(), driverVersion = s.Facts.DriverVersion?.ToString(), state = s.State.ToString(), connectivity = s.Connectivity.ToString(), s.DriveCount, s.ConnectedDriveCount, s.ConnectedClients, s.IsSaving });
            return 0;
        }
        if (cmd.Verb == "set") return await SettingsAsync(cmd, engine, ct);
        if (cmd.Verb == "add")
        {
            var descriptor = Descriptor(cmd.Targets[0]);
            var settings = await engine.Settings.GetAsync(ct);
            var definition = DriveDefinition.CreateNew(descriptor, cmd.Value("label") ?? descriptor.DisplayName, DateTimeOffset.UtcNow, settings: settings);
            var drive = DriveChanges.Apply(cmd, definition, descriptor);
            var secrets = await DriveChanges.ReadSecretsAsync(cmd, descriptor, ct);
            // Save first so a cancelled browser session can be retried by ID.
            var added = await engine.Drives.AddAsync(drive, secrets, null, ct);
            if (!added.Succeeded) return Result(cmd, added);
            if (cmd.Flag("authorize", descriptor.Auth.HasFlag(ProviderAuthStyles.Browser) && cmd.Flag("mount-now", true)))
            {
                int auth = await AuthorizeAsync(cmd, engine, added.Drive!.Definition, ct);
                if (auth != 0) return auth;
            }
            return Result(cmd, cmd.Flag("mount-now", true) ? await MountAsync(cmd, engine, drive.Id, ct) : added);
        }

        var drives = await engine.Drives.GetDrivesAsync(ct);
        if (cmd.Verb == "list")
        {
            IEnumerable<DriveSnapshot> rows = drives;
            if (cmd.Flag("mounted")) rows = rows.Where(IsMounted);
            if (cmd.Value("storage") is { } storage) rows = rows.Where(d => string.Equals(d.Definition.StorageKey, storage, StringComparison.OrdinalIgnoreCase));
            var listSettings = (await engine.Settings.GetAsync(ct)).DriveList;
            rows = Sort(rows, cmd.Value("sort") ?? listSettings.CliSort, cmd.Flag("desc", listSettings.CliDescending));
            if (cmd.Json) Print(new { ok = true, drives = rows.Select(d => cmd.Flag("long") ? Detail(d) : Row(d)) });
            else foreach (var d in rows)
            {
                Console.WriteLine($"{d.Definition.Id}  {Mount(d),-12}  {d.Status.State,-18}  {d.Definition.Name} ({d.Definition.StorageKey})");
                if (cmd.Flag("long")) Display(false, Detail(d));
            }
            return 0;
        }

        var targets = cmd.Flag("all") ? drives.Where(d => cmd.Verb == "mount" ? !IsMounted(d) : IsMounted(d)).ToArray()
            : cmd.Targets.Select(t => Resolve(drives, t)).DistinctBy(d => d.Definition.Id).ToArray();
        if (cmd.Verb == "show") { Display(cmd.Json, Detail(targets[0])); return 0; }
        if (cmd.Verb == "remove" && !cmd.Flag("yes"))
        {
            if (Console.IsInputRedirected || cmd.Json) throw new ArgumentException("Use --yes to confirm removal in a script.");
            Console.Error.Write("Remove the drive definitions for " + string.Join(", ", targets.Select(d => d.Definition.Name)) + "? [y/N] ");
            if (!string.Equals(await Console.In.ReadLineAsync(ct), "y", StringComparison.OrdinalIgnoreCase)) return ExitCodes.CommandFailed;
        }
        if (cmd.Verb == "authorize") return await AuthorizeAsync(cmd, engine, targets[0].Definition, ct);
        int code = 0;
        var outcomes = new List<object>();
        foreach (var target in targets)
        {
            var d = target.Definition;
            DriveOperationResult result;
            switch (cmd.Verb)
            {
                case "edit":
                    var descriptor = Descriptor(d.StorageKey);
                    var updated = DriveChanges.Apply(cmd, d, descriptor);
                    result = await engine.Drives.UpdateAsync(updated, await DriveChanges.ReadSecretsAsync(cmd, descriptor, ct),
                        new DriveUpdateOptions { ExpectedModifiedUtc = d.ModifiedUtc }, ct);
                    break;
                case "mount": result = await MountAsync(cmd, engine, d.Id, ct); break;
                case "unmount": result = await engine.Drives.DisconnectAsync(d.Id, new DriveDisconnectOptions { Origin = DriveCommandOrigin.CommandLine }, ct); break;
                case "remove": result = await engine.Drives.RemoveAsync(d.Id, new DriveRemoveOptions { DisconnectFirst = true }, ct); break;
                default: throw new ArgumentException("Unknown command.");
            }
            if (targets.Length == 1) return Result(cmd, result);
            outcomes.Add(Output(result));
            if (!result.Succeeded) code = ExitCodes.CommandFailed;
            if (!cmd.Json) Result(cmd, result);
        }
        if (cmd.Json) Print(new { ok = code == 0, results = outcomes });
        return code;
    }

    internal static IEnumerable<DriveSnapshot> Sort(IEnumerable<DriveSnapshot> rows, string? sort, bool descending)
    {
        rows = sort switch
        {
            null => rows,
            "label" => rows.OrderBy(d => d.Definition.Name, StringComparer.OrdinalIgnoreCase),
            "path" => rows.OrderBy(Mount, StringComparer.OrdinalIgnoreCase),
            "storage" => rows.OrderBy(d => d.Definition.StorageKey, StringComparer.Ordinal),
            "state" => rows.OrderBy(d => d.Status.State.ToString(), StringComparer.Ordinal),
            "time" => rows.OrderBy(d => d.Definition.CreatedUtc),
            _ => throw new ArgumentException("Unknown list sort key."),
        };
        return descending ? rows.Reverse() : rows;
    }

    private static async Task<DriveOperationResult> MountAsync(ManagementArguments cmd, IDrivioEngine engine, Guid id, CancellationToken ct)
    {
        bool interactive = cmd.Flag("interactive");
        await using var handler = interactive ? await engine.Interactions.RegisterHandlerAsync(new CliBrowser(id), ct) : null;
        return await engine.Drives.ConnectAsync(id, new DriveConnectOptions
        {
            Interactive = interactive, OpenFileManager = false, Origin = DriveCommandOrigin.CommandLine,
        }, ct);
    }
    private static bool IsMounted(DriveSnapshot d) => d.Status.Mount is not null || DriveStateMachine.IsMounted(d.Status.State);
    private static string Mount(DriveSnapshot d) => d.Status.Mount?.DisplayText ?? d.Definition.Mount.GetMountPointText();
    private static object Row(DriveSnapshot d) => new { d.Definition.Id, d.Definition.Name, storage = d.Definition.StorageKey, mount = Mount(d),
        state = d.Status.State.ToString(), error = d.Status.Error?.Kind.ToString() };
    private static object Detail(DriveSnapshot d)
    {
        var drive = d.Definition;
        var descriptor = StorageCatalog.Find(drive.StorageKey);
        return new { drive.Id, drive.Name, storage = drive.StorageKey, state = d.Status.State.ToString(), drive.Mount, drive.Behavior,
            drive.Advanced.Bandwidth, drive.Advanced.KeepModifiedTime, drive.Advanced.CapacityGigabytes, drive.Network.ProxyMode,
            drive.CreatedUtc, drive.ModifiedUtc, fields = drive.Settings.Where(p => descriptor?.GetField(p.Key) is { IsSecret: false, IsPersisted: true, IsReadOnly: false })
                .ToDictionary(p => p.Key, p => p.Value) };
    }
    private static ProviderDescriptor Descriptor(string key) => StorageCatalog.Find(key) is { IsImplementable: true } d ? d : throw new ArgumentException("Unknown storage. Run providers.");
    private static DriveSnapshot Resolve(IEnumerable<DriveSnapshot> drives, string target)
    {
        var reference = DriveReference.Parse(target) ?? throw new ArgumentException("Empty drive reference.");
        var matches = drives.Where(d => reference.Id is { } id ? d.Definition.Id == id :
            string.Equals(d.Definition.Name, reference.Text, StringComparison.OrdinalIgnoreCase) ||
            reference.Letter is { } letter && (d.Status.Mount?.Letter == letter || d.Definition.Mount.Letter == letter)).ToList();
        return matches.Count switch { 1 => matches[0], 0 => throw new ArgumentException("Drive not found: " + target),
            _ => throw new ArgumentException("Ambiguous drive reference. Use the drive ID.") };
    }
    private static object Output(DriveOperationResult result) => new { ok = result.Succeeded, id = result.DriveId,
        drive = result.Drive is { } drive ? Row(drive) : null, code = result.Error?.Kind.ToString(), message = result.Error?.Message,
        fields = result.Validation?.Errors.Select(e => e.Key) };
    private static int Result(ManagementArguments cmd, DriveOperationResult result)
    {
        if (cmd.Json || !result.Succeeded) Print(Output(result));
        else Console.WriteLine($"{cmd.Verb}: {result.Drive?.Definition.Name ?? result.DriveId.ToString()} ({result.Drive?.Status.State.ToString() ?? "removed"})");
        return result.Succeeded ? 0 : ExitCodes.CommandFailed;
    }
    private static void Display<T>(bool json, T value)
    {
        if (json) { Print(value); return; }
        WriteProperties(JsonSerializer.SerializeToElement(value, Json), "");
    }

    private static void WriteProperties(JsonElement element, string prefix)
    {
        foreach (var p in element.EnumerateObject())
        {
            string name = prefix + p.Name;
            if (p.Value.ValueKind == JsonValueKind.Object) WriteProperties(p.Value, name + ".");
            else if (p.Value.ValueKind != JsonValueKind.Null) Console.WriteLine($"{name,-30} {p.Value}");
        }
    }

    private static void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));

    private static async Task<int> AuthorizeAsync(ManagementArguments cmd, IDrivioEngine engine, DriveDefinition d, CancellationToken ct)
    {
        await using var handler = await engine.Interactions.RegisterHandlerAsync(new CliBrowser(d.Id), ct);
        var auth = await engine.Drives.AuthorizeAsync(new DriveDraft { Definition = d }, ct);
        if (auth.Error is { } error)
        {
            Print(new { ok = false, id = d.Id, code = error.Kind.ToString(), message = error.Message });
            return ExitCodes.CommandFailed;
        }
        if (auth.Definition is { } authorized)
        {
            var updated = await engine.Drives.UpdateAsync(authorized, null, null, ct);
            if (!updated.Succeeded) return Result(cmd, updated);
        }
        if (cmd.Verb == "authorize") Print(new { ok = true, id = d.Id });
        return 0;
    }

    private static int ParseMode(string? text, int fallback)
    {
        if (text is null) return fallback;
        if (text.Length == 4 && text[0] == '0') text = text[1..];
        if (text.Length != 3 || text.Any(c => c is < '0' or > '7')) throw new ArgumentException("Use three octal permission digits, for example 0640.");
        return Convert.ToInt32(text, 8);
    }

    private static async Task<int> SettingsAsync(ManagementArguments cmd, IDrivioEngine engine, CancellationToken ct)
    {
        string? proxyPassword = null;
        if (cmd.Flag("proxy-password-stdin"))
        {
            if (!Console.IsInputRedirected) throw new ArgumentException("--proxy-password-stdin requires redirected input.");
            proxyPassword = await Console.In.ReadLineAsync(ct) ?? throw new ArgumentException("Missing proxy password on standard input.");
        }
        AppSettings settings = await engine.Settings.GetAsync(ct);
        SettingsSections changed = SettingsSections.None;
        if (cmd.Has("sort") || cmd.Has("desc"))
        {
            string? sort = cmd.Value("sort") ?? settings.DriveList.CliSort;
            _ = Sort([], sort, false);
            settings = settings with { DriveList = settings.DriveList with { CliSort = sort, CliDescending = cmd.Flag("desc", settings.DriveList.CliDescending) } };
            changed |= SettingsSections.DriveList;
        }
        if (cmd.Has("file-mode") || cmd.Has("directory-mode"))
        {
            if (OperatingSystem.IsWindows()) throw new ArgumentException("File and directory modes apply to Linux and macOS mounts.");
            settings = settings with { General = settings.General with
            {
                PosixFileMode = ParseMode(cmd.Value("file-mode"), settings.General.PosixFileMode),
                PosixDirectoryMode = ParseMode(cmd.Value("directory-mode"), settings.General.PosixDirectoryMode),
            } };
            changed |= SettingsSections.General;
        }
        if (cmd.Has("open-file-manager"))
        {
            settings = settings with { General = settings.General with { OpenFileManagerOnConnect = cmd.Flag("open-file-manager") } };
            changed |= SettingsSections.General;
        }
        if (cmd.Has("cache-directory") || cmd.Has("cache-retention-read") || cmd.Has("cache-retention-write"))
        {
            var cache = settings.Cache;
            settings = settings with { Cache = cache with { Folder = cmd.Value("cache-directory") ?? cache.Folder,
                ReadLifetimeSeconds = cmd.Number("cache-retention-read", cache.ReadLifetimeSeconds),
                WriteLifetimeSeconds = cmd.Number("cache-retention-write", cache.WriteLifetimeSeconds) } };
            changed |= SettingsSections.Cache;
        }
        if (cmd.Value("proxy") is { } proxy)
        {
            settings = settings with { Proxy = settings.Proxy with { Server = DriveChanges.ParseProxy(proxy) } };
            changed |= SettingsSections.Proxy;
        }
        if (changed != SettingsSections.None)
        {
            var result = await engine.Settings.UpdateSectionsAsync(settings, changed, ct);
            if (!result.Succeeded) { Print(new { ok = false, code = result.Outcome.ToString() }); return ExitCodes.CommandFailed; }
            settings = result.Settings;
        }
        if (proxyPassword is not null)
        {
            var outcome = await engine.Settings.SetSecretAsync(ProxyEndpoint.PasswordSecretKey, proxyPassword, ct);
            if (outcome is not (SettingsUpdateOutcome.Applied or SettingsUpdateOutcome.Unchanged))
            {
                Print(new { ok = false, code = outcome.ToString(), settingsApplied = changed != SettingsSections.None });
                return ExitCodes.CommandFailed;
            }
        }
        Display(cmd.Json, new { settings.General.OpenFileManagerOnConnect, cacheDirectory = settings.Cache.Folder,
            sort = settings.DriveList.CliSort, desc = settings.DriveList.CliDescending,
            fileMode = OperatingSystem.IsWindows() ? null : Convert.ToString(settings.General.PosixFileMode, 8).PadLeft(4, '0'),
            directoryMode = OperatingSystem.IsWindows() ? null : Convert.ToString(settings.General.PosixDirectoryMode, 8).PadLeft(4, '0'),
            cacheRetentionRead = settings.Cache.ReadLifetimeSeconds, cacheRetentionWrite = settings.Cache.WriteLifetimeSeconds, proxy = settings.Proxy.Server });
        return 0;
    }
}
