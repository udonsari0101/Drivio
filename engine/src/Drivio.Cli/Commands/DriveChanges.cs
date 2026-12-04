using System.Globalization;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Cli;

internal static class DriveChanges
{
    internal static DriveDefinition Apply(ManagementArguments args, DriveDefinition drive, ProviderDescriptor descriptor)
    {
        var fields = new Dictionary<string, string>(drive.Settings, StringComparer.Ordinal);
        if (args.Verb == "add" && args.Targets.Count == 2)
        {
            ApplyAddress(args.Targets[1], descriptor, fields);
        }
        foreach (string assignment in args.Values("field"))
        {
            string[] parts = assignment.Split('=', 2);
            var field = descriptor.GetField(parts[0]);
            if (parts.Length != 2 || field is not { IsPersisted: true, IsSecret: false } || (field.IsReadOnly && field.Key != FieldKeys.HostKey))
                throw new ArgumentException("--field requires a writable non-secret field. See providers " + descriptor.Key + ".");
            fields[field.Key] = parts[1];
        }
        var mount = drive.Mount;
        if (args.Value("mount-path") is { } path)
        {
            if (OperatingSystem.IsWindows() && path.Length is 1 or 2 && char.IsAsciiLetter(path[0]) && (path.Length == 1 || path[1] == ':'))
                mount = mount with { Target = MountTargetKind.DriveLetter, Letter = char.ToUpperInvariant(path[0]), FolderPath = null };
            else if (Path.IsPathFullyQualified(path) && Path.GetFullPath(path) != Path.GetPathRoot(Path.GetFullPath(path)))
                mount = mount with { Target = MountTargetKind.Folder, FolderPath = Path.GetFullPath(path), Letter = null, Appearance = MountAppearance.LocalDisk };
            else throw new ArgumentException("Use a drive letter or an absolute mount folder below the filesystem root.");
        }
        else if (!OperatingSystem.IsWindows() && args.Verb == "add") throw new ArgumentException("Specify --mount-path with an absolute mount folder.");
        if (args.Flag("public") && !OperatingSystem.IsWindows())
            throw new ArgumentException("The Linux and macOS mount driver supports private folder mounts.");
        if (args.Has("public")) mount = mount with { Scope = args.Flag("public") ? MountScope.Public : MountScope.Private };
        var behavior = drive.Behavior;
        var advanced = drive.Advanced;
        var bw = advanced.Bandwidth;
        if (args.Has("bandwidth-download"))
        {
            int limit = args.Number("bandwidth-download");
            bw = bw with { LimitDownload = limit > 0, DownloadMegabytesPerSecond = limit };
        }
        if (args.Has("bandwidth-upload"))
        {
            int limit = args.Number("bandwidth-upload");
            bw = bw with { LimitUpload = limit > 0, UploadMegabytesPerSecond = limit };
        }
        var network = drive.Network;
        if (args.Value("proxy") is { } proxy)
        {
            network = proxy switch
            {
                "no" or "none" => network with { ProxyMode = DriveProxyMode.None },
                "global" => network with { ProxyMode = DriveProxyMode.Application },
                _ => network with { ProxyMode = DriveProxyMode.Custom, CustomProxy = ParseProxy(proxy) },
            };
        }
        int? capacity = advanced.CapacityGigabytes;
        if (args.Has("capacity"))
        {
            int size = args.Number("capacity");
            capacity = size > 0 ? size : null;
        }
        return drive with
        {
            Name = args.Value("label") ?? drive.Name, Mount = mount, Network = network, Settings = fields,
            Behavior = behavior with
            {
                ReadOnly = args.Flag("read-only", behavior.ReadOnly), FileLock = args.Flag("file-lock", behavior.FileLock),
                ConnectAtStart = args.Flag("mount-at-start", behavior.ConnectAtStart),
                SignInOnEachConnection = args.Flag("prompt-credentials", behavior.SignInOnEachConnection),
            },
            Advanced = advanced with
            {
                Bandwidth = bw, KeepModifiedTime = args.Flag("keep-date-modified", advanced.KeepModifiedTime),
                CapacityGigabytes = capacity,
            },
        };
    }

    private static void ApplyAddress(string text, ProviderDescriptor descriptor, Dictionary<string,string> fields)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || string.IsNullOrEmpty(url.Host)
            || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new ArgumentException("Supply a server URL with its scheme and without credentials, query, or fragment.");
        bool supported = descriptor.Family switch
        {
            ProviderFamilies.Sftp => url.Scheme == "sftp",
            ProviderFamilies.Ftp => url.Scheme is "ftp" or "ftps",
            ProviderFamilies.WebDav => url.Scheme is "https" or "http",
            _ => false,
        };
        if (!supported) throw new ArgumentException("This storage does not accept this URL scheme. Use its provider fields.");
        fields[FieldKeys.Host] = url.IdnHost.Trim('[', ']');
        int port = url.Port >= 0 ? url.Port : url.Scheme switch { "sftp" => 22, "ftps" => 990, _ => 21 };
        fields[FieldKeys.Port] = port.ToString(CultureInfo.InvariantCulture);
        if (descriptor.GetField(FieldKeys.Secure) is not { IsReadOnly: true }) fields[FieldKeys.Secure] = url.Scheme is "https" or "ftps" or "sftp" ? "true" : "false";
        if (url.AbsolutePath.Length > 1 || text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..].Contains('/'))
            fields[FieldKeys.Path] = Uri.UnescapeDataString(url.AbsolutePath);
    }

    internal static ProxyEndpoint ParseProxy(string text)
    {
        if (text is "no" or "none") return new();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.Port is < 1 or > 65535
            || Uri.UnescapeDataString(uri.UserInfo).Contains(':') || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath is not ("/" or ""))
            throw new ArgumentException("Use a proxy URL with a host and port, without a password.");
        var kind = uri.Scheme switch { "http" => ProxyKind.Http, "socks5" => ProxyKind.Socks5,
            "socks4" => ProxyKind.Socks4, "socks4a" => ProxyKind.Socks4A, _ => throw new ArgumentException("Unsupported proxy scheme.") };
        return new() { Kind = kind, Host = uri.IdnHost.Trim('[', ']'), Port = uri.Port, UserName = Uri.UnescapeDataString(uri.UserInfo) };
    }

    internal static async Task<DriveSecrets> ReadSecretsAsync(ManagementArguments args, ProviderDescriptor descriptor, CancellationToken token)
    {
        var secrets = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, prompt) in args.Values("secret-stdin").Select(k => (k, false)).Concat(args.Values("ask-secret").Select(k => (k, true))))
        {
            if ((descriptor.GetField(key) is not { IsSecret: true } && key != ProxyEndpoint.PasswordSecretKey) || secrets.ContainsKey(key))
                throw new ArgumentException("Use a distinct secret field from providers " + descriptor.Key + ".");
            if (prompt) secrets.Add(key, await CliBrowser.ReadHiddenAsync(key, token) ?? throw new OperationCanceledException(token));
            else
            {
                if (!Console.IsInputRedirected) throw new ArgumentException("--secret-stdin requires redirected input.");
                secrets.Add(key, await Console.In.ReadLineAsync(token) ?? throw new ArgumentException("Missing secret on standard input."));
            }
        }
        return new DriveSecrets { Values = secrets };
    }
}
