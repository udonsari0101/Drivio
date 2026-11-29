using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The engine's notice source: numbers every notice, keeps the most recent ones, raises them in order and
/// suppresses repetitions of a lasting condition until the condition ends or the user acknowledged it.
/// </summary>
internal sealed class NotificationCenter : INotificationSource, Drivio.Engine.Platform.IEngineNoticeSink
{
    private readonly object _gate = new();
    private readonly Queue<EngineNotice> _history = new();
    private readonly Dictionary<string, long> _activeRepeatKeys = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private long _sequence;

    public NotificationCenter(TimeProvider time, ILogger<NotificationCenter> logger)
    {
        _time = time;
        _logger = logger;
    }

    public event EventHandler<EngineEventArgs<EngineNotice>>? NoticeRaised;

    /// <summary>The number of notices raised so far.</summary>
    public long LastSequence
    {
        get
        {
            lock (_gate)
            {
                return _sequence;
            }
        }
    }

    public ValueTask<IReadOnlyList<EngineNotice>> GetRecentAsync(long afterSequence, int maxCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int limit = maxCount < 1 ? INotificationSource.HistoryLength : maxCount;
        lock (_gate)
        {
            List<EngineNotice> matching = [.. _history.Where(notice => notice.Sequence > afterSequence)];
            if (matching.Count > limit)
            {
                matching.RemoveRange(0, matching.Count - limit);
            }

            return ValueTask.FromResult<IReadOnlyList<EngineNotice>>(matching);
        }
    }

    public ValueTask<EngineResult> AcknowledgeAsync(string repeatKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repeatKey);
        cancellationToken.ThrowIfCancellationRequested();
        ClearRepeat(repeatKey);
        return ValueTask.FromResult(EngineResult.Success);
    }

    /// <summary>Raises a notice of one of the engine's own kinds.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="driveId">The drive concerned.</param>
    /// <param name="arguments">The placeholders of the text, as key / value pairs.</param>
    /// <param name="error">The failure the kind carries, when it carries one.</param>
    /// <param name="repeatKey">The key under which repetitions are suppressed; <see langword="null"/> for none.</param>
    /// <param name="path">The path concerned.</param>
    /// <returns>The notice, or <see langword="null"/> when it was suppressed as a repetition.</returns>
    public EngineNotice? Raise(
        EngineNoticeKind kind,
        Guid? driveId = null,
        IReadOnlyDictionary<string, string>? arguments = null,
        EngineError? error = null,
        string? repeatKey = null,
        string? path = null)
    {
        return RaiseCore(sequence =>
        {
            EngineNotice notice = EngineNotice.Create(kind, sequence, _time.GetUtcNow(), driveId) with
            {
                Arguments = arguments is null ? FrozenDictionary<string, string>.Empty : arguments.ToFrozenDictionary(StringComparer.Ordinal),
                Error = error,
                RepeatKey = repeatKey,
                Path = path,
                Actions = error is null ? NotificationActions.None : ToActions(error),
            };
            return notice;
        });
    }

    /// <summary>Raises a notice another service of the engine asked for.</summary>
    public void Raise(Drivio.Engine.Platform.EngineNoticeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            RaiseCore(sequence => request.ToNotice(sequence, _time.GetUtcNow()));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A notice of kind {Kind} could not be raised.", request.Kind);
        }
    }

    /// <summary>Forwards a notification of a drive's file system.</summary>
    public EngineNotice? RaiseVolume(EngineNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        EngineNotice? notice = RaiseCore(sequence => EngineNotice.FromVolume(notification, sequence));

        // A condition that ended releases the repeat key of its beginning.
        if (notification.Kind == EngineNotificationKind.ConnectionRestored && notification.DriveId is { } driveId)
        {
            ClearRepeat(EngineNotification.GetMessageKey(EngineNotificationKind.ConnectionLost) + ":" + driveId.ToString("D"));
            ClearRepeat(EngineNotice.GetMessageKey(EngineNoticeKind.DriveReconnecting) + ":" + driveId.ToString("D"));
        }

        return notice;
    }

    /// <summary>Raises a failure that belongs to no request.</summary>
    public EngineNotice? RaiseError(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return RaiseCore(sequence => EngineNotice.FromError(error, sequence, _time.GetUtcNow()));
    }

    /// <summary>Ends a lasting condition: the next notice with the key is shown again.</summary>
    public void ClearRepeat(string repeatKey)
    {
        lock (_gate)
        {
            _activeRepeatKeys.Remove(repeatKey);
        }
    }

    /// <summary>Ends every lasting condition of one drive (it connected or disconnected).</summary>
    public void ClearRepeatsForDrive(Guid driveId)
    {
        string suffix = ":" + driveId.ToString("D");
        lock (_gate)
        {
            foreach (string key in _activeRepeatKeys.Keys.Where(key => key.EndsWith(suffix, StringComparison.Ordinal)).ToList())
            {
                _activeRepeatKeys.Remove(key);
            }
        }
    }

    /// <summary>The repeat key the engine uses for a lasting condition of one drive.</summary>
    public static string DriveRepeatKey(EngineNoticeKind kind, Guid driveId) =>
        EngineNotice.GetMessageKey(kind) + ":" + driveId.ToString("D");

    private EngineNotice? RaiseCore(Func<long, EngineNotice> build)
    {
        EngineNotice notice;
        EventHandler<EngineEventArgs<EngineNotice>>? handler;
        lock (_gate)
        {
            notice = build(_sequence + 1);
            if (notice.RepeatKey is { } key && _activeRepeatKeys.ContainsKey(key))
            {
                _logger.LogDebug("Notice {Key} suppressed: its condition is still reported.", notice.MessageKey);
                return null;
            }

            _sequence = notice.Sequence;
            if (notice.RepeatKey is { } repeat)
            {
                _activeRepeatKeys[repeat] = notice.Sequence;
            }

            _history.Enqueue(notice);
            while (_history.Count > INotificationSource.HistoryLength)
            {
                _history.Dequeue();
            }

            handler = NoticeRaised;

            // Raised inside the lock so that every handler sees the notices in sequence order.
            Invoke(handler, notice);
        }

        _logger.LogDebug("Notice {Sequence} {Kind} ({Key}) raised.", notice.Sequence, notice.Kind, notice.MessageKey);
        return notice;
    }

    private void Invoke(EventHandler<EngineEventArgs<EngineNotice>>? handler, EngineNotice notice)
    {
        if (handler is null)
        {
            return;
        }

        var args = new EngineEventArgs<EngineNotice>(notice);
        foreach (EventHandler<EngineEventArgs<EngineNotice>> single in handler.GetInvocationList().Cast<EventHandler<EngineEventArgs<EngineNotice>>>())
        {
            try
            {
                single(this, args);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "A notice handler failed.");
            }
        }
    }

    private static NotificationActions ToActions(EngineError error)
    {
        ErrorActions actions = error.GetSuggestedActions();
        NotificationActions result = NotificationActions.None;
        if ((actions & ErrorActions.SignIn) != 0)
        {
            result |= NotificationActions.SignIn;
        }

        if ((actions & ErrorActions.Retry) != 0)
        {
            result |= NotificationActions.Reconnect;
        }

        if ((actions & ErrorActions.OpenCacheSettings) != 0)
        {
            result |= NotificationActions.OpenCacheSettings;
        }

        if ((actions & ErrorActions.FixDriver) != 0)
        {
            result |= NotificationActions.FixDriver;
        }

        return result;
    }
}
