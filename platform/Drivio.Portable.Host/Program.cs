using Drivio.Cli;
using Drivio.Ipc.Server;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
using Drivio.Engine;
using Drivio.Engine.Platform;
using Drivio.Platform.Posix;

return await PortableCommand.RunAsync(args);

internal static class PortableCommand
{
    private const string Usage = """
        Usage: Drivio.Portable.Host [--data-root PATH] doctor
               Drivio.Portable.Host [--data-root PATH] list
               Drivio.Portable.Host [--data-root PATH] add-webdav URL MOUNT_FOLDER NAME
               Drivio.Portable.Host [--data-root PATH] connect DRIVE_ID

        add-webdav is the legacy shorthand for an anonymous HTTP(S) drive.
        connect DRIVE_ID stays in the foreground until interrupted or unmounted. mount returns after connecting.
        """;

    public static async Task<int> RunAsync(string[] arguments)
    {
        if (arguments.Length == 0 || arguments is ["--help" or "-h"])
        {
            Console.WriteLine(ManagementArguments.Help(null));
            Console.WriteLine(Usage);
            return 0;
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return Error("This command targets Linux and macOS.");
        }

        string? dataRoot = null;
        if (arguments is ["--data-root", var path, .. var command])
        {
            dataRoot = path;
            arguments = command;
        }
        else if (AppPathLayout.IsPortableMode(Environment.GetEnvironmentVariable(AppPathLayout.PortableModeEnvironmentVariable)))
        {
            dataRoot = Path.Combine(AppContext.BaseDirectory, "data");
            dataRoot = Environment.GetEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable) ?? dataRoot;
        }

        using var stop = new CancellationTokenSource();
        using var interrupt = arguments is ["serve" or "serve-auto"] ? null : PosixSignalRegistration.Create(PosixSignal.SIGINT, context => Cancel(context, stop));
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => Cancel(context, stop));
        CancellationToken token = stop.Token;
        try
        {
            await using var mounter = new FuseVolumeMounter();
            if (arguments is ["doctor"])
            {
                MounterCapabilities report = await mounter.GetCapabilitiesAsync(token);
                Print(report);
                return report.Kinds.Any(kind => kind.Availability == MountAvailability.Available) ? 0 : 3;
            }

            if (arguments is ["serve" or "serve-auto"])
                return await ServeAsync(dataRoot, arguments[0] == "serve-auto", token);
            bool legacy = arguments is ["list"] or ["add-webdav", _, _, _] || arguments is ["connect", var reference] && Guid.TryParse(reference, out _);
            var management = legacy ? null : ManagementArguments.Parse(arguments);
            if (management is not null && DriveManagement.Offline(management)) return 0;
            string host = Path.Combine(AppContext.BaseDirectory, "Drivio.Portable.Host");
            await using IDrivioEngine engine = await PosixEngineConnection.OpenAsync(dataRoot, host, false, null, token);
            EngineStatus state = await engine.Lifetime.WaitUntilStartedAsync(TimeSpan.FromSeconds(45), token);
            if (management is not null) return await DriveManagement.ExecuteAsync(management, engine, token);
            if (arguments is ["list"])
            {
                IReadOnlyList<DriveSnapshot> drives = await engine.Drives.GetDrivesAsync(token);
                var listSettings = (await engine.Settings.GetAsync(token)).DriveList;
                Print(DriveManagement.Sort(drives, listSettings.CliSort, listSettings.CliDescending).Select(drive => new { drive.Definition.Id, drive.Definition.Name, drive.Definition.StorageKey,
                    DriveState = drive.Status.State.ToString(), Folder = drive.Definition.Mount.FolderPath }));
                return 0;
            }

            if (arguments is ["add-webdav", var address, var folder, var name])
            {
                return await AddWebDavAsync(engine, address, folder, name, token);
            }

            if (state.State != EngineReadyState.Ready)
            {
                return Error($"Engine is {state.State}; check the native mount driver with 'doctor'.");
            }

            if (!Guid.TryParse(arguments[1], out Guid id))
            {
                return Error("Use the drive ID reported by 'list'.");
            }

            long connectStarted = Stopwatch.GetTimestamp();
            DriveOperationResult result = await engine.Drives.ConnectAsync(id, new DriveConnectOptions { Interactive = false }, token);
            if (result.Error is not null)
            {
                return EngineFailure(result.Error);
            }

            Print(new { id, Folder = result.Drive?.Status.Mount?.RootPath,
                ConnectMilliseconds = Stopwatch.GetElapsedTime(connectStarted).TotalMilliseconds });
            try
            {
                while ((await engine.Drives.GetDriveAsync(id, token))?.Status.Mount is not null)
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                DriveOperationResult disconnected = await engine.Drives.DisconnectAsync(id, null, CancellationToken.None);
                return disconnected.Error is { } error ? EngineFailure(error) : 0;
            }

            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 130;
        }
        catch (EngineException exception)
        {
            return Error(exception.Error.Kind + ": " + exception.Error.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                         or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
        {
            return Error(exception.Message);
        }
    }

    private static async Task<int> ServeAsync(string? dataRoot, bool autoMount, CancellationToken token)
    {
        var paths = PosixUserPaths.Create(dataRoot);
        // EngineComposition acquires the per-user data-root lease before loading any drive.
        await using var engine = await EngineComposition.CreateAsync(new EngineCompositionOptions
        {
            Paths = paths, LoggerFactory = NullLoggerFactory.Instance, Mounter = new FuseVolumeMounter(), OwnMounter = true,
            NoAutoConnect = !autoMount, InProcess = true, AttachToMachineService = false,
        }, token);
        await using var server = new EngineServer(engine, new EngineServerOptions { PipeName = PosixEngineConnection.Pipe(paths) });
        server.Start();
        long lastActive = Stopwatch.GetTimestamp();
        while (!server.EngineStopped.IsCompleted)
        {
            var delayed = Task.Delay(TimeSpan.FromSeconds(5), token);
            if (await Task.WhenAny(server.EngineStopped, delayed) == server.EngineStopped) break;
            await delayed;
            if (server.ClientCount > 0 || (await engine.Drives.GetDrivesAsync(token)).Any(d => d.Status.Mount is not null || DriveStateMachine.IsBusy(d.Status.State)))
                lastActive = Stopwatch.GetTimestamp();
            else if (Stopwatch.GetElapsedTime(lastActive) >= TimeSpan.FromMinutes(2)) break;
        }
        return 0;
    }

    private static async Task<int> AddWebDavAsync(IDrivioEngine engine, string address, string folder, string name, CancellationToken token)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Host.Length == 0
            || uri.Fragment.Length != 0 || uri.Query.Length != 0
            || !PosixMountPath.TryCanonical(folder, out string fullFolder) || fullFolder == "/")
        {
            return Error("Use an HTTP(S) folder URL without credentials, query or fragment and an absolute mount folder.");
        }

        DriveDefinition drive = DriveDefinition.CreateNew(StorageCatalog.Get(StorageKeys.WebDav), name, DateTimeOffset.UtcNow);
        drive = drive with
        {
            Mount = drive.Mount with { Target = MountTargetKind.Folder, FolderPath = fullFolder,
                Appearance = MountAppearance.LocalDisk, Scope = MountScope.Private },
            Behavior = drive.Behavior with { ConnectAtStart = false },
            Settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [FieldKeys.Host] = uri.IdnHost,
                [FieldKeys.Port] = uri.Port.ToString(CultureInfo.InvariantCulture),
                [FieldKeys.Path] = uri.AbsolutePath,
                [FieldKeys.Secure] = uri.Scheme == "https" ? "true" : "false",
                [FieldKeys.Anonymous] = "true",
            },
        };
        DriveOperationResult result = await engine.Drives.AddAsync(drive, null, null, token);
        if (result.Error is { } error)
        {
            return EngineFailure(error);
        }

        Print(new { drive.Id, drive.Name, Folder = fullFolder });
        return 0;
    }

    private static void Cancel(PosixSignalContext signal, CancellationTokenSource stop)
    {
        signal.Cancel = true;
        stop.Cancel();
    }

    private static int EngineFailure(EngineError error) =>
        Error($"{error.Kind}: {error.Storage?.Kind.ToString() ?? error.Mount?.Kind.ToString() ?? "operation failed"}");

    private static void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value));

    private static int Error(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
