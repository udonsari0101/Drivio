using System.Collections.Frozen;
using Drivio.Core.Drives;
using Drivio.Core.Engine;

namespace Drivio.Engine.Platform;

/// <summary>
/// A notice a service of the engine wants raised: what it is about and its arguments. The engine's
/// notification source turns it into an <see cref="EngineNotice"/> with the next sequence number and the
/// current time (<see cref="ToNotice"/>) and delivers it to every client.
/// </summary>
public sealed record EngineNoticeRequest
{
    /// <summary>What the notice is about.</summary>
    public required EngineNoticeKind Kind { get; init; }

    /// <summary>The values for the placeholders of the text; keys are ordinal. Never <see langword="null"/>.</summary>
    public IReadOnlyDictionary<string, string> Arguments { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>The drive concerned; <see langword="null"/> for notices about the application as a whole.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The failure, for the kinds that carry one; otherwise <see langword="null"/>.</summary>
    public EngineError? Error { get; init; }

    /// <summary>The key under which repetitions of the same condition are one notice; <see langword="null"/> for notices that are always shown.</summary>
    public string? RepeatKey { get; init; }

    /// <summary>Builds the notice with the kind's default key, severity and presentation.</summary>
    /// <param name="sequence">The notice's position in the engine's stream.</param>
    /// <param name="timestampUtc">When it is raised.</param>
    /// <returns>The notice.</returns>
    public EngineNotice ToNotice(long sequence, DateTimeOffset timestampUtc) =>
        EngineNotice.Create(Kind, sequence, timestampUtc, DriveId) with
        {
            Arguments = Arguments,
            Error = Error,
            RepeatKey = RepeatKey,
        };

    /// <summary>Creates a request from argument pairs.</summary>
    /// <param name="kind">What the notice is about.</param>
    /// <param name="arguments">Argument key and value pairs; keys are dot-separated lower-case words, values invariant text.</param>
    /// <returns>The request.</returns>
    public static EngineNoticeRequest Create(EngineNoticeKind kind, params (string Key, string Value)[] arguments)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in arguments ?? [])
        {
            values[key] = value;
        }

        return new EngineNoticeRequest { Kind = kind, Arguments = values.ToFrozenDictionary(StringComparer.Ordinal) };
    }
}

/// <summary>
/// Where the services of this folder (settings, lock, export and import) hand the notices they raise. The
/// engine's notification source implements it; it numbers the notices and distributes them.
/// </summary>
/// <remarks>Implementations are thread-safe, never block and never throw.</remarks>
public interface IEngineNoticeSink
{
    /// <summary>Raises a notice.</summary>
    /// <param name="request">What to raise; must not be <see langword="null"/>.</param>
    void Raise(EngineNoticeRequest request);
}

/// <summary>A sink that drops every notice: for services used without a notification source.</summary>
public sealed class NullEngineNoticeSink : IEngineNoticeSink
{
    private NullEngineNoticeSink()
    {
    }

    /// <summary>The single instance.</summary>
    public static NullEngineNoticeSink Instance { get; } = new();

    /// <inheritdoc />
    public void Raise(EngineNoticeRequest request) => ArgumentNullException.ThrowIfNull(request);
}
