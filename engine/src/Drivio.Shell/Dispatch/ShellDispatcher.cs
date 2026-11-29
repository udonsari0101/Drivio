using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Ipc;
using Drivio.Ipc.Messages;

namespace Drivio.Shell.Dispatch;

/// <summary>The answer to one request: the response envelope and who asked.</summary>
/// <param name="Response">The response envelope.</param>
/// <param name="ProcessId">The process id the caller named; 0 when the request could not be read.</param>
/// <param name="SessionId">The session the caller named; 0 when the request could not be read.</param>
internal sealed record ShellAnswer(IpcEnvelope Response, int ProcessId, int SessionId);

/// <summary>
/// Serves the method table of the shell channel (<see cref="ShellMethods"/>) on top of the engine surface:
/// reads the typed request, checks the caller's protocol version and that every path lies on the pipe's drive,
/// calls the item service or the drive manager, and writes the typed response. One handler per method, built
/// from the table itself, so that a method of the table cannot go unserved.
/// </summary>
internal static class ShellDispatcher
{
    private static readonly FrozenDictionary<string, IHandler> Handlers = BuildHandlers();

    /// <summary>The names of the methods this dispatcher serves.</summary>
    public static IReadOnlyCollection<string> ServedMethods => Handlers.Keys;

    /// <summary>Answers one request.</summary>
    /// <param name="call">The request being served.</param>
    /// <param name="request">The request envelope; already validated as a request.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">Cancelled when the caller cancels or goes away, or the drive's pipe stops.</param>
    /// <returns>The answer; never throws for a failure of the request.</returns>
    public static async Task<ShellAnswer> DispatchAsync(ShellCall call, IpcEnvelope request, ILogger logger, CancellationToken cancellationToken)
    {
        string? name = request.Method;
        if (name is null || !Handlers.TryGetValue(name, out IHandler? handler))
        {
            return new ShellAnswer(
                IpcEnvelope.Failure(request.Id, name, IpcError.Create(IpcErrorCode.UnknownMethod, "The shell channel has no such method.", name ?? string.Empty)),
                0,
                0);
        }

        try
        {
            IpcEnvelope response = await handler.InvokeAsync(call, request, cancellationToken).ConfigureAwait(false);
            return new ShellAnswer(response, call.ProcessId, call.SessionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ShellAnswer(IpcEnvelope.Failure(request.Id, name, IpcError.Create(IpcErrorCode.Cancelled, "The request was cancelled.")), call.ProcessId, call.SessionId);
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or FormatException)
        {
            ShellLog.RequestRejected(logger, name, exception.GetType().Name);
            return new ShellAnswer(IpcEnvelope.Failure(request.Id, name, IpcError.Create(IpcErrorCode.InvalidPayload, "The request violates a precondition of the method.")), call.ProcessId, call.SessionId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShellLog.RequestFailed(logger, name, exception);
            return new ShellAnswer(IpcEnvelope.Failure(request.Id, name, IpcError.Create(IpcErrorCode.Internal, "The request failed in the engine.")), call.ProcessId, call.SessionId);
        }
    }

    private static FrozenDictionary<string, IHandler> BuildHandlers()
    {
        var handlers = new Dictionary<string, IHandler>(StringComparer.Ordinal);
        void Add<TBody, TResponse>(
            IpcMethod<ShellRequest<TBody>, TResponse> method,
            Func<TBody, IShellDrive, string?> validate,
            Func<ShellCall, TBody, CancellationToken, ValueTask<TResponse>> invoke)
            where TResponse : notnull =>
            handlers.Add(method.Name, new Handler<TBody, TResponse>(method, validate, invoke));

        Add(ShellMethods.GetCapabilities, (_, _) => null, (call, _, token) => call.Drive.RefreshCapabilitiesAsync(token));

        Add(ShellMethods.GetState, (body, drive) => RequireOnDrive(drive, body.Paths, allowEmpty: false), (call, body, token) =>
            call.Items.GetStateAsync(body, token));

        Add(ShellMethods.GetMenu, ValidateMenu, async (call, body, token) =>
        {
            ItemMenuResult result = await call.Items.GetMenuAsync(body, token).ConfigureAwait(false);
            if (!body.IsDragDrop && (result.Error is { Kind: EngineErrorKind.NotConnected } || (!call.Drive.IsConnected && result.Entries.Count == 0)))
            {
                // The drive is mounted but has no working connection: the engine composes nothing for its
                // items, but the drive commands of the channel still apply.
                result = DriveCommandsMenu(call.Drive.Capabilities);
            }

            string language = call.Language ?? call.Drive.Engine.Settings.Presentation.Language;
            return result with { Entries = MenuTexts.Localise(result.Entries, language) };
        });

        Add(ShellMethods.RunOperation, ValidateOperation, async (call, body, token) =>
        {
            if (ShellPaths.TotalLength(body.Sources) + (body.Destination?.Length ?? 0) > IDriveItemService.MaxPathListLength)
            {
                return new ItemOperationResult
                {
                    State = ItemOperationState.Failed,
                    Error = EngineError.Create(EngineErrorKind.NotSupported, "Too many items for one operation.", call.Drive.DriveId),
                };
            }

            return await call.Items.RunOperationAsync(body with { Origin = DriveCommandOrigin.Shell }, call.Progress, token).ConfigureAwait(false);
        });

        Add(ShellMethods.RefreshFolder, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.RefreshFolderAsync(body.Path, token));

        Add(ShellMethods.ListTrash, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.ListTrashAsync(body, token));

        Add(ShellMethods.RunTrashAction, (body, drive) =>
            RequireOnDrive(drive, body.RestoreTo is null ? [body.Path] : [body.Path, body.RestoreTo]), (call, body, token) =>
            call.Items.RunTrashActionAsync(body, call.Progress, token));

        Add(ShellMethods.ListRevisions, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.ListRevisionsAsync(body.Path, body.ContinuationToken, token));

        Add(ShellMethods.RunRevisionAction, (body, drive) =>
            RequireOnDrive(drive, [body.Path]) ?? RequireLocal(body.DestinationPath, required: body.Action == RevisionActionKind.Download), (call, body, token) =>
            call.Items.RunRevisionActionAsync(body, call.Progress, token));

        Add(ShellMethods.GetLinks, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.GetLinksAsync(body.Path, token));

        Add(ShellMethods.CreateShareLink, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.CreateShareLinkAsync(body.Path, body.Request, token));

        Add(ShellMethods.RevokeShareLink, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.RevokeShareLinkAsync(body.Path, body.LinkId, token, body.RevocationMarker));

        Add(ShellMethods.Lock, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.LockAsync(body.Path, body.Request, token));

        Add(ShellMethods.Unlock, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.UnlockAsync(body.Path, body.BreakForeignLock, token));

        Add(ShellMethods.RunCheckOutAction, (body, drive) => RequireOnDrive(drive, [body.Path]), (call, body, token) =>
            call.Items.RunCheckOutActionAsync(body, token));

        Add(ShellMethods.InvokeCommand, (body, drive) =>
            RequireOnDrive(drive, body.Paths, allowEmpty: false) ?? RequireLocal(body.DestinationPath, required: false), (call, body, token) =>
            call.Items.InvokeCommandAsync(body, call.Progress, token));

        Add(ShellMethods.DisconnectDrive, (_, _) => null, async (call, body, token) =>
        {
            DriveOperationResult result = await call.Drive.Engine.Drives.DisconnectAsync(
                call.Drive.DriveId,
                new DriveDisconnectOptions { Force = body.Force, Origin = DriveCommandOrigin.Shell },
                token).ConfigureAwait(false);
            return result.Error is null ? EngineResult.Success : EngineResult.Failure(result.Error);
        });

        Add(ShellMethods.ConnectDrive, (_, _) => null, async (call, body, token) =>
        {
            DriveSnapshot? drive = await call.Drive.Engine.Drives.GetDriveAsync(call.Drive.DriveId, token).ConfigureAwait(false);
            if (drive is null)
            {
                return EngineResult.Failure(EngineErrorKind.DriveNotFound, "The drive no longer exists.", call.Drive.DriveId);
            }

            if (drive.Status.State == DriveState.Connected)
            {
                return EngineResult.Success;
            }

            DriveOperationResult result = await call.Drive.Engine.Drives.ConnectAsync(
                call.Drive.DriveId,
                new DriveConnectOptions { Interactive = body.Interactive, Origin = DriveCommandOrigin.Shell },
                token).ConfigureAwait(false);
            return result.Error is null ? EngineResult.Success : EngineResult.Failure(result.Error);
        });

        return handlers.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>The menu of a drive that is mounted without a working connection: connect again now, disconnect.</summary>
    /// <param name="capabilities">What the drive offers, as last published.</param>
    /// <returns>The menu.</returns>
    internal static ItemMenuResult DriveCommandsMenu(DriveItemCapabilities capabilities)
    {
        const CommandTargets Anywhere = CommandTargets.AnyItems | CommandTargets.RootFolder;
        return new ItemMenuResult
        {
            Drive = capabilities,
            Entries =
            [
                new ItemMenuEntry { Id = "drive.connect", Verb = ItemMenuVerb.ConnectDrive, TitleKey = EngineStringKeys.MenuVerbTitle(ItemMenuVerb.ConnectDrive), Targets = Anywhere },
                new ItemMenuEntry { Id = "drive.disconnect", Verb = ItemMenuVerb.DisconnectDrive, TitleKey = EngineStringKeys.MenuVerbTitle(ItemMenuVerb.DisconnectDrive), Targets = Anywhere },
            ],
        };
    }

    private static string? ValidateMenu(ItemMenuRequest body, IShellDrive drive)
    {
        if (body.Paths.Count == 0 && body.TargetFolder is null)
        {
            return "A menu request names neither items nor a folder.";
        }

        if (body.IsDragDrop)
        {
            // A drop onto the drive may come from anywhere (upload); a drag out of the drive may go anywhere
            // (download). One end has to be the pipe's drive.
            bool sourcesOnDrive = body.Paths.Count > 0 && RequireOnDrive(drive, body.Paths) is null;
            bool targetOnDrive = body.TargetFolder is not null && ShellPaths.IsOnDrive(body.TargetFolder, drive.Capabilities.Roots);
            if (!sourcesOnDrive && !targetOnDrive)
            {
                return AccessDenied;
            }

            return body.Paths.All(ShellPaths.IsFullyQualified) && (body.TargetFolder is null || ShellPaths.IsFullyQualified(body.TargetFolder))
                ? null
                : "A path is not a full Windows path.";
        }

        return RequireOnDrive(drive, body.TargetFolder is null ? body.Paths : [.. body.Paths, body.TargetFolder]);
    }

    private static string? ValidateOperation(ItemOperationRequest body, IShellDrive drive)
    {
        if (body.Sources.Count == 0)
        {
            return "An operation needs at least one item.";
        }

        switch (body.Kind)
        {
            case ItemOperationKind.Delete:
                return RequireOnDrive(drive, body.Sources);
            case ItemOperationKind.Copy:
            case ItemOperationKind.Move:
                return body.Destination is null
                    ? "A copy or move needs a target folder."
                    : RequireOnDrive(drive, [.. body.Sources, body.Destination]);
            case ItemOperationKind.Download:
                return RequireOnDrive(drive, body.Sources) ?? RequireLocal(body.Destination, required: true);
            case ItemOperationKind.Upload:
                if (body.Destination is null)
                {
                    return "An upload needs a target folder.";
                }

                return RequireOnDrive(drive, [body.Destination])
                    ?? (body.Sources.All(ShellPaths.IsFullyQualified) ? null : "A path is not a full Windows path.");
            default:
                return "The operation is not known.";
        }
    }

    private const string AccessDenied = "access-denied";

    private static string? RequireOnDrive(IShellDrive drive, IReadOnlyList<string> paths, bool allowEmpty = true)
    {
        if (paths.Count == 0)
        {
            return allowEmpty ? null : "The request names no item.";
        }

        IReadOnlyList<string> roots = drive.Capabilities.Roots;
        foreach (string path in paths)
        {
            if (!ShellPaths.IsFullyQualified(path))
            {
                return "A path is not a full Windows path.";
            }

            if (!ShellPaths.IsOnDrive(path, roots))
            {
                return AccessDenied;
            }
        }

        return null;
    }

    private static string? RequireLocal(string? path, bool required)
    {
        if (path is null)
        {
            return required ? "The request needs a local path." : null;
        }

        return ShellPaths.IsFullyQualified(path) ? null : "A path is not a full Windows path.";
    }

    /// <summary>One method: reading, checking, calling, writing.</summary>
    private interface IHandler
    {
        Task<IpcEnvelope> InvokeAsync(ShellCall call, IpcEnvelope request, CancellationToken cancellationToken);
    }

    private sealed class Handler<TBody, TResponse>(
        IpcMethod<ShellRequest<TBody>, TResponse> method,
        Func<TBody, IShellDrive, string?> validate,
        Func<ShellCall, TBody, CancellationToken, ValueTask<TResponse>> invoke) : IHandler
        where TResponse : notnull
    {
        public async Task<IpcEnvelope> InvokeAsync(ShellCall call, IpcEnvelope request, CancellationToken cancellationToken)
        {
            ShellRequest<TBody> typed;
            try
            {
                typed = IpcSerializer.FromPayload<ShellRequest<TBody>>(IpcChannel.Shell, request.Payload!.Value);
            }
            catch (JsonException)
            {
                return Fail(request, IpcErrorCode.InvalidPayload, "The payload is not a request of this method.");
            }

            if (typed.Caller is null || typed.Body is null)
            {
                return Fail(request, IpcErrorCode.InvalidPayload, "The request names no caller or no body.");
            }

            call.ProcessId = typed.Caller.ProcessId;
            call.SessionId = typed.Caller.SessionId;
            call.Language = string.IsNullOrWhiteSpace(typed.Caller.Language) ? null : typed.Caller.Language;
            if (!EngineContract.IsCompatible(typed.Caller.ProtocolVersion))
            {
                return IpcEnvelope.Failure(request.Id, method.Name, IpcError.Create(
                    IpcErrorCode.VersionMismatch,
                    "The caller speaks a protocol version this engine does not serve.",
                    typed.Caller.ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                    IpcProtocol.Version.ToString(CultureInfo.InvariantCulture),
                    IpcProtocol.OldestCompatibleVersion.ToString(CultureInfo.InvariantCulture)));
            }

            string? problem = validate(typed.Body, call.Drive);
            if (problem is not null)
            {
                return string.Equals(problem, AccessDenied, StringComparison.Ordinal)
                    ? Fail(request, IpcErrorCode.AccessDenied, "A path of the request does not lie on this pipe's drive.")
                    : Fail(request, IpcErrorCode.InvalidPayload, problem);
            }

            TResponse response = await invoke(call, typed.Body, cancellationToken).ConfigureAwait(false);
            IpcEnvelope envelope = IpcSerializer.CreateResponse(method, request.Id, response);
            if (IsOneShot && Measure(envelope) > IpcProtocol.MaxShellOneShotReplyBytes)
            {
                return Fail(request, IpcErrorCode.NotSupported, "The answer is larger than a one-shot reply may be.");
            }

            return envelope;
        }

        private bool IsOneShot =>
            ReferenceEquals(method, ShellMethods.GetMenu) || ReferenceEquals(method, ShellMethods.GetState) || ReferenceEquals(method, ShellMethods.GetCapabilities);

        private static int Measure(IpcEnvelope envelope) => IpcProtocol.FrameHeaderLength + IpcSerializer.WriteEnvelope(envelope).Length;

        private IpcEnvelope Fail(IpcEnvelope request, IpcErrorCode code, string message) =>
            IpcEnvelope.Failure(request.Id, method.Name, IpcError.Create(code, message));
    }
}
