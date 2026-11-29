using Drivio.Core.Storage;

namespace Drivio.Core.Providers;

/// <summary>What a prompt is for; decides its wording, icon and whether it can be remembered.</summary>
public enum UserPromptKind
{
    /// <summary>A one-time or two-factor code (authenticator, code sent by the service, app-specific token).</summary>
    OneTimeCode = 0,

    /// <summary>The passphrase of a private key.</summary>
    Passphrase = 1,

    /// <summary>Account and secret at connect time, for drives with "sign in on every connection" or after stored credentials were rejected.</summary>
    Credentials = 2,

    /// <summary>Questions the server itself phrased (keyboard-interactive sign-in): the fields carry the server's own texts.</summary>
    ServerQuestions = 3,
}

/// <summary>An in-app prompt that collects one or more values from the user.</summary>
public sealed record UserPromptRequest
{
    /// <summary>What the prompt is for.</summary>
    public required UserPromptKind Kind { get; init; }

    /// <summary>
    /// The inputs, rendered like form fields. For <see cref="UserPromptKind.ServerQuestions"/> the caption of a
    /// field is the server's text in <see cref="UserPromptField.Label"/>; otherwise captions are string keys.
    /// Not empty.
    /// </summary>
    public required IReadOnlyList<UserPromptField> Fields { get; init; }

    /// <summary>String key of the title; <c>null</c> for the default title of <see cref="Kind"/>.</summary>
    public string? TitleKey { get; init; }

    /// <summary>String key of the explanation above the inputs; <c>null</c> for the default text of <see cref="Kind"/>.</summary>
    public string? MessageKey { get; init; }

    /// <summary>Instruction text sent by the server itself, shown as is below the explanation; <c>null</c> for none.</summary>
    public string? ServerMessage { get; init; }

    /// <summary>The server or account the prompt is about (host name, account name), for display; never a secret.</summary>
    public string? Subject { get; init; }

    /// <summary>One-based number of this attempt; greater than 1 means the previous answer was rejected and the prompt says so.</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>Whether the prompt offers "remember" (store the answer with the drive). Only for answers that stay valid, never for one-time codes.</summary>
    public bool AllowRemember { get; init; }
}

/// <summary>One input of a prompt.</summary>
public sealed record UserPromptField
{
    /// <summary>Key under which the answer is returned in <see cref="UserPromptResponse.Values"/>.</summary>
    public required string Key { get; init; }

    /// <summary>The control: <see cref="ProviderFieldKind.Text"/>, <see cref="ProviderFieldKind.Password"/> or <see cref="ProviderFieldKind.OneTimeCode"/>.</summary>
    public ProviderFieldKind Kind { get; init; } = ProviderFieldKind.Text;

    /// <summary>String key of the caption; <c>null</c> when <see cref="Label"/> carries the server's own text.</summary>
    public string? LabelKey { get; init; }

    /// <summary>Caption supplied by the server itself, shown as is.</summary>
    public string? Label { get; init; }

    /// <summary>Whether the input is masked and the answer treated as confidential.</summary>
    public bool IsSecret { get; init; }

    /// <summary>The text the input starts with (for example the stored account name); <c>null</c> for empty. Never a secret.</summary>
    public string? InitialValue { get; init; }

    /// <summary>Whether an empty answer is refused.</summary>
    public bool Required { get; init; } = true;
}

/// <summary>The user's answer to a prompt.</summary>
/// <param name="Values">The answers keyed by <see cref="UserPromptField.Key"/>; every field of the request is present, possibly empty.</param>
/// <param name="Remember">The user asked to store the answers with the drive; always <c>false</c> unless <see cref="UserPromptRequest.AllowRemember"/> was set.</param>
public sealed record UserPromptResponse(IReadOnlyDictionary<string, string> Values, bool Remember = false)
{
    /// <summary>The answer for the given field key, or <c>null</c> when it is missing or empty.</summary>
    public string? Get(string key) => Values.TryGetValue(key, out string? value) && value.Length > 0 ? value : null;

    /// <summary>Hides the answers.</summary>
    public override string ToString() => $"UserPromptResponse {{ Values = {Values.Count}, Remember = {Remember} }}";
}

/// <summary>The user's decision about a server that could not be verified automatically.</summary>
public enum TrustDecision
{
    /// <summary>Do not connect. The provider fails with <see cref="StorageErrorKind.UntrustedServer"/>.</summary>
    Reject = 0,

    /// <summary>Connect this time; ask again next time.</summary>
    AcceptOnce = 1,

    /// <summary>Connect and remember the fingerprint with the drive, so that the same key or certificate is accepted silently from now on.</summary>
    AcceptAndRemember = 2,
}

/// <summary>Why the host key of an SSH server needs a decision.</summary>
public enum HostKeyProblem
{
    /// <summary>No fingerprint is stored for this drive yet (first connection).</summary>
    Unknown = 0,

    /// <summary>The server presents a key that differs from the stored fingerprint. Shown as a warning.</summary>
    Changed = 1,
}

/// <summary>An SSH host key the user has to accept or reject.</summary>
public sealed record HostKeyPrompt
{
    /// <summary>Host name or address of the server.</summary>
    public required string Host { get; init; }

    /// <summary>TCP port of the server.</summary>
    public required int Port { get; init; }

    /// <summary>Why the decision is needed.</summary>
    public HostKeyProblem Problem { get; init; }

    /// <summary>Key algorithm as the server names it (for example <c>ssh-ed25519</c>).</summary>
    public required string Algorithm { get; init; }

    /// <summary>Key size in bits; <c>null</c> when unknown.</summary>
    public int? KeySizeBits { get; init; }

    /// <summary>SHA-256 fingerprint of the presented key, in the usual <c>SHA256:</c> Base64 form.</summary>
    public required string Sha256Fingerprint { get; init; }

    /// <summary>MD5 fingerprint of the presented key as colon-separated hex, for comparison with older documentation; <c>null</c> when not computed.</summary>
    public string? Md5Fingerprint { get; init; }

    /// <summary>The fingerprint stored with the drive, for <see cref="HostKeyProblem.Changed"/>; <c>null</c> otherwise.</summary>
    public string? StoredFingerprint { get; init; }
}

/// <summary>What is wrong with a server certificate. Flags combine.</summary>
[Flags]
public enum CertificateProblems
{
    /// <summary>Nothing (not used in a prompt).</summary>
    None = 0,

    /// <summary>The chain does not end in a trusted root (private authority or self-signed).</summary>
    UntrustedRoot = 1 << 0,

    /// <summary>The certificate does not name the host that was connected to.</summary>
    NameMismatch = 1 << 1,

    /// <summary>The certificate is expired or not yet valid.</summary>
    Expired = 1 << 2,

    /// <summary>The certificate was revoked, or its revocation state could not be checked.</summary>
    Revoked = 1 << 3,

    /// <summary>Another validation failure.</summary>
    Other = 1 << 4,
}

/// <summary>A TLS server certificate the user has to accept or reject.</summary>
public sealed record CertificatePrompt
{
    /// <summary>Host name that was connected to.</summary>
    public required string ServerName { get; init; }

    /// <summary>Why validation failed.</summary>
    public required CertificateProblems Problems { get; init; }

    /// <summary>Common name (or first subject alternative name) of the certificate.</summary>
    public string? CommonName { get; init; }

    /// <summary>Issuer of the certificate.</summary>
    public string? Issuer { get; init; }

    /// <summary>Signature hash algorithm (for example <c>sha256</c>).</summary>
    public string? HashAlgorithm { get; init; }

    /// <summary>Public-key algorithm and size (for example <c>RSA 2048</c>).</summary>
    public string? KeyAlgorithm { get; init; }

    /// <summary>SHA-256 thumbprint of the certificate as upper-case hex without separators. This is the value stored when the user accepts and remembers.</summary>
    public required string Thumbprint { get; init; }

    /// <summary>Start of validity (UTC).</summary>
    public DateTimeOffset? NotBefore { get; init; }

    /// <summary>End of validity (UTC).</summary>
    public DateTimeOffset? NotAfter { get; init; }
}

/// <summary>
/// In-app prompts a provider or factory may raise while signing in or connecting: a one-time or two-factor
/// code, a key passphrase, credentials, the server's own questions, and trust decisions for SSH host keys and
/// TLS certificates.
/// </summary>
/// <remarks>
/// <para>
/// A prompt is shown in the user's session by the application, whichever process the provider runs in.
/// Members may be called from any thread; several prompts for the same drive are shown one after the other.
/// The caller's cancellation token closes the prompt.
/// </para>
/// <para>
/// When no prompt can be shown (unattended reconnect, no desktop session, the application is locked) the
/// implementation fails with <see cref="StorageException"/> of kind <see cref="StorageErrorKind.InteractionRequired"/>.
/// Answers are never logged. Remembering is done by the caller: a provider stores a remembered secret through
/// <see cref="ISecretAccessor"/> and a remembered fingerprint through <see cref="ProviderContext.Remember"/>.
/// </para>
/// </remarks>
public interface IUserPrompt
{
    /// <summary>
    /// Asks the user for one or more values.
    /// </summary>
    /// <returns>The answers, or <c>null</c> when the user cancelled; the caller then fails with <see cref="StorageErrorKind.AuthenticationCanceled"/>.</returns>
    /// <param name="request">What to ask.</param>
    /// <param name="cancellationToken">Closes the prompt.</param>
    Task<UserPromptResponse?> PromptAsync(UserPromptRequest request, CancellationToken cancellationToken);

    /// <summary>Asks the user whether to trust an SSH host key. A closed prompt counts as <see cref="TrustDecision.Reject"/>.</summary>
    Task<TrustDecision> ConfirmHostKeyAsync(HostKeyPrompt prompt, CancellationToken cancellationToken);

    /// <summary>Asks the user whether to trust a TLS certificate that failed validation. A closed prompt counts as <see cref="TrustDecision.Reject"/>.</summary>
    Task<TrustDecision> ConfirmCertificateAsync(CertificatePrompt prompt, CancellationToken cancellationToken);
}
