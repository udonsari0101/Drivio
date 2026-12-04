using System.Globalization;

namespace Drivio.Cli;

internal sealed class ManagementArguments
{
    private const string DriveOptions = "label mount-path read-only public capacity file-lock keep-date-modified mount-at-start prompt-credentials bandwidth-download bandwidth-upload proxy field secret-stdin ask-secret";
    private static readonly Dictionary<string, string> Options = new(StringComparer.Ordinal)
    {
        ["providers"] = "", ["list"] = "mounted storage sort desc long", ["show"] = "", ["status"] = "",
        ["add"] = DriveOptions + " mount-now authorize interactive", ["edit"] = DriveOptions,
        ["mount"] = "all interactive", ["unmount"] = "all yes", ["remove"] = "yes", ["authorize"] = "",
        ["set"] = "open-file-manager cache-directory cache-retention-read cache-retention-write file-mode directory-mode sort desc proxy proxy-password-stdin",
    };
    private static readonly HashSet<string> Switches = new(("json mounted desc long all yes read-only public file-lock keep-date-modified mount-at-start mount-now prompt-credentials open-file-manager authorize interactive proxy-password-stdin").Split(' '));
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    public string Verb { get; private init; } = "";
    public List<string> Targets { get; } = [];
    public bool Json => Flag("json");
    public IReadOnlyList<string> Values(string key) => _values.TryGetValue(key, out var list) ? list : [];
    public string? Value(string key) => Values(key).FirstOrDefault();
    public bool Has(string key) => _values.ContainsKey(key);
    public bool Flag(string key, bool fallback = false) => Value(key) is { } value ? bool.Parse(value) : fallback;
    public int Number(string key, int fallback = 0) => Value(key) is not { } value ? fallback :
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number :
        throw new ArgumentException("--" + key + " requires a nonnegative integer.");

    public static ManagementArguments Parse(string[] args)
    {
        string verb = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";
        verb = verb switch { "connect" => "mount", "disconnect" => "unmount", _ => verb };
        if (verb is "--version" or "-v") return new() { Verb = "version" };
        if (verb is "help" or "--help" or "-h" or "/?" || args.Skip(1).Any(a => a is "--help" or "-h" or "-?"))
            return new() { Verb = "help", HelpTopic = Options.ContainsKey(verb) ? verb : null };
        if (!Options.TryGetValue(verb, out string? allowed)) throw new ArgumentException("Unknown command. Run --help.");
        var command = new ManagementArguments { Verb = verb };
        var keys = allowed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Append("json").ToHashSet(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            string token = args[i] switch { "-y" => "--yes", "-l" => "--label", "-m" => "--mount-path", _ => args[i] };
            if (!token.StartsWith('-'))
            {
                if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Empty argument.");
                command.Targets.Add(token);
                continue;
            }
            if (!token.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Unknown option. Run --help.");
            string[] pair = token[2..].Split('=', 2);
            string key = pair[0];
            if (!keys.Contains(key)) throw new ArgumentException("Unsupported option. Run " + verb + " --help.");
            string value;
            if (Switches.Contains(key))
            {
                value = pair.Length == 2 ? pair[1] : i + 1 < args.Length && bool.TryParse(args[i + 1], out _) ? args[++i] : "true";
                if (!bool.TryParse(value, out _)) throw new ArgumentException("--" + key + " expects true or false.");
            }
            else if (pair.Length == 2) value = pair[1];
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) value = args[++i];
            else throw new ArgumentException("Missing value for --" + key);
            if (!command._values.TryGetValue(key, out var values)) command._values.Add(key, values = []);
            if (values.Count > 0 && key is not ("field" or "secret-stdin" or "ask-secret")) throw new ArgumentException("Repeated --" + key);
            values.Add(value);
        }
        int count = command.Targets.Count;
        bool valid = verb switch
        {
            "providers" => count <= 1, "add" => count is 1 or 2,
            "show" or "edit" or "authorize" => count == 1, "remove" => count > 0,
            "mount" or "unmount" => command.Flag("all") ? count == 0 : count > 0,
            _ => count == 0,
        };
        if (!valid) throw new ArgumentException("Check the drive references in " + verb + " --help.");
        return command;
    }

    public string? HelpTopic { get; private init; }
    public static string Help(string? topic)
    {
        if (topic is null) return """
            Drivio CLI
              providers [STORAGE]          List storage keys or their fields
              add STORAGE [URL]            Define a drive and mount it
              list                         List and filter drives
              show DRIVE                   Display drive properties
              edit DRIVE                   Update a disconnected drive
              mount DRIVE... | --all       Connect drives (alias: connect)
              unmount DRIVE... | --all     Disconnect drives (alias: disconnect)
              remove DRIVE...              Remove drive definitions
              authorize DRIVE              Sign in to the storage provider
              status                       Show engine and mount status
              set                          Show or change application settings
            Use COMMAND --help for options. DRIVE is an ID, label, or Windows drive letter.
            """;
        string target = topic switch { "add" => " STORAGE [URL]", "providers" => " [STORAGE]", "show" or "edit" or "authorize" => " DRIVE",
            "mount" or "unmount" => " DRIVE... | --all", "remove" => " DRIVE...", _ => "" };
        string extra = topic switch
        {
            "add" or "edit" => "\n--field KEY=VALUE can be repeated. --ask-secret KEY prompts without echo. --secret-stdin KEY reads one line per key from standard input.\nA mount path is a Windows letter (R:) or an absolute folder. Boolean options accept true or false.",
            "list" => "\n--sort accepts label, path, state, storage, or time.",
            "set" => "\nModes use octal permissions, e.g. 0640 (files) or 0750 (directories); they apply to new FUSE mounts.",
            "remove" => "\nRequires confirmation. Use --yes in scripts. Remote files are preserved.",
            _ => "",
        };
        return topic + target + "\nOptions: " + string.Join(" ", Options[topic].Split(' ', StringSplitOptions.RemoveEmptyEntries).Append("json").Select(key => "--" + key)) + extra;
    }
}
