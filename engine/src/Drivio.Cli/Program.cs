using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Ipc;
using Drivio.Ipc.Client;

namespace Drivio.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        CliArguments? command;
        ManagementArguments? management = null;
        bool legacy = args.FirstOrDefault()?.ToLowerInvariant() is "connect" or "disconnect"
            && !args.Any(a => a is "--help" or "-h") && CliArguments.TryParse(args, out _, out _);
        if (legacy)
        {
            CliArguments.TryParse(args, out command, out _);
        }
        else
        {
            try
            {
                var remaining = new List<string>();
                string? instance = null;
                bool start = false;
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--instance")
                    {
                        if (instance is not null || ++i >= args.Length || (instance = InstanceNames.NormalizeInstance(args[i])) is null)
                            throw new ArgumentException("Invalid or repeated --instance.");
                    }
                    else if (args[i] == "--start-engine" && !start) start = true;
                    else remaining.Add(args[i]);
                }
                management = ManagementArguments.Parse(remaining.ToArray());
                if (DriveManagement.Offline(management))
                {
                    if (management.Verb == "help") Console.WriteLine("Windows options: --instance NAME, --start-engine");
                    return 0;
                }
                command = new(CliVerb.Help, null, instance, management.Json, start);
            }
            catch (ArgumentException exception)
            {
                return Fail(args.Contains("--json"), "invalid_arguments", exception.Message, ExitCodes.InvalidCommandLine);
            }
        }

        using var cancelled = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancelled.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            var common = new CommonStartOptions { Instance = command!.Instance };
            if (AppPathLayout.IsPortableMode(Environment.GetEnvironmentVariable(AppPathLayout.PortableModeEnvironmentVariable)))
            {
                common = PortableStartup.Resolve(common,
                    Environment.GetEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable), AppContext.BaseDirectory);
            }

            string? host = command.StartEngine ? FindHostExecutable(AppContext.BaseDirectory) : null;
            if (command.StartEngine && host is null)
            {
                return Fail(command!.Json, "engine_missing", "Drivio.Host.exe was not found.", ExitCodes.EngineUnavailable);
            }

            var options = new EngineClientOptions
            {
                Instance = common.Instance,
                AutoReconnect = false,
                Topics = IpcEventTopics.None,
                HostLauncher = host is null ? null : new ProcessEngineHostLauncher(
                    host,
                    new HostCommandLine
                    {
                        NoAutoConnect = true,
                        Common = common,
                    }),
                Client = new EngineClientInfo
                {
                    Kind = EngineClientKind.CommandLine,
                    ProductVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                    ProcessId = Environment.ProcessId,
                    SessionId = Process.GetCurrentProcess().SessionId,
                    DisplayLanguage = CultureInfo.CurrentUICulture.Name,
                    Name = "Drivio.Cli",
                },
            };

            await using EngineClient client = await EngineClient.ConnectAsync(options, cancelled.Token);
            if (management is not null) return await DriveManagement.ExecuteAsync(management, client, cancelled.Token);
            IReadOnlyList<DriveSnapshot> drives = await client.Drives.GetDrivesAsync(cancelled.Token);
            if (command.Verb == CliVerb.List)
            {
                PrintList(drives, command.Json);
                return ExitCodes.Success;
            }

            if (!TryResolve(drives, command.Drive!, out DriveSnapshot? drive, out string? resolutionError))
            {
                return Fail(command!.Json, "drive_not_found", resolutionError!, ExitCodes.CommandFailed);
            }

            DriveOperationResult result = command.Verb == CliVerb.Connect
                ? await client.Drives.ConnectAsync(
                    drive!.Definition.Id,
                    new DriveConnectOptions
                    {
                        Interactive = false,
                        Origin = DriveCommandOrigin.CommandLine,
                        OpenFileManager = false,
                    },
                    cancelled.Token)
                : await client.Drives.DisconnectAsync(
                    drive!.Definition.Id,
                    new DriveDisconnectOptions { Origin = DriveCommandOrigin.CommandLine },
                    cancelled.Token);
            if (result.Error is not null)
            {
                return Fail(command!.Json, result.Error.Kind.ToString(),
                    $"{command.Verb.ToString().ToLowerInvariant()} failed for {drive.Definition.Id}: {result.Error.Kind}",
                    ExitCodes.CommandFailed);
            }

            DriveSnapshot? final = result.Drive ?? await client.Drives.GetDriveAsync(drive.Definition.Id, cancelled.Token);
            if (command.Json)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, drive = final is null ? null : ToRow(final) }, JsonOptions));
            }
            else
            {
                Console.WriteLine($"{command.Verb.ToString().ToLowerInvariant()}: {final?.Definition.Name ?? drive.Definition.Name} ({final?.Status.State})");
            }

            return ExitCodes.Success;
        }
        catch (OperationCanceledException)
        {
            return Fail(command!.Json, "cancelled", "Operation cancelled.", ExitCodes.CommandFailed);
        }
        catch (EngineException exception)
        {
            return Fail(command!.Json, exception.Error.Kind.ToString(), "Engine request failed: " + exception.Error.Kind,
                ExitCodes.EngineUnavailable);
        }
        catch (ArgumentException exception)
        {
            return Fail(command!.Json, "invalid_arguments", exception.Message, ExitCodes.InvalidCommandLine);
        }
        catch (InvalidOperationException exception)
        {
            return Fail(command!.Json, "engine_unavailable", exception.Message, ExitCodes.EngineUnavailable);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static void PrintList(IReadOnlyList<DriveSnapshot> drives, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, drives = drives.Select(ToRow) }, JsonOptions));
            return;
        }

        foreach (DriveSnapshot drive in drives)
        {
            var row = ToRow(drive);
            Console.WriteLine($"{row.Id}  {row.Mount,-12}  {row.State,-18}  {row.Name} ({row.Storage})");
        }
    }

    private static DriveRow ToRow(DriveSnapshot drive) =>
        new(drive.Definition.Id,
         drive.Definition.Name,
         drive.Definition.StorageKey,
         drive.Status.Mount?.DisplayText ?? drive.Definition.Mount.GetMountPointText(),
         drive.Status.State.ToString(),
         drive.Status.Error?.Kind.ToString());

    internal static bool TryResolve(
        IReadOnlyList<DriveSnapshot> drives,
        string text,
        out DriveSnapshot? selected,
        out string? error)
    {
        DriveReference reference = DriveReference.Parse(text)!;
        if (reference.Id is { } id)
        {
            selected = drives.FirstOrDefault(drive => drive.Definition.Id == id);
            error = selected is null ? "No drive matches that ID." : null;
            return selected is not null;
        }

        DriveSnapshot[] matches = drives.Where(drive =>
            (reference.Letter is { } letter &&
                (drive.Status.Mount?.Letter == letter || drive.Definition.Mount.Letter == letter)) ||
            string.Equals(drive.Definition.Name, reference.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
        selected = matches.Length == 1 ? matches[0] : null;
        error = matches.Length switch
        {
            0 => "No drive matches that ID, letter, or name.",
            > 1 => "The name or letter matches multiple drives; use a drive ID.",
            _ => null,
        };
        return selected is not null;
    }

    private static string? FindHostExecutable(string baseDirectory)
    {
        string beside = Path.Combine(baseDirectory, "Drivio.Host.exe");
        if (File.Exists(beside))
        {
            return beside;
        }

        DirectoryInfo current = new(Path.TrimEndingDirectorySeparator(baseDirectory));
        string? development = current.Parent?.Parent is { } bin
            ? Path.Combine(bin.FullName, "Drivio.Host", current.Name, "Drivio.Host.exe")
            : null;
        return development is not null && File.Exists(development) ? development : null;
    }

    private static int Fail(bool json, string code, string message, int exitCode)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, code, message }, JsonOptions));
        }
        else
        {
            Console.Error.WriteLine(message);
        }

        return exitCode;
    }
}

internal sealed record DriveRow(Guid Id, string Name, string Storage, string Mount, string State, string? Error);

internal enum CliVerb { Help, List, Connect, Disconnect }

internal sealed record CliArguments(CliVerb Verb, string? Drive, string? Instance, bool Json, bool StartEngine)
{
    internal static bool TryParse(string[] args, out CliArguments? command, out string? error)
    {
        command = null;
        error = null;
        if (args.Length == 0 || args[0] is "--help" or "-h" or "/?")
        {
            command = new CliArguments(CliVerb.Help, null, null, false, false);
            return true;
        }

        CliVerb verb = args[0].ToLowerInvariant() switch
        {
            "list" => CliVerb.List,
            "connect" => CliVerb.Connect,
            "disconnect" => CliVerb.Disconnect,
            _ => CliVerb.Help,
        };
        if (verb == CliVerb.Help)
        {
            error = "Unknown command.";
            return false;
        }

        string? drive = null;
        string? instance = null;
        bool json = false;
        bool startEngine = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json" when !json:
                    json = true;
                    break;
                case "--start-engine" when !startEngine:
                    startEngine = true;
                    break;
                case "--instance" when instance is null && i + 1 < args.Length:
                    string value = args[++i];
                    instance = InstanceNames.NormalizeInstance(value);
                    if (instance is null)
                    {
                        error = "Invalid instance name.";
                        return false;
                    }
                    break;
                default:
                    if (args[i].StartsWith("-", StringComparison.Ordinal) || drive is not null)
                    {
                        error = "Unexpected or repeated argument: " + args[i];
                        return false;
                    }

                    drive = args[i];
                    break;
            }
        }

        if (verb == CliVerb.List && drive is not null || verb != CliVerb.List && DriveReference.Parse(drive) is null)
        {
            error = "The command has a missing or unexpected drive reference.";
            return false;
        }

        command = new CliArguments(verb, drive, instance, json, startEngine);
        return true;
    }
}
