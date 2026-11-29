using Drivio.Core.Providers;

namespace Drivio.Providers.Koofr;

/// <summary>The settings keys the Koofr provider reads besides the catalogue's own.</summary>
public static class KoofrSettingKeys
{
    /// <summary>
    /// The id of the place (Koofr "mount": the account's own storage, a linked Dropbox, Google Drive or
    /// OneDrive account, a shared folder) the drive is rooted at. Without a value the drive's root lists every
    /// place of the account as a top-level folder. <see cref="IProviderFactory.ListChoicesAsync"/> loads the
    /// choices for this key; the catalogue's Koofr form does not show the field yet.
    /// </summary>
    public const string Mount = "mount";
}
