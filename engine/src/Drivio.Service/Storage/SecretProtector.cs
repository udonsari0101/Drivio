using System.Security.Cryptography;
using System.Text;

namespace Drivio.Service.Storage;

/// <summary>Protects the bytes of a secret file so that only this machine can read them back.</summary>
public interface ISecretProtector
{
    /// <summary>Protects data.</summary>
    /// <param name="plain">The plain bytes.</param>
    /// <returns>The protected bytes.</returns>
    /// <exception cref="CryptographicException">The facility failed.</exception>
    byte[] Protect(byte[] plain);

    /// <summary>Reverses <see cref="Protect"/>.</summary>
    /// <param name="protectedData">The protected bytes.</param>
    /// <returns>The plain bytes.</returns>
    /// <exception cref="CryptographicException">The data was protected elsewhere or is damaged.</exception>
    byte[] Unprotect(byte[] protectedData);
}

/// <summary>
/// The Windows data protection facility in machine scope, with an entropy of the product's own: any process
/// of this machine that can read the file could unprotect it, which is why the files lie in a folder only the
/// operating system and the administrators can open. Machine scope (rather than the service account's user
/// scope) keeps the data readable after the service's account or its profile changes.
/// </summary>
public sealed class DpapiMachineSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Drivio.Service.Secrets.v1");

    /// <inheritdoc />
    public byte[] Protect(byte[] plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        return ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);
    }

    /// <inheritdoc />
    public byte[] Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);
        return ProtectedData.Unprotect(protectedData, Entropy, DataProtectionScope.LocalMachine);
    }
}
