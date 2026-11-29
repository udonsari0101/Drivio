using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Providers;
using Drivio.Localization;

namespace Drivio.App.Shell.Help;

/// <summary>
/// Where Drivio's help lives (UIS-033, UIS-050, SET-015). The destination is optional: a screen shows its
/// Help button only when <see cref="TryGetTopic"/> finds a page for it, so a build without help shows none.
/// </summary>
/// <remarks>
/// No help address is fixed by the product, and the product contacts nothing but the configured storage and
/// its release feed; the help of this build is therefore local - pages installed next to the executables.
/// </remarks>
internal interface IHelpService
{
    /// <summary>Finds the help page of a topic.</summary>
    /// <param name="topic">The topic (<see cref="HelpTopics"/>).</param>
    /// <param name="destination">The page; <see langword="null"/> when there is none.</param>
    /// <returns><see langword="true"/> when the topic has a page.</returns>
    bool TryGetTopic(string topic, out string? destination);

    /// <summary>Opens the help page of a topic.</summary>
    /// <param name="topic">The topic.</param>
    /// <returns><see langword="true"/> when the page was handed to Windows.</returns>
    bool Open(string topic);
}

/// <summary>The help topics of the screens.</summary>
internal static class HelpTopics
{
    /// <summary>The main window and the drive list (the Drives tab without a page).</summary>
    public const string Index = "index";

    /// <summary>The add and edit form of a drive and its folder picker.</summary>
    public const string Drive = "drive";

    /// <summary>A contextual offline guide generated from one storage kind's catalog fields.</summary>
    public static string ForStorage(string storageKey) => "storage." + storageKey;

    /// <summary>The settings page.</summary>
    public const string Settings = "settings";

    /// <summary>The tools panel.</summary>
    public const string Tools = "tools";

    /// <summary>The process monitor.</summary>
    public const string Monitor = "monitor";

    /// <summary>The topic of a flyout page.</summary>
    /// <param name="kind">The flyout.</param>
    /// <returns>The topic.</returns>
    public static string ForFlyout(FlyoutKind kind) => kind switch
    {
        FlyoutKind.AddDrive or FlyoutKind.EditDrive or FlyoutKind.FolderPicker => Drive,
        FlyoutKind.Settings => Settings,
        FlyoutKind.Tools => Tools,
        _ => Monitor,
    };

    /// <summary>The topic of what the window shows: the visible page's, or the drive list's when no page is open.</summary>
    /// <param name="kind">The visible page's kind; <see langword="null"/> for the drive list.</param>
    /// <returns>The topic.</returns>
    public static string ForPage(FlyoutKind? kind) => kind is { } page ? ForFlyout(page) : Index;
}

/// <summary>A build without help: no screen shows a Help button.</summary>
internal sealed class NoHelpService : IHelpService
{
    /// <summary>The shared instance.</summary>
    public static NoHelpService Instance { get; } = new();

    /// <inheritdoc />
    public bool TryGetTopic(string topic, out string? destination)
    {
        destination = null;
        return false;
    }

    /// <inheritdoc />
    public bool Open(string topic) => false;
}

/// <summary>
/// The help pages installed with the product: <c>help\en</c> and <c>help\ko</c> next to the executables.
/// The selected interface culture chooses the folder at each request, including after a language change.
/// A missing translated topic falls back to its English page, then to the selected language's index page.
/// Without the folder there is no help. The pages are opened with the program Windows associates with them.
/// </summary>
/// <param name="helpFolder">The folder of the pages.</param>
/// <param name="logger">Logging; paths only at debug level.</param>
/// <param name="getCulture">The interface culture in force; when absent, the current UI culture.</param>
internal sealed class LocalHelpService(string helpFolder, ILogger logger, Func<CultureInfo>? getCulture = null, ILocalizer? localizer = null) : IHelpService
{
    /// <summary>The name of the folder of the help pages next to the executables.</summary>
    public const string FolderName = "help";

    /// <summary>The page of every topic without its own page.</summary>
    public const string IndexPage = "index.html";

    /// <summary>The help service of an installation.</summary>
    /// <param name="baseDirectory">The folder of the executables.</param>
    /// <param name="logger">Logging.</param>
    /// <param name="getCulture">The interface culture in force.</param>
    /// <returns>The service.</returns>
    public static LocalHelpService ForInstallation(string baseDirectory, ILogger logger, Func<CultureInfo>? getCulture = null, ILocalizer? localizer = null) =>
        new(Path.Combine(baseDirectory, FolderName), logger, getCulture, localizer);

    /// <inheritdoc />
    public bool TryGetTopic(string topic, out string? destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        destination = null;
        if (topic.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || topic.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (topic.StartsWith("storage.", StringComparison.Ordinal))
        {
            if (StorageCatalog.Find(topic["storage.".Length..]) is null)
                return false;
            topic = HelpTopics.Drive;
        }

        string language = string.Equals((getCulture?.Invoke() ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName,
            "ko", StringComparison.OrdinalIgnoreCase) ? "ko" : "en";
        string own = Path.Combine(helpFolder, language, topic + ".html");
        string englishOwn = Path.Combine(helpFolder, "en", topic + ".html");
        string index = Path.Combine(helpFolder, language, IndexPage);
        string englishIndex = Path.Combine(helpFolder, "en", IndexPage);
        destination = File.Exists(own) ? own
            : File.Exists(englishOwn) ? englishOwn
            : File.Exists(index) ? index
            : File.Exists(englishIndex) ? englishIndex
            : null;
        return destination is not null;
    }

    /// <inheritdoc />
    public bool Open(string topic)
    {
        if (!TryGetTopic(topic, out string? destination))
        {
            logger.LogInformation("No help page for the topic {Topic}.", topic);
            return false;
        }

        try
        {
            if (topic.StartsWith("storage.", StringComparison.Ordinal) && localizer is not null
                && StorageCatalog.Find(topic["storage.".Length..]) is { } descriptor)
            {
                destination = StorageGuide.Write(descriptor.Key, localizer);
            }

            using Process? process = Process.Start(new ProcessStartInfo(destination!) { UseShellExecute = true });
            logger.LogDebug("Opened the help page {Page}.", destination);
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The help page of the topic {Topic} could not be opened.", topic);
            return false;
        }
    }

    /// <summary>Builds a local help page from the provider's actual connection fields and their localized help.</summary>
    internal static string BuildStoragePage(ProviderDescriptor descriptor, ILocalizer text) => StorageGuide.Build(descriptor, text);
}
