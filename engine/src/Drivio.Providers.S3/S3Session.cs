using Amazon.S3;
using Drivio.Core.Providers;

namespace Drivio.Providers.S3;

/// <summary>
/// One established connection of a provider instance: the resolved settings, the transport, the key
/// mapping and the client of the bucket's region. Replaced as a whole by a reconnect.
/// </summary>
/// <remarks>
/// The client can be switched to another region while the session runs (the service named the bucket's
/// region); clients of earlier regions stay alive until the session is disposed, because requests may still
/// be running on them.
/// </remarks>
internal sealed class S3Session : IDisposable
{
    private readonly object _gate = new();
    private readonly List<AmazonS3Client> _clients = [];
    private (S3Target Target, AmazonS3Client Client) _current;
    private int _disposed;
    private int _listV2Unsupported;

    public S3Session(S3Settings settings, S3Transport transport)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(transport);
        Settings = settings;
        Transport = transport;
        Keys = new S3Keys(settings.RootPrefix);
        Bucket = settings.Bucket ?? string.Empty;
        S3Target target = settings.GetTarget(settings.Region);
        AmazonS3Client client = transport.CreateClient(settings, target);
        _clients.Add(client);
        _current = (target, client);
    }

    public S3Settings Settings { get; }

    /// <summary>Whether this S3-compatible session uses Backblaze B2's interoperable metadata convention.</summary>
    public bool IsBackblazeB2 => string.Equals(Settings.StorageKey, StorageKeys.BackblazeB2, StringComparison.Ordinal);

    public S3Transport Transport { get; }

    public S3Keys Keys { get; }

    /// <summary>The bucket of the drive; empty for form requests that list buckets.</summary>
    public string Bucket { get; }

    /// <summary>The region requests currently go to.</summary>
    public string Region
    {
        get
        {
            lock (_gate)
            {
                return _current.Target.SigningRegion;
            }
        }
    }

    /// <summary>Where requests currently go.</summary>
    public S3Target Target
    {
        get
        {
            lock (_gate)
            {
                return _current.Target;
            }
        }
    }

    /// <summary>The client of the current region.</summary>
    public AmazonS3Client Client
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                return _current.Client;
            }
        }
    }

    /// <summary>Whether the bucket keeps versions (versioning enabled or suspended); set at connect.</summary>
    public bool Versioned { get; set; }

    /// <summary>Whether versioning is currently enabled (new writes create versions).</summary>
    public bool VersioningEnabled { get; set; }

    /// <summary>Set when the server turned out not to accept multi-object deletes.</summary>
    public bool BatchDeleteUnsupported { get; set; }

    /// <summary>Set after a compatible endpoint rejects ListObjectsV2, so every later list uses ListObjects.</summary>
    public bool ListV2Unsupported
    {
        get => Volatile.Read(ref _listV2Unsupported) != 0;
        set => Volatile.Write(ref _listV2Unsupported, value ? 1 : 0);
    }

    /// <summary>The largest object copied with one request (the protocol limit, or a test's smaller value).</summary>
    public long MaxSingleCopySize { get; init; } = S3Constants.MaxSingleCopySize;

    /// <summary>The smallest part of a multipart upload the server accepts.</summary>
    public long MinPartSize { get; init; } = S3Constants.MinPartSize;

    /// <summary>
    /// Points the session at another region (another endpoint, or only another signing region). Returns
    /// <c>false</c> when the session already uses that region.
    /// </summary>
    public bool SwitchRegion(string region)
    {
        ArgumentException.ThrowIfNullOrEmpty(region);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (string.Equals(_current.Target.SigningRegion, region, StringComparison.Ordinal))
            {
                return false;
            }

            S3Target target = Settings.GetTarget(region);
            AmazonS3Client client = Transport.CreateClient(Settings, target);
            _clients.Add(client);
            _current = (target, client);
            return true;
        }
    }

    /// <summary>A client for another region without switching the session (region sweeps); the caller disposes it.</summary>
    public AmazonS3Client CreateClientFor(string region)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return Transport.CreateClient(Settings, Settings.GetTarget(region));
        }
    }

    public void Dispose()
    {
        AmazonS3Client[] clients;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            clients = [.. _clients];
            _clients.Clear();
        }

        foreach (AmazonS3Client client in clients)
        {
            client.Dispose();
        }

        Transport.Dispose();
    }
}
