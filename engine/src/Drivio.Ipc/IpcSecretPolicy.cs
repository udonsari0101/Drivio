using System.Text.Json;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Core.Transfer;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc;

/// <summary>
/// The rule about secrets on every channel, as data that code and tests can check: secrets travel from a
/// client to the engine only, and only in the requests of a known set of methods.
/// </summary>
/// <remarks>
/// <para><b>The rule.</b></para>
/// <list type="number">
/// <item><description>A secret value - a password, a key, a token, a PIN, an answer to a prompt, a session
/// cookie - may appear only in the <b>request</b> payload of a method marked
/// <see cref="IpcMethodTraits.CarriesSecrets"/>, and only inside one of the types of
/// <see cref="SecretBearingTypes"/>.</description></item>
/// <item><description>No <b>response</b> and no <b>event</b> contains a secret. The engine never echoes a
/// secret it received, never returns a stored one, and reports what is stored as key names only. Settings
/// and drive definitions refer to secrets by key and contain none.</description></item>
/// <item><description>The frame of a request that may carry secrets is never written to a log, a trace or
/// a crash report; diagnostics name the method only (<see cref="RedactForLog"/>). Buffers that held such a
/// frame are cleared after use.</description></item>
/// <item><description>A server that forwards a request to another channel (the per-user engine to the
/// service) forwards the secrets with it under the same rule; the direction is still "towards the process
/// that owns the secret store".</description></item>
/// </list>
/// <para><b>Why it holds.</b> The pipes are open to the owning Windows user only, so the rule is not about
/// eavesdropping. It keeps secrets out of every process that does not need them, out of logs, and out of the
/// reach of a client that attaches while the application is locked.</para>
/// </remarks>
public static class IpcSecretPolicy
{
    /// <summary>
    /// The types whose instances can hold a secret value. Each hides its secret members in its text form.
    /// A payload type that is none of these and contains none of these holds no secret.
    /// </summary>
    public static IReadOnlyList<Type> SecretBearingTypes { get; } = Array.AsReadOnly(new[]
    {
        typeof(DriveSecrets),               // secret form fields of a drive; credentials for one connection
        typeof(SetApplicationSecretRequest), // one application-level secret
        typeof(CheckProxyRequest),           // a proxy password to try
        typeof(SetPinRequest),
        typeof(ChangePinRequest),
        typeof(RemovePinRequest),
        typeof(VerifyPinRequest),
        typeof(UnlockApplicationRequest),
        typeof(ExportOptions),               // the password that protects a bundle
        typeof(ImportOptions),               // the password of a protected bundle
        typeof(InteractionResponse),         // prompt answers, session cookies, callback parameters
        typeof(UserPromptResponse),
        typeof(EmbeddedBrowserResult),
        typeof(AuthCookie),
        typeof(ShareLinkRequest),            // the password of a new share link
        typeof(RevokeShareLinkRequest),      // some link identifiers contain the link's bearer token
    });

    /// <summary>The methods of every channel whose requests may carry secrets, in table order.</summary>
    public static IReadOnlyList<IpcMethod> SecretCarryingMethods { get; } = BuildSecretCarryingMethods();

    /// <summary>Tells whether the frame of an envelope must be kept out of logs.</summary>
    /// <param name="channel">The channel the envelope travels on.</param>
    /// <param name="envelope">The envelope; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for a request whose method is marked <see cref="IpcMethodTraits.CarriesSecrets"/>, and for a request whose method is not in the channel's table (it cannot be judged, so it is treated as confidential).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="envelope"/> is <see langword="null"/>.</exception>
    public static bool IsConfidential(IpcChannel channel, IpcEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Kind != IpcMessageKind.Request)
        {
            return false;
        }

        IpcMethod? method = FindMethod(channel, envelope.Method);
        return method is null || method.CarriesSecrets;
    }

    /// <summary>Returns the envelope in the form that may be logged.</summary>
    /// <param name="channel">The channel the envelope travels on.</param>
    /// <param name="envelope">The envelope; must not be <see langword="null"/>.</param>
    /// <returns>The same envelope when it is not confidential; otherwise a copy without payload.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="envelope"/> is <see langword="null"/>.</exception>
    public static IpcEnvelope RedactForLog(IpcChannel channel, IpcEnvelope envelope) =>
        IsConfidential(channel, envelope) ? envelope with { Payload = (JsonElement?)null } : envelope;

    /// <summary>Finds a method of a channel by its name on the wire.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="name">The name; compared ordinally.</param>
    /// <returns>The method, or <see langword="null"/> when the channel has none with that name.</returns>
    public static IpcMethod? FindMethod(IpcChannel channel, string? name) => channel switch
    {
        IpcChannel.Shell => ShellMethods.Find(name),
        IpcChannel.Service => ServiceMethods.Find(name),
        _ => ControlMethods.Find(name),
    };

    private static IReadOnlyList<IpcMethod> BuildSecretCarryingMethods()
    {
        var methods = new List<IpcMethod>();
        foreach (IpcMethod method in ControlMethods.All.Concat(ShellMethods.All).Concat(ServiceMethods.All))
        {
            if (method.CarriesSecrets)
            {
                methods.Add(method);
            }
        }

        return methods.AsReadOnly();
    }
}
