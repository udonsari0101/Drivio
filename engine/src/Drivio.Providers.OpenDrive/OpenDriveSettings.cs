using System.Net;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// The settings of one drive (or of the form) as the provider uses them: the sign-in values of the form and
/// the network settings of the context.
/// </summary>
internal sealed record OpenDriveSettings
{
    public required string StorageKey { get; init; }

    /// <summary>The account's user name or e-mail address.</summary>
    public required string UserName { get; init; }

    /// <summary>The account password. Confidential: never logged, never part of a message.</summary>
    public required string Password { get; init; }

    public required TimeSpan ConnectTimeout { get; init; }

    /// <summary>Longest time one request may stay without progress.</summary>
    public required TimeSpan RequestTimeout { get; init; }

    public IWebProxy? Proxy { get; init; }

    public required string UserAgent { get; init; }

    /// <summary>Hides the password.</summary>
    public override string ToString() => $"OpenDriveSettings {{ StorageKey = {StorageKey} }}";

    /// <summary>Reads the settings of a context. Pure: no I/O.</summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> naming the field at fault (user name missing, a proxy
    /// that cannot carry HTTP), or <see cref="StorageErrorKind.AuthenticationRequired"/> when no password is stored.
    /// </exception>
    public static OpenDriveSettings Resolve(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string user = context.GetRequired(FieldKeys.UserName);
        string password = context.GetRequiredSecret(FieldKeys.Password);
        return new OpenDriveSettings
        {
            StorageKey = context.StorageKey,
            UserName = user,
            Password = password,
            ConnectTimeout = Positive(context.Timeouts.Connect, TimeSpan.FromSeconds(30)),
            RequestTimeout = Positive(ResolveRequestTimeout(context), TimeSpan.FromSeconds(100)),
            Proxy = ResolveProxy(context.Proxy),
            UserAgent = string.IsNullOrWhiteSpace(context.UserAgent) ? "Drivio" : context.UserAgent,
        };
    }

    private static TimeSpan ResolveRequestTimeout(ProviderContext context)
    {
        // A drive's own time-out field, where the form has one, wins over the context's default.
        int seconds = context.GetInt32(FieldKeys.TimeoutSeconds, 0);
        return seconds > 0 ? TimeSpan.FromSeconds(seconds) : context.Timeouts.Request;
    }

    private static TimeSpan Positive(TimeSpan value, TimeSpan fallback) =>
        value > TimeSpan.Zero || value == Timeout.InfiniteTimeSpan ? value : fallback;

    private static IWebProxy? ResolveProxy(ProviderProxy? proxy)
    {
        if (proxy is null)
        {
            return null;
        }

        return proxy.ToWebProxy()
            ?? throw new StorageException(
                StorageErrorKind.InvalidConfiguration,
                $"A {proxy.Kind} proxy cannot carry HTTP traffic; choose an HTTP or SOCKS proxy for this drive.")
            {
                SettingKey = SettingKeys.ProxyType,
            };
    }
}
