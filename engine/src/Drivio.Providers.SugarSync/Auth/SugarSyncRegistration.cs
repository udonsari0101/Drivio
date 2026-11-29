using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.SugarSync.Auth;

/// <summary>
/// The developer keys of the user's own application registration with the service: application id, access
/// key id and private access key. They come only from <see cref="ProviderContext.Application"/>; nothing is
/// built into the product. Confidential.
/// </summary>
internal sealed class SugarSyncRegistration
{
    private SugarSyncRegistration(string applicationId, string accessKeyId, string privateAccessKey)
    {
        ApplicationId = applicationId;
        AccessKeyId = accessKeyId;
        PrivateAccessKey = privateAccessKey;
    }

    /// <summary>The application id of the registration.</summary>
    public string ApplicationId { get; }

    /// <summary>The developer's access key id.</summary>
    public string AccessKeyId { get; }

    /// <summary>The developer's private access key. Confidential.</summary>
    public string PrivateAccessKey { get; }

    /// <summary>
    /// Reads the registration of a drive's context.
    /// </summary>
    /// <exception cref="StorageException">
    /// The documented "registration required" failure (<see cref="StorageException.RegistrationRequired"/>:
    /// <see cref="StorageErrorKind.InvalidConfiguration"/>, the missing field as setting key) when the user has
    /// not entered the registration or one of its values.
    /// </exception>
    public static SugarSyncRegistration From(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ProviderApplicationSettings? application = context.Application;
        if (application is not null && !string.Equals(application.Key, ApplicationKeys.SugarSync, StringComparison.Ordinal))
        {
            application = null;
        }

        string applicationId = application?.Get(ApplicationFieldKeys.ApplicationId)
            ?? throw StorageException.RegistrationRequired(ApplicationKeys.SugarSync, ApplicationFieldKeys.ApplicationId);
        string accessKeyId = application.Get(ApplicationFieldKeys.AccessKeyId)
            ?? throw StorageException.RegistrationRequired(ApplicationKeys.SugarSync, ApplicationFieldKeys.AccessKeyId);
        string privateKey = application.Get(ApplicationFieldKeys.PrivateAccessKey)
            ?? throw StorageException.RegistrationRequired(ApplicationKeys.SugarSync, ApplicationFieldKeys.PrivateAccessKey);
        return new SugarSyncRegistration(applicationId, accessKeyId, privateKey);
    }

    /// <summary>
    /// A digest that ties a saved session to the account and the registration it was made with, so that a
    /// session is never used after either changed. Reveals neither.
    /// </summary>
    public string Fingerprint(string userName) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            userName.Trim().ToUpperInvariant() + "\n" + ApplicationId + "\n" + AccessKeyId)));

    /// <summary>Names the registration only; the values are confidential.</summary>
    public override string ToString() => "SugarSyncRegistration";
}
