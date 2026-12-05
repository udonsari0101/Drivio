using Drivio.Core.Providers;
using Drivio.Providers.AzureStorage;
using Drivio.Providers.BackblazeB2;
using Drivio.Providers.Box;
using Drivio.Providers.DirectCloud;
using Drivio.Providers.Dropbox;
using Drivio.Providers.Filen;
using Drivio.Providers.Ftp;
using Drivio.Providers.GoogleCloudStorage;
using Drivio.Providers.GoogleDrive;
using Drivio.Providers.Koofr;
using Drivio.Providers.MailRuCloud;
using Drivio.Providers.Mega;
using Drivio.Providers.MicrosoftGraph;
using Drivio.Providers.OpenDrive;
using Drivio.Providers.PCloud;
using Drivio.Providers.Premiumize;
using Drivio.Providers.S3;
using Drivio.Providers.SasLsaf;
using Drivio.Providers.Sftp;
using Drivio.Providers.SugarSync;
using Drivio.Providers.Swift;
using Drivio.Providers.UlozTo;
using Drivio.Providers.WebDav;
using Drivio.Providers.YandexDisk;

namespace Drivio.Providers;

/// <summary>
/// One provider package of this build: the family it serves, whether it already contains a working
/// provider, and how its factory is created.
/// </summary>
/// <param name="Family">Key of the provider family (see <see cref="ProviderFamilies"/>).</param>
/// <param name="IsImplemented">
/// <c>true</c> when the package contains a working provider; <c>false</c> while its factory is a stub. The
/// value is the package's own marker, the constant <c>IsImplemented</c> of its factory class.
/// </param>
/// <param name="CreateFactory">Creates the factory of the package. Factories are stateless; one per process is enough.</param>
public sealed record ProviderPackage(string Family, bool IsImplemented, Func<IProviderFactory> CreateFactory);

/// <summary>
/// The composition root of the providers: the one place that references every provider package. The
/// process that hosts the engine builds its <see cref="ProviderRegistry"/> here; provider packages do not
/// register themselves and share no file with each other.
/// </summary>
/// <remarks>
/// A package whose factory is still a stub is listed in <see cref="Packages"/> but is not registered, so
/// the registry reports its family as not implemented and its storage kinds are not offered. Setting the
/// constant <c>IsImplemented</c> of a factory class to <c>true</c> is all it takes to register that
/// package; this file does not change. Pure: no I/O. Thread-safe.
/// </remarks>
public static class AllProviders
{
    /// <summary>
    /// Every provider package of this build, stubs included, in ordinal order of the family keys: one
    /// package for each provider family that has an implementable entry in the storage catalogue.
    /// </summary>
    public static IReadOnlyList<ProviderPackage> Packages { get; } = Array.AsReadOnly(new ProviderPackage[]
    {
        new(ProviderFamilies.AzureStorage, AzureStorageProviderFactory.IsImplemented, static () => new AzureStorageProviderFactory()),
        new(ProviderFamilies.BackblazeB2, BackblazeB2ProviderFactory.IsImplemented, static () => new BackblazeB2ProviderFactory()),
        new(ProviderFamilies.Box, BoxProviderFactory.IsImplemented, static () => new BoxProviderFactory()),
        new(ProviderFamilies.DirectCloud, DirectCloudProviderFactory.IsImplemented, static () => new DirectCloudProviderFactory()),
        new(ProviderFamilies.Dropbox, DropboxProviderFactory.IsImplemented, static () => new DropboxProviderFactory()),
        new(ProviderFamilies.Filen, FilenProviderFactory.IsImplemented, static () => new FilenProviderFactory()),
        new(ProviderFamilies.Ftp, FtpProviderFactory.IsImplemented, static () => new FtpProviderFactory()),
        new(ProviderFamilies.GoogleCloudStorage, GoogleCloudStorageProviderFactory.IsImplemented, static () => new GoogleCloudStorageProviderFactory()),
        new(ProviderFamilies.GoogleDrive, GoogleDriveProviderFactory.IsImplemented, static () => new GoogleDriveProviderFactory()),
        new(ProviderFamilies.Koofr, KoofrProviderFactory.IsImplemented, static () => new KoofrProviderFactory()),
        new(ProviderFamilies.MailRuCloud, MailRuCloudProviderFactory.IsImplemented, static () => new MailRuCloudProviderFactory()),
        new(ProviderFamilies.Mega, MegaProviderFactory.IsImplemented, static () => new MegaProviderFactory()),
        new(ProviderFamilies.MicrosoftGraph, MicrosoftGraphProviderFactory.IsImplemented, static () => new MicrosoftGraphProviderFactory()),
        new(ProviderFamilies.OpenDrive, OpenDriveProviderFactory.IsImplemented, static () => new OpenDriveProviderFactory()),
        new(ProviderFamilies.PCloud, PCloudProviderFactory.IsImplemented, static () => new PCloudProviderFactory()),
        new(ProviderFamilies.Premiumize, PremiumizeProviderFactory.IsImplemented, static () => new PremiumizeProviderFactory()),
        new(ProviderFamilies.S3, S3ProviderFactory.IsImplemented, static () => new S3ProviderFactory()),
        new(ProviderFamilies.SasLsaf, SasLsafProviderFactory.IsImplemented, static () => new SasLsafProviderFactory()),
        new(ProviderFamilies.Sftp, SftpProviderFactory.IsImplemented, static () => new SftpProviderFactory()),
        new(ProviderFamilies.SugarSync, SugarSyncProviderFactory.IsImplemented, static () => new SugarSyncProviderFactory()),
        new(ProviderFamilies.Swift, SwiftProviderFactory.IsImplemented, static () => new SwiftProviderFactory()),
        new(ProviderFamilies.UlozTo, UlozToProviderFactory.IsImplemented, static () => new UlozToProviderFactory()),
        new(ProviderFamilies.WebDav, WebDavProviderFactory.IsImplemented, static () => new WebDavProviderFactory()),
        new(ProviderFamilies.YandexDisk, YandexDiskProviderFactory.IsImplemented, static () => new YandexDiskProviderFactory()),
    });

    /// <summary>Adds the factory of every implemented provider package to a registry builder; stubs are left out.</summary>
    /// <param name="builder">The builder; must not be <c>null</c>.</param>
    /// <returns><paramref name="builder"/>, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The builder already holds a factory of one of the families.</exception>
    public static ProviderRegistryBuilder Register(ProviderRegistryBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        foreach (ProviderPackage package in Packages)
        {
            if (package.IsImplemented)
            {
                builder.Add(package.CreateFactory());
            }
        }

        return builder;
    }

    /// <summary>Builds the provider registry of the product: the factories of all implemented provider packages.</summary>
    /// <returns>The registry; empty while every package is a stub.</returns>
    public static ProviderRegistry CreateRegistry() => ProviderRegistry.FromCatalogFamilies(
        Packages.Where(package => package.IsImplemented).Select(package => (package.Family, package.CreateFactory)));
}
