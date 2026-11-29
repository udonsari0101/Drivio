using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.SasLsaf.Configuration;
using Drivio.Providers.WebDav;

namespace Drivio.Providers.SasLsaf.Composition;

/// <summary>Logger categories of the composed WebDAV side start with this family's key.</summary>
internal sealed class PrefixedLoggerFactory(ILoggerFactory inner, string prefix) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => inner.CreateLogger(prefix + categoryName);

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose()
    {
        // The factory belongs to the engine; nothing of it is owned here.
    }
}

/// <summary>
/// Builds the WebDAV provider that serves a drive's file access, through the WebDAV package's composition
/// entry point (<see cref="WebDavProviderFactory.CreateComposed"/>). The REST side reaches the same server
/// with the same account and the same accepted certificates through the composed provider's
/// <see cref="IComposedWebDavProvider.Connection"/>.
/// </summary>
internal static class WebDavComposition
{
    /// <summary>
    /// The capabilities the repository interface adds; the WebDAV side never reports them itself.
    /// </summary>
    public const ProviderCapabilities RestCapabilities = ProviderCapabilities.Revisions | ProviderCapabilities.CheckOut;

    /// <summary>
    /// The context of the WebDAV side: the drive's own context - descriptor, settings, secrets, proxy, time
    /// limits, addresses, prompt channel and settings sink - with a logger factory whose categories start with
    /// this family's key.
    /// </summary>
    public static ProviderContext CreateContext(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new ProviderContext
        {
            DriveId = context.DriveId,
            Descriptor = context.Descriptor,
            Settings = context.Settings,
            Secrets = context.Secrets,
            LoggerFactory = new PrefixedLoggerFactory(context.LoggerFactory, SasLsafLog.Category + "."),
            Proxy = context.Proxy,
            Timeouts = context.Timeouts,
            UserAgent = context.UserAgent,
            Application = context.Application,
            Prompt = context.Prompt,
            LearnedSettings = context.LearnedSettings,
            ReadOnly = context.ReadOnly,
            Clock = context.Clock,
            AddressOrder = context.AddressOrder,
        };
    }

    /// <summary>
    /// The composition: this family in <see cref="ProviderInfo"/>, the area's collection with the configured
    /// folder as the root (decoded, so that the WebDAV side addresses exactly the folder the REST side
    /// addresses), and without the capabilities only the REST side has.
    /// </summary>
    public static WebDavCompositionOptions Options(LsafSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new WebDavCompositionOptions
        {
            Family = ProviderFamilies.SasLsaf,
            RootPath = settings.DavRootPath,
            WithheldCapabilities = RestCapabilities,
        };
    }
}
