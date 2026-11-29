using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Drives;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>Shares one live tunnel among mounted drives and form operations using the same configuration.</summary>
internal sealed class WireGuardRoutes
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, DriveClaim> _drives = [];

    internal static bool Required(DriveDefinition definition, EffectiveDriveOptions? effective) =>
        definition.Network.ProxyMode == DriveProxyMode.WireGuard || effective?.ProxyMode == DriveProxyMode.WireGuard;

    public async Task<Lease?> AcquireAsync(
        DriveDefinition definition,
        ProviderDescriptor descriptor,
        ISecretAccessor secrets,
        EffectiveDriveOptions? effective,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Required(definition, effective))
        {
            return null;
        }

        if (!SupportsTunnel(descriptor.Family))
        {
            throw StorageException.NotSupported("An isolated WireGuard route for this storage kind");
        }

        if (secrets.Get(DriveSecretKeys.WireGuardConfiguration) is not { Length: > 0 } configuration
            || string.IsNullOrWhiteSpace(configuration))
        {
            throw StorageException.MissingSetting(DriveSecretKeys.WireGuardConfiguration);
        }

        if (Encoding.UTF8.GetByteCount(configuration) > WireGuardProfileFile.MaxBytes)
        {
            throw StorageException.InvalidConfiguration(DriveSecretKeys.WireGuardConfiguration,
                "the imported WireGuard file exceeds the supported size");
        }

        Slot slot = Reserve(definition.Id, GetKeyFingerprint(configuration), GetFingerprint(configuration));
        try
        {
            await slot.Mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (slot.Tunnel is { IsRunning: false } stopped)
                {
                    slot.Tunnel = null;
                    await stopped.DisposeAsync().ConfigureAwait(false);
                }

                slot.Tunnel ??= await WireGuardTunnel.StartAsync(configuration, cancellationToken).ConfigureAwait(false);
                return new Lease(this, definition.Id, slot, slot.Tunnel);
            }
            finally
            {
                slot.Mutation.Release();
            }
        }
        catch
        {
            await ReleaseAsync(definition.Id, slot).ConfigureAwait(false);
            throw;
        }
    }

    internal static bool SupportsTunnel(string family) => DriveNetworkRoutes.SupportsIsolatedSocks(family);

    private static string GetFingerprint(string configuration)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(configuration);
        try
        {
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    // Only the Interface key is needed to detect reuse. The helper validates the full profile.
    private static string GetKeyFingerprint(string configuration)
    {
        bool inInterface = false;
        Span<byte> key = stackalloc byte[32];
        ReadOnlySpan<char> profile = configuration.AsSpan();
        foreach (Range range in profile.Split('\n'))
        {
            ReadOnlySpan<char> line = profile[range].Trim();
            int comment = line.IndexOf('#');
            if (comment >= 0)
            {
                line = line[..comment].TrimEnd();
            }

            if (line.Length >= 2 && line[0] == '[' && line[^1] == ']')
            {
                inInterface = line[1..^1].Trim().Equals("Interface", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            int equals = line.IndexOf('=');
            if (inInterface && equals >= 0 && line[..equals].Trim().Equals("PrivateKey", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (!Convert.TryFromBase64Chars(line[(equals + 1)..].Trim(), key, out int length) || length != key.Length)
                    {
                        break;
                    }

                    // X25519 ignores these bits when deriving the peer's public identity.
                    key[0] &= 248;
                    key[^1] = (byte)((key[^1] & 127) | 64);
                    return Convert.ToHexString(SHA256.HashData(key));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }
        }

        throw StorageException.InvalidConfiguration(DriveSecretKeys.WireGuardConfiguration,
            "the WireGuard profile requires a valid interface private key");
    }

    private Slot Reserve(Guid driveId, string keyFingerprint, string configurationFingerprint)
    {
        lock (_gate)
        {
            if (_drives.TryGetValue(driveId, out DriveClaim? drive)
                && !string.Equals(drive.Slot.ConfigurationFingerprint, configurationFingerprint, StringComparison.Ordinal))
            {
                throw StorageException.InvalidConfiguration(DriveSecretKeys.WireGuardConfiguration,
                    "disconnect the drive before testing a different WireGuard configuration");
            }

            if (!_slots.TryGetValue(keyFingerprint, out Slot? slot))
            {
                slot = new Slot(keyFingerprint, configurationFingerprint);
                _slots.Add(keyFingerprint, slot);
            }
            else if (!string.Equals(slot.ConfigurationFingerprint, configurationFingerprint, StringComparison.Ordinal))
            {
                // Two tunnels with the same identity can steal the endpoint from each other.
                throw StorageException.InvalidConfiguration(DriveSecretKeys.WireGuardConfiguration,
                    "the WireGuard private key is active with a different profile. Disconnect the drives using it or use a distinct private key");
            }

            if (drive is null)
            {
                drive = new DriveClaim(slot);
                _drives.Add(driveId, drive);
            }

            drive.Borrowers++;
            slot.Borrowers++;
            return slot;
        }
    }

    private async ValueTask ReleaseAsync(Guid driveId, Slot slot)
    {
        await slot.Mutation.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                DriveClaim drive = _drives[driveId];
                drive.Borrowers--;
                if (--slot.Borrowers != 0)
                {
                    if (drive.Borrowers == 0)
                    {
                        _drives.Remove(driveId);
                    }

                    return;
                }
            }

            try
            {
                if (slot.Tunnel is { } tunnel)
                {
                    slot.Tunnel = null;
                    await tunnel.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                lock (_gate)
                {
                    // A new operation may have reserved this slot while the previous tunnel stopped.
                    if (_drives[driveId].Borrowers == 0)
                    {
                        _drives.Remove(driveId);
                    }

                    if (slot.Borrowers == 0)
                    {
                        _slots.Remove(slot.KeyFingerprint);
                    }
                }
            }
        }
        finally
        {
            slot.Mutation.Release();
        }
    }

    private sealed class DriveClaim(Slot slot)
    {
        public Slot Slot { get; } = slot;
        public int Borrowers { get; set; }
    }

    internal sealed class Slot(string keyFingerprint, string configurationFingerprint)
    {
        public string KeyFingerprint { get; } = keyFingerprint;
        public string ConfigurationFingerprint { get; } = configurationFingerprint;
        public SemaphoreSlim Mutation { get; } = new(1, 1);
        public int Borrowers { get; set; }
        public WireGuardTunnel? Tunnel { get; set; }
    }

    internal sealed class Lease(WireGuardRoutes routes, Guid driveId, Slot slot, WireGuardTunnel tunnel) : IDriveTunnelLease
    {
        private Slot? _slot = slot;

        public ProviderProxy Proxy => tunnel.Proxy;

        public bool IsRunning => tunnel.IsRunning;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _slot, null) is { } owned ? routes.ReleaseAsync(driveId, owned) : ValueTask.CompletedTask;
    }
}
