using System.Collections.Concurrent;
using Drivio.Core.Providers;

namespace Drivio.Testing.Providers;

/// <summary>
/// An <see cref="IUserPrompt"/> that answers from a script instead of showing anything, and records what it
/// was asked. Thread-safe.
/// </summary>
public sealed class ScriptedUserPrompt : IUserPrompt
{
    private readonly ConcurrentQueue<UserPromptRequest> _requests = new();
    private readonly ConcurrentQueue<HostKeyPrompt> _hostKeys = new();
    private readonly ConcurrentQueue<CertificatePrompt> _certificates = new();

    /// <summary>
    /// Builds the answer to a value prompt; <see langword="null"/> from the function means "the user
    /// cancelled". Default: every field answered with its initial value or "answer".
    /// </summary>
    public Func<UserPromptRequest, UserPromptResponse?> Answer { get; set; } = DefaultAnswer;

    /// <summary>The decision for every host-key question. Default <see cref="TrustDecision.Reject"/>.</summary>
    public TrustDecision HostKeyDecision { get; set; } = TrustDecision.Reject;

    /// <summary>The decision for every certificate question. Default <see cref="TrustDecision.Reject"/>.</summary>
    public TrustDecision CertificateDecision { get; set; } = TrustDecision.Reject;

    /// <summary>The value prompts asked so far, oldest first.</summary>
    public IReadOnlyList<UserPromptRequest> Requests => [.. _requests];

    /// <summary>The host-key questions asked so far, oldest first.</summary>
    public IReadOnlyList<HostKeyPrompt> HostKeyQuestions => [.. _hostKeys];

    /// <summary>The certificate questions asked so far, oldest first.</summary>
    public IReadOnlyList<CertificatePrompt> CertificateQuestions => [.. _certificates];

    /// <summary>A prompt whose user always cancels.</summary>
    /// <returns>The prompt.</returns>
    public static ScriptedUserPrompt Cancelling() => new() { Answer = _ => null };

    /// <inheritdoc />
    public Task<UserPromptResponse?> PromptAsync(UserPromptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        _requests.Enqueue(request);
        return Task.FromResult(Answer(request));
    }

    /// <inheritdoc />
    public Task<TrustDecision> ConfirmHostKeyAsync(HostKeyPrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        cancellationToken.ThrowIfCancellationRequested();
        _hostKeys.Enqueue(prompt);
        return Task.FromResult(HostKeyDecision);
    }

    /// <inheritdoc />
    public Task<TrustDecision> ConfirmCertificateAsync(CertificatePrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        cancellationToken.ThrowIfCancellationRequested();
        _certificates.Enqueue(prompt);
        return Task.FromResult(CertificateDecision);
    }

    private static UserPromptResponse? DefaultAnswer(UserPromptRequest request)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (UserPromptField field in request.Fields)
        {
            values[field.Key] = field.InitialValue ?? "answer";
        }

        return new UserPromptResponse(values);
    }
}
