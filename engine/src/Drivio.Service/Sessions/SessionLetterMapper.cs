using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Ipc.Messages;
using Drivio.Service.Security;

namespace Drivio.Service.Sessions;

/// <summary>
/// Defines the drive letters of private drives in the logon sessions their per-user engine cannot reach -
/// the same user's linked logon session, so that elevated programs (or, for an elevated engine, standard
/// programs) see the drive - and removes exactly what it defined.
/// </summary>
/// <remarks>
/// <para><b>What is defined.</b> Only a letter that the caller's own logon session already maps to a volume
/// of the file-system driver, to that same volume. A letter that already leads there is accepted as it is
/// and recorded as "not created by the service"; a letter that leads somewhere else is never touched.</para>
/// <para><b>What is removed.</b> Only definitions the service created, with the exact target it recorded:
/// on request, when the caller's connection ends, when the service stops - and nothing while a session is
/// ending (Windows takes its namespace away by itself).</para>
/// <para>Thread-safe.</para>
/// </remarks>
public sealed partial class SessionLetterMapper
{
    private readonly ISessionApi _api;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly List<Definition> _definitions = [];

    /// <summary>Creates the mapper.</summary>
    /// <param name="api">The session functions.</param>
    /// <param name="logger">The logger.</param>
    public SessionLetterMapper(ISessionApi api, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(logger);
        _api = api;
        _logger = logger;
    }

    /// <summary>The number of definitions the service created that still exist.</summary>
    public int DefinitionCount
    {
        get
        {
            lock (_gate)
            {
                return _definitions.Count;
            }
        }
    }

    /// <summary>Tells whether a device path names a volume of the file-system driver (<c>\Device\Volume{GUID}</c>, with or without a network name after it).</summary>
    /// <param name="devicePath">The path.</param>
    /// <returns><see langword="true"/> for such a path.</returns>
    public static bool IsDriverVolume(string? devicePath) => devicePath is not null && VolumePattern().IsMatch(devicePath);

    /// <summary>Carries out a mapping request of a caller.</summary>
    /// <param name="caller">The caller as the connection identified it.</param>
    /// <param name="connectionId">The caller's connection; its definitions are removed when it ends.</param>
    /// <param name="request">The request.</param>
    /// <returns>The answer.</returns>
    public SessionMapResult Map(ServiceCaller caller, Guid connectionId, SessionMapRequest request)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        char letter = char.ToUpperInvariant(request.Letter);
        if (letter is < 'A' or > 'Z')
        {
            return Failed(MountErrorKind.InvalidMountPoint, "Not a drive letter.");
        }

        if (!IsDriverVolume(request.DevicePath))
        {
            return Failed(MountErrorKind.InvalidOptions, "The device path does not name a volume of the file-system driver.");
        }

        IReadOnlyList<ILogonSessionToken> tokens = _api.GetUserTokens(caller.SessionId);
        try
        {
            ILogonSessionToken? own = tokens.FirstOrDefault(token => token.LogonId == caller.LogonId
                && string.Equals(token.UserSid, caller.UserSid, StringComparison.OrdinalIgnoreCase));
            if (own is null)
            {
                return Failed(MountErrorKind.AccessDenied, "The caller's logon session is not one of the signed-in user's sessions.");
            }

            string? ownTarget = _api.QueryDosDevice(own, letter);
            if (!string.Equals(ownTarget, request.DevicePath, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(MountErrorKind.AccessDenied, "In the caller's own logon session the letter does not lead to that volume.");
            }

            var mappings = new List<SessionMapping>();
            if (!request.Options.IncludeLinkedLogonSession)
            {
                return new SessionMapResult { Mappings = mappings };
            }

            foreach (ILogonSessionToken token in tokens)
            {
                if (token.LogonId == caller.LogonId
                    || !string.Equals(token.UserSid, caller.UserSid, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                mappings.Add(MapOne(token, caller, connectionId, request.DriveId, letter, request.DevicePath, request.Options.AcceptExistingMapping));
            }

            return new SessionMapResult { Mappings = mappings };
        }
        finally
        {
            foreach (ILogonSessionToken token in tokens)
            {
                token.Dispose();
            }
        }
    }

    /// <summary>Removes the definitions the service made for a caller's drive letter.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="driveId">The drive.</param>
    /// <param name="letter">The letter.</param>
    /// <returns>One entry per definition removed or attempted.</returns>
    public SessionMapResult Unmap(ServiceCaller caller, Guid driveId, char letter)
    {
        ArgumentNullException.ThrowIfNull(caller);
        char upper = char.ToUpperInvariant(letter);
        List<Definition> selected;
        lock (_gate)
        {
            selected = [.. _definitions.Where(definition => definition.DriveId == driveId && definition.Letter == upper
                && definition.WindowsSessionId == caller.SessionId
                && string.Equals(definition.UserSid, caller.UserSid, StringComparison.OrdinalIgnoreCase))];
        }

        return new SessionMapResult { Mappings = Remove(selected) };
    }

    /// <summary>Removes every definition made for a connection that ended.</summary>
    /// <param name="connectionId">The connection.</param>
    /// <returns>The number of definitions removed.</returns>
    public int ReleaseConnection(Guid connectionId)
    {
        List<Definition> selected;
        lock (_gate)
        {
            selected = [.. _definitions.Where(definition => definition.ConnectionId == connectionId)];
        }

        return Remove(selected).Count(mapping => mapping.Succeeded);
    }

    /// <summary>Forgets the definitions of a Windows session that is ending; nothing is removed, Windows discards the namespace itself.</summary>
    /// <param name="windowsSessionId">The session.</param>
    /// <returns>The number of definitions forgotten.</returns>
    public int ForgetSession(int windowsSessionId)
    {
        lock (_gate)
        {
            return _definitions.RemoveAll(definition => definition.WindowsSessionId == windowsSessionId);
        }
    }

    /// <summary>Removes every definition the service made (service stop); with <paramref name="systemShuttingDown"/> they are only forgotten.</summary>
    /// <param name="systemShuttingDown">True while Windows shuts down: the namespaces vanish anyway.</param>
    /// <returns>The number of definitions removed.</returns>
    public int ReleaseAll(bool systemShuttingDown)
    {
        List<Definition> selected;
        lock (_gate)
        {
            selected = [.. _definitions];
            if (systemShuttingDown)
            {
                _definitions.Clear();
                return 0;
            }
        }

        return Remove(selected).Count(mapping => mapping.Succeeded);
    }

    private SessionMapping MapOne(
        ILogonSessionToken token, ServiceCaller caller, Guid connectionId, Guid driveId, char letter, string devicePath, bool acceptExisting)
    {
        string? current = _api.QueryDosDevice(token, letter);
        if (current is not null)
        {
            bool same = string.Equals(current, devicePath, StringComparison.OrdinalIgnoreCase);
            if (same && acceptExisting)
            {
                return new SessionMapping { Kind = LogonSessionKind.Linked, WindowsSessionId = caller.SessionId, Succeeded = true, AlreadyPresent = true };
            }

            _logger.LogInformation("Letter {Letter}: is already used in the linked logon session; it is left alone.", letter);
            return new SessionMapping
            {
                Kind = LogonSessionKind.Linked,
                WindowsSessionId = caller.SessionId,
                Succeeded = false,
                Win32Error = Interop.NativeMethods.ErrorAlreadyExists,
            };
        }

        int error = _api.DefineDosDevice(token, letter, devicePath, remove: false);
        if (error != 0)
        {
            _logger.LogWarning("Letter {Letter}: could not be defined in the linked logon session (error {Error}).", letter, error);
            return new SessionMapping { Kind = LogonSessionKind.Linked, WindowsSessionId = caller.SessionId, Succeeded = false, Win32Error = error };
        }

        lock (_gate)
        {
            _definitions.Add(new Definition(connectionId, driveId, caller.UserSid, caller.SessionId, token.LogonId, letter, devicePath));
        }

        _logger.LogInformation("Letter {Letter}: was defined in the linked logon session of session {Session}.", letter, caller.SessionId);
        return new SessionMapping { Kind = LogonSessionKind.Linked, WindowsSessionId = caller.SessionId, Succeeded = true };
    }

    private List<SessionMapping> Remove(IReadOnlyList<Definition> definitions)
    {
        var results = new List<SessionMapping>(definitions.Count);
        foreach (IGrouping<int, Definition> bySession in definitions.GroupBy(definition => definition.WindowsSessionId))
        {
            IReadOnlyList<ILogonSessionToken> tokens = _api.GetUserTokens(bySession.Key);
            try
            {
                foreach (Definition definition in bySession)
                {
                    ILogonSessionToken? token = tokens.FirstOrDefault(candidate => candidate.LogonId == definition.LogonId);
                    int? error = null;
                    if (token is not null)
                    {
                        // Only a definition that still leads to the recorded target is removed (exact match).
                        int result = _api.DefineDosDevice(token, definition.Letter, definition.Target, remove: true);
                        error = result == 0 ? null : result;
                        if (error is not null)
                        {
                            _logger.LogWarning("Letter {Letter}: could not be removed from the linked logon session (error {Error}).", definition.Letter, error);
                        }
                    }

                    lock (_gate)
                    {
                        _definitions.Remove(definition);
                    }

                    // A logon session that no longer exists took its letters with it.
                    results.Add(new SessionMapping
                    {
                        Kind = LogonSessionKind.Linked,
                        WindowsSessionId = definition.WindowsSessionId,
                        Succeeded = error is null,
                        Win32Error = error,
                    });
                }
            }
            finally
            {
                foreach (ILogonSessionToken token in tokens)
                {
                    token.Dispose();
                }
            }
        }

        return results;
    }

    private static SessionMapResult Failed(MountErrorKind kind, string message) =>
        new() { Error = new MountError { Kind = kind, Message = message } };

    [GeneratedRegex(@"^\\Device\\Volume\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}(\\[^\\]+\\[^\\]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VolumePattern();

    private sealed record Definition(Guid ConnectionId, Guid DriveId, string UserSid, int WindowsSessionId, long LogonId, char Letter, string Target);
}
