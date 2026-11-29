namespace Drivio.Core.FileSystem;

/// <summary>The kind of access a program wants on a restricted drive.</summary>
public enum ProcessAccessKind
{
    /// <summary>Opening items, listing folders and reading content.</summary>
    Read = 0,

    /// <summary>Creating, changing, renaming and deleting items.</summary>
    Write = 1,
}

/// <summary>What happens to a program that no list entry covers.</summary>
public enum ProcessAccessDefault
{
    /// <summary>It is allowed.</summary>
    Allow = 0,

    /// <summary>It is refused.</summary>
    Deny = 1,

    /// <summary>
    /// The user is asked (<see cref="IProcessAccessPrompt"/>); the program's request waits for the answer.
    /// Without a prompt, or when the question times out, the program is refused.
    /// </summary>
    Ask = 2,
}

/// <summary>The verdict of the access policy for one request.</summary>
public enum ProcessAccessVerdict
{
    /// <summary>Let the request through.</summary>
    Allowed = 0,

    /// <summary>Refuse the request with <see cref="VfsStatus.AccessDenied"/>.</summary>
    Denied = 1,

    /// <summary>Ask the user, then allow or refuse according to the answer.</summary>
    Ask = 2,
}

/// <summary>One entry of the granted or the denied list of a <see cref="ProcessAccessPolicy"/>.</summary>
/// <remarks>
/// An entry covers a calling process when <see cref="ProcessName"/> matches it and, if
/// <see cref="ProcessId"/> is set, the process id is equal too. With <see cref="IncludeChildren"/> the
/// entry also covers every process that has a covered process among its ancestors.
/// </remarks>
public sealed record ProcessAccessEntry
{
    /// <summary>
    /// The program: an image file name (<c>robocopy.exe</c>) or, with <see cref="IsFullPath"/>, a full
    /// image path. May contain the wildcards <c>*</c> and <c>?</c>
    /// (<see cref="FilePolicyMatcher.MatchesWildcard"/>); compared ignoring case.
    /// </summary>
    public required string ProcessName { get; init; }

    /// <summary>
    /// When set, the entry covers only the running process with this id (a grant "for this run only");
    /// such entries are not persisted. <see langword="null"/> (the default) covers every instance.
    /// </summary>
    public int? ProcessId { get; init; }

    /// <summary>True when the entry applies to <see cref="ProcessAccessKind.Read"/>. Default true.</summary>
    public bool Read { get; init; } = true;

    /// <summary>True when the entry applies to <see cref="ProcessAccessKind.Write"/>. Default true.</summary>
    public bool Write { get; init; } = true;

    /// <summary>True when processes started by a covered process, directly or indirectly, are covered as well. Default false.</summary>
    public bool IncludeChildren { get; init; }

    /// <summary>True when <see cref="ProcessName"/> is compared with the full image path instead of the file name. Default false.</summary>
    public bool IsFullPath { get; init; }
}

/// <summary>
/// Per-drive restriction of which programs may read and write: the protection against programs (scripts,
/// automation agents, anything unexpected) touching a drive the user did not open to them.
/// </summary>
/// <remarks>
/// <para>Evaluated by <see cref="ProcessAccessEvaluator"/> on every open, create, rename and delete that
/// arrives through the driver or the Explorer integration; the engine's own calls are exempt. The decision
/// for one process instance and one access kind is cached by the volume until the policy changes or the
/// process ends.</para>
/// <para>Order of evaluation: disabled policy allows everything; then the denied list; then the shortcuts;
/// then the granted list; then <see cref="Default"/>. So a denial always wins over a grant.</para>
/// </remarks>
public sealed record ProcessAccessPolicy
{
    /// <summary>When false (the default) the drive is unrestricted and nothing else in this record matters.</summary>
    public bool Enabled { get; init; }

    /// <summary>What happens to programs no entry covers. Default <see cref="ProcessAccessDefault.Ask"/>.</summary>
    public ProcessAccessDefault Default { get; init; } = ProcessAccessDefault.Ask;

    /// <summary>Programs that are allowed the access kinds their entry states. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ProcessAccessEntry> Granted { get; init; } = [];

    /// <summary>Programs that are refused the access kinds their entry states. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ProcessAccessEntry> Denied { get; init; } = [];

    /// <summary>
    /// When true, a caller whose program cannot be identified (no image name) is refused outright; when
    /// false (the default) it is treated according to <see cref="Default"/>.
    /// </summary>
    public bool DenyUnidentified { get; init; }

    /// <summary>Shortcut: the Windows file manager (<c>explorer.exe</c>) may read and write. Default true.</summary>
    public bool AllowFileManager { get; init; } = true;

    /// <summary>Shortcut: <c>xcopy.exe</c> may read and write. Default false.</summary>
    public bool AllowXcopy { get; init; }

    /// <summary>Shortcut: <c>robocopy.exe</c> may read and write. Default false.</summary>
    public bool AllowRobocopy { get; init; }

    /// <summary>The policy of an unrestricted drive.</summary>
    public static ProcessAccessPolicy Unrestricted { get; } = new();
}

/// <summary>
/// Evaluates a <see cref="ProcessAccessPolicy"/>. Pure: no state, no I/O, safe from any thread.
/// </summary>
public static class ProcessAccessEvaluator
{
    /// <summary>Decides whether a process may have the given access.</summary>
    /// <remarks>
    /// <list type="number">
    /// <item><description>Policy not enabled: <see cref="ProcessAccessVerdict.Allowed"/>.</description></item>
    /// <item><description><paramref name="process"/> is <see langword="null"/> or has neither image name nor image path:
    /// <see cref="ProcessAccessVerdict.Denied"/> when <see cref="ProcessAccessPolicy.DenyUnidentified"/> is set;
    /// otherwise no entry or shortcut can cover it itself (an entry may still cover it through an
    /// identified ancestor) and evaluation continues.</description></item>
    /// <item><description>An entry of <see cref="ProcessAccessPolicy.Denied"/> that applies to <paramref name="access"/> covers
    /// the process, or (with <see cref="ProcessAccessEntry.IncludeChildren"/>) one of its ancestors:
    /// <see cref="ProcessAccessVerdict.Denied"/>.</description></item>
    /// <item><description>A shortcut that is switched on names the process itself (not an ancestor):
    /// <see cref="ProcessAccessVerdict.Allowed"/>.</description></item>
    /// <item><description>An entry of <see cref="ProcessAccessPolicy.Granted"/> that applies to <paramref name="access"/>
    /// covers the process or, with children included, an ancestor: <see cref="ProcessAccessVerdict.Allowed"/>.</description></item>
    /// <item><description>Otherwise the verdict that corresponds to <see cref="ProcessAccessPolicy.Default"/>.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="policy">The policy; must not be <see langword="null"/>.</param>
    /// <param name="process">The calling process; <see langword="null"/> when it could not be identified at all.</param>
    /// <param name="ancestors">The caller's parent chain, nearest first (<see cref="IProcessResolver.GetAncestors"/>); <see langword="null"/> or empty when unknown.</param>
    /// <param name="access">The access wanted.</param>
    /// <returns>The verdict.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    public static ProcessAccessVerdict Evaluate(
        ProcessAccessPolicy policy,
        ProcessIdentity? process,
        IReadOnlyList<ProcessIdentity>? ancestors,
        ProcessAccessKind access)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (!policy.Enabled)
            return ProcessAccessVerdict.Allowed;

        bool identified = process?.ImageName is { Length: > 0 } || process?.ImagePath is { Length: > 0 };
        if (!identified && policy.DenyUnidentified)
            return ProcessAccessVerdict.Denied;

        if (IsCoveredByAny(policy.Denied, process, ancestors, access))
            return ProcessAccessVerdict.Denied;

        if (identified && IsShortcut(policy, process!))
            return ProcessAccessVerdict.Allowed;

        if (IsCoveredByAny(policy.Granted, process, ancestors, access))
            return ProcessAccessVerdict.Allowed;

        return policy.Default switch
        {
            ProcessAccessDefault.Allow => ProcessAccessVerdict.Allowed,
            ProcessAccessDefault.Deny => ProcessAccessVerdict.Denied,
            _ => ProcessAccessVerdict.Ask,
        };
    }

    /// <summary>
    /// Tells whether one entry covers one process instance, ignoring the access kind and
    /// <see cref="ProcessAccessEntry.IncludeChildren"/>.
    /// </summary>
    /// <param name="entry">The entry; must not be <see langword="null"/>.</param>
    /// <param name="process">The process; <see langword="null"/> is never covered.</param>
    /// <returns><see langword="true"/> when name (or path) and, if the entry has one, the process id match.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    public static bool Covers(ProcessAccessEntry entry, ProcessIdentity? process)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (process is null)
            return false;
        if (entry.ProcessId is { } id && id != process.ProcessId)
            return false;

        string? subject = entry.IsFullPath ? process.ImagePath : process.ImageName ?? GetFileName(process.ImagePath);
        if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(entry.ProcessName))
            return false;

        return FilePolicyMatcher.MatchesWildcard(entry.ProcessName, subject);
    }

    private static bool IsCoveredByAny(
        IReadOnlyList<ProcessAccessEntry> entries,
        ProcessIdentity? process,
        IReadOnlyList<ProcessIdentity>? ancestors,
        ProcessAccessKind access)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            ProcessAccessEntry entry = entries[i];
            bool applies = access == ProcessAccessKind.Read ? entry.Read : entry.Write;
            if (!applies)
                continue;

            if (Covers(entry, process))
                return true;

            if (entry.IncludeChildren && ancestors is not null)
            {
                for (int a = 0; a < ancestors.Count; a++)
                {
                    if (Covers(entry, ancestors[a]))
                        return true;
                }
            }
        }

        return false;
    }

    private static bool IsShortcut(ProcessAccessPolicy policy, ProcessIdentity process)
    {
        string? name = process.ImageName ?? GetFileName(process.ImagePath);
        if (string.IsNullOrEmpty(name))
            return false;

        const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
        return (policy.AllowFileManager && name.Equals("explorer.exe", IgnoreCase))
            || (policy.AllowXcopy && name.Equals("xcopy.exe", IgnoreCase))
            || (policy.AllowRobocopy && name.Equals("robocopy.exe", IgnoreCase));
    }

    private static string? GetFileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        int index = path.LastIndexOf('\\');
        return index < 0 ? path : path[(index + 1)..];
    }
}

/// <summary>A question to the user: may this program use this drive?</summary>
public sealed record ProcessAccessRequest
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The program asking.</summary>
    public required ProcessIdentity Process { get; init; }

    /// <summary>The access it wants.</summary>
    public required ProcessAccessKind Access { get; init; }

    /// <summary>The seam path of the item that triggered the question; <see langword="null"/> when not known.</summary>
    public string? Path { get; init; }

    /// <summary>When the request arrived.</summary>
    public DateTimeOffset Timestamp { get; init; }
}

/// <summary>The user's answer to a <see cref="ProcessAccessRequest"/>.</summary>
public sealed record ProcessAccessDecision
{
    /// <summary>True to allow, false to refuse.</summary>
    public required bool Allow { get; init; }

    /// <summary>Whether the answer covers reading. Default true.</summary>
    public bool Read { get; init; } = true;

    /// <summary>Whether the answer covers writing. Default false: a grant is read-only unless the user says otherwise.</summary>
    public bool Write { get; init; }

    /// <summary>
    /// True (the default) to apply the answer only to the running process instance; false to apply it to
    /// the program whenever it runs, in which case the engine stores it in the drive's policy.
    /// </summary>
    public bool OnlyThisProcess { get; init; } = true;

    /// <summary>True when processes started by the program are covered by the answer as well. Default false.</summary>
    public bool IncludeChildren { get; init; }

    /// <summary>The answer used when nobody answers in time or no prompt is available: refuse, this process only.</summary>
    public static ProcessAccessDecision Refuse { get; } = new() { Allow = false, Read = true, Write = true };

    /// <summary>
    /// Converts the answer into the list entry that records it.
    /// </summary>
    /// <param name="process">The program the answer is about; must not be <see langword="null"/> and must have an image name or path.</param>
    /// <returns>
    /// An entry for the granted list when <see cref="Allow"/> is true, for the denied list otherwise;
    /// bound to the process id when <see cref="OnlyThisProcess"/> is set; by full path when the path is known.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="process"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="process"/> has neither an image name nor a path.</exception>
    public ProcessAccessEntry ToEntry(ProcessIdentity process)
    {
        ArgumentNullException.ThrowIfNull(process);

        bool byPath = !string.IsNullOrEmpty(process.ImagePath);
        string? name = byPath ? process.ImagePath : process.ImageName;
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("The process has neither an image name nor an image path.", nameof(process));

        return new ProcessAccessEntry
        {
            ProcessName = name,
            IsFullPath = byPath,
            ProcessId = OnlyThisProcess ? process.ProcessId : null,
            Read = Read,
            Write = Write,
            IncludeChildren = IncludeChildren,
        };
    }
}

/// <summary>
/// Asks the user about a program that the access policy does not cover. Implemented by the engine (which
/// forwards the question to the UI) and handed to the volume.
/// </summary>
public interface IProcessAccessPrompt
{
    /// <summary>Asks the question and waits for the answer.</summary>
    /// <remarks>
    /// <para>The calling program's request is blocked while the question is open, so the implementation bounds
    /// the wait itself and answers <see cref="ProcessAccessDecision.Refuse"/> when the user does not react
    /// or no UI is connected. Concurrent questions about the same process instance and access kind are
    /// merged by the volume into one call. Thread-safe; must not throw - a failure is answered as a refusal.</para>
    /// <para><b>Answers "for every run".</b> When the answer applies beyond the running process (not only
    /// this process instance), the volume applies it in memory at once, for every later request of that
    /// program; it becomes part of the drive's stored policy only when the engine has saved it and calls
    /// <see cref="IVirtualVolumeSession.UpdateAccessPolicy"/> with the stored policy, which then replaces the
    /// in-memory answer. The engine is responsible for storing such an answer in the drive's definition.</para>
    /// </remarks>
    /// <param name="request">The question; never <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancelled when the waiting request was abandoned or the drive is disconnecting; the answer is then ignored.</param>
    /// <returns>The answer; never <see langword="null"/>.</returns>
    ValueTask<ProcessAccessDecision> AskAsync(ProcessAccessRequest request, CancellationToken cancellationToken);
}
