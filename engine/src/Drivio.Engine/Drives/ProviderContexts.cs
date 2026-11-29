using System.Collections.Concurrent;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The secrets a form step works with: the values typed into the form first, then what is stored for the
/// drive. Writes (tokens of a sign-in, a rotated token during a test) go to an overlay that is committed to
/// the store only when the step succeeded and asks for it.
/// </summary>
internal sealed class DraftSecretAccessor : ISecretAccessor
{
    private readonly ConcurrentDictionary<string, string?> _overlay = new(StringComparer.Ordinal);
    private readonly ISecretAccessor? _stored;

    /// <param name="typed">The secrets typed into the form; a key with an empty value means "removed".</param>
    /// <param name="stored">The stored secrets of the drive or draft; <see langword="null"/> for none.</param>
    public DraftSecretAccessor(DriveSecrets typed, ISecretAccessor? stored)
    {
        ArgumentNullException.ThrowIfNull(typed);
        _stored = stored;
        foreach (KeyValuePair<string, string?> pair in typed.Values)
        {
            _overlay[pair.Key] = string.IsNullOrEmpty(pair.Value) ? null : pair.Value;
        }

        Typed = typed;
    }

    /// <summary>The typed values this accessor started with.</summary>
    public DriveSecrets Typed { get; }

    public string? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_overlay)
        {
            if (_overlay.TryGetValue(key, out string? value))
            {
                return value;
            }
        }

        return _stored?.Get(key);
    }

    public void Set(string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_overlay)
        {
            _overlay[key] = string.IsNullOrEmpty(value) ? null : value;
        }
    }

    /// <summary>
    /// Writes several keys at once (a token rotation): they land in the overlay together, so that a reader sees
    /// either none or all of them, and are committed with the step's other changes.
    /// </summary>
    public void SetMany(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        lock (_overlay)
        {
            foreach (KeyValuePair<string, string?> pair in values)
            {
                ArgumentNullException.ThrowIfNull(pair.Key);
            }

            foreach (KeyValuePair<string, string?> pair in values)
            {
                _overlay[pair.Key] = string.IsNullOrEmpty(pair.Value) ? null : pair.Value;
            }
        }
    }

    /// <summary>Everything typed or written, keyed for <see cref="ISecretStore.SetMany"/> (a <see langword="null"/> value removes).</summary>
    public IReadOnlyDictionary<string, string?> GetChanges()
    {
        lock (_overlay)
        {
            return new Dictionary<string, string?>(_overlay, StringComparer.Ordinal);
        }
    }
}

/// <summary>Builds provider contexts from drive definitions, the settings and the secret store.</summary>
internal static class ProviderContexts
{
    /// <summary>Creates a provider context for one drive.</summary>
    public static ProviderContext Create(
        EngineContext engine,
        DriveDefinition definition,
        ProviderDescriptor descriptor,
        ISecretAccessor secrets,
        EffectiveDriveOptions? effective,
        IUserPrompt? prompt,
        IProviderSettingsSink? learned,
        ProviderTimeouts? timeouts = null)
    {
        Drivio.Core.Settings.AppSettings settings = engine.CurrentSettings;
        ProviderProxy? proxy = DriveRuntimeMapper.ResolveProxy(
            definition, settings, engine.ApplicationSecrets, secrets, effective, GetTargetHost(definition));
        ProviderApplicationSettings? application = DriveRuntimeMapper.ResolveApplication(descriptor, settings, engine.Secrets);

        return new ProviderContext
        {
            DriveId = definition.Id,
            Descriptor = descriptor,
            Settings = definition.Settings,
            Secrets = secrets,
            LoggerFactory = engine.LoggerFactory,
            Proxy = proxy,
            Timeouts = timeouts ?? DriveRuntimeMapper.ToProviderTimeouts(definition, descriptor),
            UserAgent = "Drivio/" + engine.ProductVersion,
            Application = application,
            Prompt = prompt,
            LearnedSettings = learned,
            ReadOnly = effective?.IsReadOnly ?? definition.Behavior.ReadOnly,
            Clock = engine.Time,
            AddressOrder = DriveRuntimeMapper.GetAddressOrder(definition),
        };
    }

    /// <summary>The host a drive connects to, for the bypass rules of the application's proxy.</summary>
    public static string? GetTargetHost(DriveDefinition definition)
    {
        if (definition.GetSetting(FieldKeys.Host) is { } host)
        {
            return host;
        }

        return definition.GetSetting(FieldKeys.Endpoint) is { } endpoint && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            ? uri.Host
            : null;
    }
}
