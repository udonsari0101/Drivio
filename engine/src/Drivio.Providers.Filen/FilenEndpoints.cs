using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Filen;

/// <summary>
/// The hosts of the Filen service, as data: the gateway (the JSON API), the ingest hosts (chunk uploads) and the
/// egest hosts (chunk downloads).
/// </summary>
/// <remarks>
/// <para>
/// The defaults are the host lists of the service's public SDK and API documentation: for each role
/// <c>&lt;role&gt;.filen.io</c>, <c>&lt;role&gt;.filen.net</c> and <c>&lt;role&gt;.filen-1.net</c> to
/// <c>&lt;role&gt;.filen-6.net</c>, all HTTPS. Any host of a role serves every request of that role; the service's
/// clients pick one at random per request.
/// </para>
/// <para>
/// The catalogue entry's preset may replace a list (<see cref="GatewayPresetKey"/>, <see cref="IngestPresetKey"/>,
/// <see cref="EgestPresetKey"/>): absolute http or https addresses separated by commas or white space. That is
/// how tests point the provider at a local fake service; the catalogue itself sets none.
/// </para>
/// </remarks>
internal sealed class FilenEndpoints
{
    /// <summary>Preset key of the gateway list.</summary>
    public const string GatewayPresetKey = PresetKeys.ApiEndpoint;

    /// <summary>Preset key of the ingest list.</summary>
    public const string IngestPresetKey = "ingestEndpoint";

    /// <summary>Preset key of the egest list.</summary>
    public const string EgestPresetKey = "egestEndpoint";

    /// <summary>The gateway hosts of the public documentation.</summary>
    public static readonly IReadOnlyList<Uri> DefaultGateways = Hosts("gateway");

    /// <summary>The ingest hosts of the public documentation.</summary>
    public static readonly IReadOnlyList<Uri> DefaultIngests = Hosts("ingest");

    /// <summary>The egest hosts of the public documentation.</summary>
    public static readonly IReadOnlyList<Uri> DefaultEgests = Hosts("egest");

    private FilenEndpoints(FilenHostPool gateway, FilenHostPool ingest, FilenHostPool egest)
    {
        Gateway = gateway;
        Ingest = ingest;
        Egest = egest;
    }

    /// <summary>The JSON API.</summary>
    public FilenHostPool Gateway { get; }

    /// <summary>Chunk uploads.</summary>
    public FilenHostPool Ingest { get; }

    /// <summary>Chunk downloads.</summary>
    public FilenHostPool Egest { get; }

    /// <summary>The endpoints of a drive: the documented hosts unless the preset replaces them. No I/O.</summary>
    /// <param name="context">The drive's context.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a malformed preset list.</exception>
    public static FilenEndpoints For(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new FilenEndpoints(
            new FilenHostPool("gateway", Read(context, GatewayPresetKey) ?? DefaultGateways),
            new FilenHostPool("ingest", Read(context, IngestPresetKey) ?? DefaultIngests),
            new FilenHostPool("egest", Read(context, EgestPresetKey) ?? DefaultEgests));
    }

    private static IReadOnlyList<Uri>? Read(ProviderContext context, string key)
    {
        string? text = context.Preset.GetValue(key);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var hosts = new List<Uri>();
        foreach (string part in text.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Uri.TryCreate(part, UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new StorageException(StorageErrorKind.InvalidConfiguration, $"The Filen endpoint list '{key}' holds an entry that is not an http or https address.")
                {
                    SettingKey = key,
                };
            }

            hosts.Add(new Uri(uri.GetLeftPart(UriPartial.Authority) + "/"));
        }

        return hosts.Count > 0 ? hosts : null;
    }

    private static Uri[] Hosts(string role) =>
    [
        new($"https://{role}.filen.io/"),
        new($"https://{role}.filen.net/"),
        new($"https://{role}.filen-1.net/"),
        new($"https://{role}.filen-2.net/"),
        new($"https://{role}.filen-3.net/"),
        new($"https://{role}.filen-4.net/"),
        new($"https://{role}.filen-5.net/"),
        new($"https://{role}.filen-6.net/"),
    ];
}

/// <summary>
/// The hosts of one role. Requests stay on one host while it answers; a host that cannot be connected to is
/// left for the next one in the list. Thread-safe.
/// </summary>
internal sealed class FilenHostPool
{
    private readonly Uri[] _hosts;
    private int _current;

    /// <summary>Creates the pool.</summary>
    /// <param name="role">"gateway", "ingest" or "egest", for logs.</param>
    /// <param name="hosts">The hosts, in order of preference; not empty.</param>
    public FilenHostPool(string role, IReadOnlyList<Uri> hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        if (hosts.Count == 0)
        {
            throw new ArgumentException("A host pool needs at least one host.", nameof(hosts));
        }

        Role = role;
        _hosts = [.. hosts];
    }

    /// <summary>The role, for logs.</summary>
    public string Role { get; }

    /// <summary>Every host of the role.</summary>
    public IReadOnlyList<Uri> Hosts => _hosts;

    /// <summary>The host requests go to now.</summary>
    public Uri Current => _hosts[Volatile.Read(ref _current) % _hosts.Length];

    /// <summary>The hosts to try for one request, the current one first, at most <paramref name="max"/>.</summary>
    /// <param name="max">The most hosts to try.</param>
    public Uri[] Order(int max)
    {
        int start = Volatile.Read(ref _current);
        int count = Math.Min(Math.Max(1, max), _hosts.Length);
        var order = new Uri[count];
        for (int i = 0; i < count; i++)
        {
            order[i] = _hosts[(start + i) % _hosts.Length];
        }

        return order;
    }

    /// <summary>Moves on from a host that could not be connected to, unless another request already did.</summary>
    /// <param name="host">The host that failed.</param>
    public void MarkUnreachable(Uri host)
    {
        int current = Volatile.Read(ref _current);
        if (_hosts[current % _hosts.Length] == host)
        {
            Interlocked.CompareExchange(ref _current, (current + 1) % _hosts.Length, current);
        }
    }
}
