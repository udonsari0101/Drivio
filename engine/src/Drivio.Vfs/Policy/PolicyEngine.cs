using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Vfs.Monitoring;

namespace Drivio.Vfs.Policy;

/// <summary>Who is calling, resolved once per operation.</summary>
internal sealed record CallerInfo
{
    public static CallerInfo Engine { get; } = new() { Origin = OperationOrigin.Engine };

    public int ProcessId { get; init; }

    public OperationOrigin Origin { get; init; }

    public ProcessIdentity? Identity { get; init; }

    /// <summary>Full image path when known, else image name: what process patterns are matched against.</summary>
    public string? Image => Identity?.ImagePath ?? Identity?.ImageName;

    public string? ImageName => Identity?.ImageName ?? (Identity?.ImagePath is { } path ? Path.GetFileName(path) : null);

    /// <summary>True for the processes that draw thumbnails and previews for the file manager.</summary>
    public bool IsPreviewProcess => ImageName is { } name &&
        (name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
         || name.Equals("dllhost.exe", StringComparison.OrdinalIgnoreCase)
         || name.Equals("prevhost.exe", StringComparison.OrdinalIgnoreCase));

    public OperationContext ToContext() => new() { ProcessId = ProcessId, Origin = Origin, Process = Identity };
}

/// <summary>
/// Applies the drive's behaviour rules (<see cref="FilePolicySet"/>) and its process access policy
/// (<see cref="ProcessAccessPolicy"/>) to callers: resolves the calling process, caches access decisions per
/// process instance and access kind, merges concurrent questions about the same process into one prompt.
/// </summary>
/// <remarks>Thread-safe.</remarks>
internal sealed class PolicyEngine
{
    private readonly Guid _driveId;
    private readonly FilePolicySet _rules;
    private readonly IProcessResolver? _resolver;
    private readonly IProcessAccessPrompt? _prompt;
    private readonly ObserverHub _hub;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<(int Pid, long Start, ProcessAccessKind Kind), bool> _decisions = [];
    private readonly Dictionary<(int Pid, long Start, ProcessAccessKind Kind), Task<bool>> _questions = [];
    private readonly Dictionary<(int Pid, ProcessAccessKind Kind), DateTimeOffset> _lastDenialNotice = [];
    private ProcessAccessPolicy _access;
    private readonly List<ProcessAccessEntry> _extraGranted = [];
    private readonly List<ProcessAccessEntry> _extraDenied = [];

    public PolicyEngine(
        Guid driveId,
        FilePolicySet rules,
        ProcessAccessPolicy access,
        IProcessResolver? resolver,
        IProcessAccessPrompt? prompt,
        ObserverHub hub,
        TimeProvider time,
        ILogger logger)
    {
        _driveId = driveId;
        _rules = rules;
        _access = access;
        _resolver = resolver;
        _prompt = prompt;
        _hub = hub;
        _time = time;
        _logger = logger;
    }

    public FilePolicySet Rules => _rules;

    public ProcessAccessPolicy Access
    {
        get
        {
            lock (_gate)
                return _access;
        }
    }

    public CallerInfo Resolve(OperationContext context)
    {
        if (context.Origin == OperationOrigin.Engine && context.ProcessId == 0)
            return CallerInfo.Engine;

        ProcessIdentity? identity = context.Process;
        if (identity is null && context.ProcessId > 0 && _resolver is not null)
        {
            try
            {
                identity = _resolver.Resolve(context.ProcessId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The process resolver failed for process {ProcessId}.", context.ProcessId);
            }
        }

        return new CallerInfo { ProcessId = context.ProcessId, Origin = context.Origin, Identity = identity };
    }

    public FilePolicyDecision Evaluate(CallerInfo caller, string name, bool isDirectory, PolicyOperations operation) =>
        FilePolicyMatcher.Evaluate(_rules, new FilePolicyQuery
        {
            ProcessImage = caller.Image,
            Name = name,
            IsDirectory = isDirectory,
            Operation = operation,
            Origin = caller.Origin,
        });

    public void UpdateAccessPolicy(ProcessAccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        lock (_gate)
        {
            _access = policy;
            _decisions.Clear();
            _extraGranted.Clear();
            _extraDenied.Clear();
        }
    }

    /// <summary>Decides whether the caller may have the access; asks the user when the policy says so.</summary>
    /// <returns><see langword="true"/> when allowed.</returns>
    public async ValueTask<bool> CheckAccessAsync(CallerInfo caller, ProcessAccessKind kind, string? path, CancellationToken cancellationToken)
    {
        if (caller.Origin == OperationOrigin.Engine)
            return true;

        ProcessAccessPolicy policy;
        lock (_gate)
            policy = _access;
        if (!policy.Enabled)
            return true;

        var key = (caller.ProcessId, caller.Identity?.StartTime?.UtcTicks ?? 0, kind);
        Task<bool>? question;
        lock (_gate)
        {
            if (_decisions.TryGetValue(key, out bool cached))
                return cached || Deny(caller, kind, path);
            _questions.TryGetValue(key, out question);
        }

        if (question is null)
        {
            ProcessAccessVerdict verdict = EvaluateLocked(caller, kind);
            if (verdict != ProcessAccessVerdict.Ask)
            {
                bool allowed = verdict == ProcessAccessVerdict.Allowed;
                lock (_gate)
                    _decisions[key] = allowed;
                return allowed || Deny(caller, kind, path);
            }

            lock (_gate)
            {
                if (!_questions.TryGetValue(key, out question))
                {
                    question = AskAsync(caller, kind, path, key);
                    _questions[key] = question;
                }
            }
        }

        bool answer = await question.WaitAsync(cancellationToken).ConfigureAwait(false);
        return answer || Deny(caller, kind, path);
    }

    private ProcessAccessVerdict EvaluateLocked(CallerInfo caller, ProcessAccessKind kind)
    {
        ProcessAccessPolicy policy;
        lock (_gate)
        {
            policy = _access with
            {
                Granted = [.. _access.Granted, .. _extraGranted],
                Denied = [.. _access.Denied, .. _extraDenied],
            };
        }

        IReadOnlyList<ProcessIdentity>? ancestors = null;
        if (_resolver is not null && caller.ProcessId > 0 && (policy.Granted.Any(e => e.IncludeChildren) || policy.Denied.Any(e => e.IncludeChildren)))
        {
            try
            {
                ancestors = _resolver.GetAncestors(caller.ProcessId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The parent chain of process {ProcessId} could not be read.", caller.ProcessId);
            }
        }

        return ProcessAccessEvaluator.Evaluate(policy, caller.Identity, ancestors, kind);
    }

    private async Task<bool> AskAsync(CallerInfo caller, ProcessAccessKind kind, string? path, (int, long, ProcessAccessKind) key)
    {
        await Task.Yield();
        ProcessAccessDecision decision = ProcessAccessDecision.Refuse;
        try
        {
            if (_prompt is not null && caller.Identity is { } identity)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5), _time);
                decision = await _prompt.AskAsync(new ProcessAccessRequest
                {
                    DriveId = _driveId,
                    Process = identity,
                    Access = kind,
                    Path = path,
                    Timestamp = _time.GetUtcNow(),
                }, timeout.Token).ConfigureAwait(false) ?? ProcessAccessDecision.Refuse;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The access question for process {ProcessId} failed and is answered as a refusal.", caller.ProcessId);
            decision = ProcessAccessDecision.Refuse;
        }

        bool allowed = decision.Allow && (kind == ProcessAccessKind.Read ? decision.Read : decision.Write);
        lock (_gate)
        {
            _questions.Remove(key);
            if (decision.Allow)
            {
                // A grant covers exactly the kinds it names; the other kind is refused (a grant is read-only unless it says otherwise).
                _decisions[(key.Item1, key.Item2, ProcessAccessKind.Read)] = decision.Read;
                _decisions[(key.Item1, key.Item2, ProcessAccessKind.Write)] = decision.Write;
            }
            else
            {
                if (decision.Read)
                    _decisions[(key.Item1, key.Item2, ProcessAccessKind.Read)] = false;
                if (decision.Write)
                    _decisions[(key.Item1, key.Item2, ProcessAccessKind.Write)] = false;
            }

            _decisions[key] = allowed;

            if (!decision.OnlyThisProcess && caller.Identity is { } identity
                && (identity.ImageName is { Length: > 0 } || identity.ImagePath is { Length: > 0 }))
            {
                ProcessAccessEntry entry = decision.ToEntry(identity);
                (decision.Allow ? _extraGranted : _extraDenied).Add(entry);
            }
        }

        return allowed;
    }

    private bool Deny(CallerInfo caller, ProcessAccessKind kind, string? path)
    {
        DateTimeOffset now = _time.GetUtcNow();
        bool notify;
        lock (_gate)
        {
            var key = (caller.ProcessId, kind);
            notify = !_lastDenialNotice.TryGetValue(key, out DateTimeOffset last) || now - last > TimeSpan.FromMinutes(1);
            if (notify)
                _lastDenialNotice[key] = now;
        }

        if (notify)
        {
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.ProcessAccessDenied, _driveId, _time) with
            {
                ProcessId = caller.ProcessId,
                ProcessName = caller.ImageName,
                Path = path,
                Status = VfsStatus.AccessDenied,
                Actions = NotificationActions.ReviewProcessAccess,
            });
        }

        return false;
    }
}
