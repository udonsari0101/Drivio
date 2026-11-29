using System.Globalization;
using System.Text.Json.Serialization;

namespace Drivio.Core.Hosting;

/// <summary>
/// The rule that names everything the processes of one Windows user find each other by: the single-instance
/// objects and the pipes. Pure.
/// </summary>
/// <remarks>
/// <para><b>Scope.</b> One user interface and one engine exist per Windows user, per Windows session and per
/// instance name. The Windows session is part of the scope because an engine owns drive letters, and drive
/// letters belong to a logon session: an engine of another session could not give this session its drives.
/// The instance name is empty for the installed product; development and test runs pass one
/// (<c>--instance</c>) to stay apart from it.</para>
/// <para><b>Names.</b> With <c>&lt;sid&gt;</c> the user's security identifier in its text form,
/// <c>&lt;session&gt;</c> the decimal Windows session id and <c>[.&lt;instance&gt;]</c> present only for a
/// named instance:</para>
/// <code>
/// Local\Drivio.App.&lt;sid&gt;[.&lt;instance&gt;]                      single-instance object of the user interface
/// Local\Drivio.Host.&lt;sid&gt;[.&lt;instance&gt;]                     single-instance object of the engine
/// Drivio.App.&lt;sid&gt;.&lt;session&gt;[.&lt;instance&gt;].activate      pipe a second launch hands its request to
/// Drivio.Control.&lt;sid&gt;.&lt;session&gt;[.&lt;instance&gt;]           control pipe of the engine
/// Drivio.Shell.&lt;driveId&gt;                                  per-drive pipe of the file-manager integration
/// Drivio.Service                                            pipe of the optional machine-wide service
/// </code>
/// <para>Kernel object names with the <c>Local\</c> prefix are private to a Windows session, so they do not
/// repeat the session id; pipe names are machine-wide, so they do. Pipe names are given without the
/// <c>\\.\pipe\</c> prefix. Every pipe except the service's is created for the current user only.</para>
/// </remarks>
public static class InstanceNames
{
    /// <summary>Longest accepted instance name.</summary>
    public const int MaxInstanceLength = 32;

    /// <summary>Longest pipe name the product uses or accepts, without the <c>\\.\pipe\</c> prefix.</summary>
    public const int MaxPipeNameLength = 200;

    /// <summary>The fixed name of the pipe of the optional machine-wide service.</summary>
    public const string ServicePipe = "Drivio.Service";

    /// <summary>The prefix of the per-drive pipes of the file-manager integration.</summary>
    public const string ShellPipePrefix = "Drivio.Shell.";

    /// <summary>Checks and normalises an instance name.</summary>
    /// <param name="instance">The name as given.</param>
    /// <returns>
    /// <see langword="null"/> for <see langword="null"/> or blank (the default instance) and for a name that
    /// is not acceptable; otherwise the trimmed name in lower case. Acceptable: 1 to
    /// <see cref="MaxInstanceLength"/> characters, each an ASCII letter, a digit, a hyphen or an underscore.
    /// </returns>
    public static string? NormalizeInstance(string? instance)
    {
        if (string.IsNullOrWhiteSpace(instance))
        {
            return null;
        }

        string trimmed = instance.Trim();
        if (trimmed.Length > MaxInstanceLength)
        {
            return null;
        }

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
            {
                return null;
            }
        }

        return trimmed.ToLowerInvariant();
    }

    /// <summary>Tells whether a text can be used as a pipe name.</summary>
    /// <param name="pipeName">The name without the <c>\\.\pipe\</c> prefix.</param>
    /// <returns><see langword="true"/> for 1 to <see cref="MaxPipeNameLength"/> characters without backslash, slash, colon or control characters.</returns>
    public static bool IsValidPipeName(string? pipeName)
    {
        if (string.IsNullOrEmpty(pipeName) || pipeName.Length > MaxPipeNameLength)
        {
            return false;
        }

        foreach (char c in pipeName)
        {
            if (c is '\\' or '/' or ':' || char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The name of the single-instance object of a process role.</summary>
    /// <param name="role">The role: <see cref="ProcessRole.App"/> or <see cref="ProcessRole.Host"/>.</param>
    /// <param name="userSid">The security identifier of the Windows user in text form; must not be <see langword="null"/> or empty.</param>
    /// <param name="instance">The instance name; <see langword="null"/> for the default instance.</param>
    /// <returns>The name, including the <c>Local\</c> prefix.</returns>
    /// <exception cref="ArgumentException"><paramref name="userSid"/> is <see langword="null"/> or empty, or contains a backslash.</exception>
    public static string GetInstanceObjectName(ProcessRole role, string userSid, string? instance = null)
    {
        CheckSid(userSid);
        return "Local\\Drivio." + GetRoleWord(role) + "." + userSid + InstanceSuffix(instance);
    }

    /// <summary>The name of the pipe through which a second launch of the user interface reaches the running one.</summary>
    /// <param name="userSid">The security identifier of the Windows user in text form; must not be <see langword="null"/> or empty.</param>
    /// <param name="sessionId">The Windows session id.</param>
    /// <param name="instance">The instance name; <see langword="null"/> for the default instance.</param>
    /// <returns>The pipe name without the <c>\\.\pipe\</c> prefix.</returns>
    /// <exception cref="ArgumentException"><paramref name="userSid"/> is <see langword="null"/> or empty, or contains a backslash.</exception>
    public static string GetActivationPipeName(string userSid, int sessionId, string? instance = null)
    {
        CheckSid(userSid);
        return string.Create(CultureInfo.InvariantCulture, $"Drivio.App.{userSid}.{sessionId}{InstanceSuffix(instance)}.activate");
    }

    /// <summary>The name of the engine's control pipe.</summary>
    /// <param name="userSid">The security identifier of the Windows user in text form; must not be <see langword="null"/> or empty.</param>
    /// <param name="sessionId">The Windows session id.</param>
    /// <param name="instance">The instance name; <see langword="null"/> for the default instance.</param>
    /// <returns>The pipe name without the <c>\\.\pipe\</c> prefix.</returns>
    /// <exception cref="ArgumentException"><paramref name="userSid"/> is <see langword="null"/> or empty, or contains a backslash.</exception>
    public static string GetControlPipeName(string userSid, int sessionId, string? instance = null)
    {
        CheckSid(userSid);
        return string.Create(CultureInfo.InvariantCulture, $"Drivio.Control.{userSid}.{sessionId}{InstanceSuffix(instance)}");
    }

    /// <summary>The name of a drive's pipe for the file-manager integration. The integration never builds this name itself: it reads it from the drive's marker file.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns><see cref="ShellPipePrefix"/> followed by the drive id in its 36-character lower-case hyphenated form.</returns>
    public static string GetShellPipeName(Guid driveId) => ShellPipePrefix + driveId.ToString("D");

    private static string GetRoleWord(ProcessRole role) => role switch
    {
        ProcessRole.App => "App",
        ProcessRole.Host => "Host",
        ProcessRole.Service => "Service",
        ProcessRole.ShellIntegration => "Shell",
        _ => "Tool",
    };

    private static string InstanceSuffix(string? instance)
    {
        string? normalized = NormalizeInstance(instance);
        return normalized is null ? string.Empty : "." + normalized;
    }

    private static void CheckSid(string userSid)
    {
        ArgumentException.ThrowIfNullOrEmpty(userSid);
        if (userSid.Contains('\\'))
        {
            throw new ArgumentException("A security identifier in text form is expected.", nameof(userSid));
        }
    }
}

/// <summary>Identifies the set of processes among which only one may be the primary instance.</summary>
/// <param name="Role">The process role: <see cref="ProcessRole.App"/> or <see cref="ProcessRole.Host"/>.</param>
/// <param name="UserSid">The security identifier of the Windows user in text form.</param>
/// <param name="SessionId">The Windows session id.</param>
/// <param name="Instance">The instance name, normalised; <see langword="null"/> for the default instance.</param>
public sealed record SingleInstanceScope(ProcessRole Role, string UserSid, int SessionId, string? Instance = null)
{
    /// <summary>The name of the scope's single-instance object (<see cref="InstanceNames.GetInstanceObjectName"/>).</summary>
    [JsonIgnore]
    public string ObjectName => InstanceNames.GetInstanceObjectName(Role, UserSid, Instance);

    /// <summary>The name of the scope's activation pipe (<see cref="InstanceNames.GetActivationPipeName"/>); meaningful for <see cref="ProcessRole.App"/>.</summary>
    [JsonIgnore]
    public string ActivationPipeName => InstanceNames.GetActivationPipeName(UserSid, SessionId, Instance);
}

/// <summary>What a second launch hands to the running instance.</summary>
/// <remarks>
/// The exchange on the activation pipe is one request and one answer, each framed like every pipe message of
/// the product: a 4-byte little-endian length followed by that many bytes of UTF-8 JSON (camel-case member
/// names). The request is this record; the answer is an <see cref="ActivationResponse"/>. Neither carries a
/// secret. The pipe is created for the current Windows user only.
/// </remarks>
public sealed record ActivationRequest
{
    /// <summary>The version of this exchange. Currently 1.</summary>
    public int Version { get; init; } = 1;

    /// <summary>The process id of the second launch; the running instance may be granted the right to take the foreground by it.</summary>
    public int ProcessId { get; init; }

    /// <summary>The command of the second launch; <see cref="AppCommand.None"/> for a plain launch, which is treated as <see cref="AppCommandKind.Show"/>.</summary>
    public AppCommand Command { get; init; } = AppCommand.None;

    /// <summary>True when the second launch was started with the background switch: the running instance then does not show its window for a plain launch.</summary>
    public bool Background { get; init; }

    /// <summary>The arguments of the second launch as written, for the log. Never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The working directory of the second launch; <see langword="null"/> when not relevant.</summary>
    public string? WorkingDirectory { get; init; }
}

/// <summary>What the running instance did with an activation request.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ActivationOutcome>))]
public enum ActivationOutcome
{
    /// <summary>The request was taken over; the command runs (or ran) in the running instance.</summary>
    Accepted = 0,

    /// <summary>The command was refused: the application is locked, the drive is unknown or ambiguous, or the command is not possible now.</summary>
    Refused = 1,

    /// <summary>The running instance speaks another version of the exchange.</summary>
    VersionMismatch = 2,

    /// <summary>The running instance is shutting down; the second launch may start as a new primary after a short wait.</summary>
    ShuttingDown = 3,
}

/// <summary>The answer of the running instance to an activation request.</summary>
public sealed record ActivationResponse
{
    /// <summary>What happened.</summary>
    public required ActivationOutcome Outcome { get; init; }

    /// <summary>The exit code the second launch ends with (<see cref="ExitCodes"/>).</summary>
    public int ExitCode { get; init; }

    /// <summary>String key of the reason for <see cref="ActivationOutcome.Refused"/> (a key of <see cref="HostingStringKeys.Activation"/>), for the console of the second launch; otherwise <see langword="null"/>. For the other outcomes the second launch uses <see cref="HostingStringKeys.ActivationMessage"/>.</summary>
    public string? MessageKey { get; init; }
}

/// <summary>Data of <see cref="ISingleInstance.Activated"/>.</summary>
public sealed class ActivationEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="request">The request of the second launch; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public ActivationEventArgs(ActivationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Request = request;
    }

    /// <summary>The request of the second launch.</summary>
    public ActivationRequest Request { get; }

    /// <summary>
    /// The answer for the second launch. A handler sets it before it returns; when no handler does, the
    /// answer is <see cref="ActivationOutcome.Accepted"/> with <see cref="ExitCodes.Success"/>.
    /// </summary>
    public ActivationResponse? Response { get; set; }
}

/// <summary>
/// The single-instance contract: among the processes of one <see cref="SingleInstanceScope"/> exactly one is
/// the primary instance; every later launch hands its request to the primary and exits.
/// </summary>
/// <remarks>
/// <para><b>Primary.</b> The first process that acquires the scope's single-instance object is the primary
/// (<see cref="IsPrimary"/>). It listens on the activation pipe (current user only) and raises
/// <see cref="Activated"/> for every request, on an arbitrary thread, one request at a time. A plain second
/// launch makes it show its main window in the foreground; a launch with a command makes it carry the
/// command out. The primary keeps the object until it is disposed or its process ends.</para>
/// <para><b>Secondary.</b> A process that is not the primary calls <see cref="ForwardAsync"/> once and exits
/// with the exit code of the answer. Before forwarding it grants the primary the right to take the
/// foreground. It never shows a window of its own.</para>
/// <para><b>Engine.</b> The engine executable uses the same object rule without an activation pipe: a second
/// engine of the same scope exits at once with <see cref="ExitCodes.AlreadyRunning"/>; clients reach the
/// first one through its control pipe.</para>
/// <para><b>Errors.</b> No member throws for a missing or unresponsive primary; that is reported in the
/// result. <see cref="ForwardAsync"/> throws <see cref="InvalidOperationException"/> when called by the
/// primary itself and <see cref="OperationCanceledException"/> when cancelled.</para>
/// </remarks>
public interface ISingleInstance : IAsyncDisposable
{
    /// <summary>The scope this object guards.</summary>
    SingleInstanceScope Scope { get; }

    /// <summary>True when this process is the primary instance of the scope. Fixed once the object exists.</summary>
    bool IsPrimary { get; }

    /// <summary>
    /// Raised in the primary for every request of a later launch. Raised on an arbitrary thread; requests are
    /// delivered one after the other in the order they arrive. A handler sets
    /// <see cref="ActivationEventArgs.Response"/> and returns quickly (it starts long work elsewhere); the
    /// second launch waits for the answer.
    /// </summary>
    event EventHandler<ActivationEventArgs>? Activated;

    /// <summary>Hands a request to the primary instance and waits for its answer.</summary>
    /// <param name="request">The request; must not be <see langword="null"/>.</param>
    /// <param name="timeout">How long to wait for the primary's answer. <see cref="DefaultForwardTimeout"/> is the usual value.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>
    /// The primary's answer; or <see langword="null"/> when no primary answered within
    /// <paramref name="timeout"/> (it hangs, or it ended in the meantime) - the caller then exits with
    /// <see cref="ExitCodes.InstanceNotResponding"/>.
    /// </returns>
    ValueTask<ActivationResponse?> ForwardAsync(ActivationRequest request, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>The usual time a second launch waits for the primary's answer: 5 seconds.</summary>
    static TimeSpan DefaultForwardTimeout => TimeSpan.FromSeconds(5);
}

/// <summary>Creates the single-instance object of a scope. Implemented over the operating system by the application; replaced in tests.</summary>
public interface ISingleInstanceProvider
{
    /// <summary>Acquires the scope's single-instance object, or finds that another process holds it.</summary>
    /// <param name="scope">The scope; must not be <see langword="null"/>.</param>
    /// <returns>The object; <see cref="ISingleInstance.IsPrimary"/> tells which case applies. Never <see langword="null"/>. Dispose it at exit.</returns>
    ISingleInstance Acquire(SingleInstanceScope scope);
}
