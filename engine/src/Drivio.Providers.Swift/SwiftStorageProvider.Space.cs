using System.Globalization;
using System.Net;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

internal sealed partial class SwiftStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// Swift knows how much is stored but a capacity only where a quota is set: a container quota
    /// (<c>X-Container-Meta-Quota-Bytes</c>) bounds the drive's container, an account quota
    /// (<c>X-Account-Meta-Quota-Bytes</c>) the whole account. Without a quota the used space of the drive is
    /// reported - the container plus its segment container - and total and free stay unknown.
    /// </remarks>
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        Task<HttpResponseMessage> account = session.SendAsync(Head(string.Empty, "Reading the account", SwiftErrorContext.Account, []), cancellationToken);
        Task<HttpResponseMessage> container = session.SendAsync(Head(SwiftPaths.ContainerPath(session.Container), "Reading the container", SwiftErrorContext.Container, []), cancellationToken);
        Task<HttpResponseMessage> segments = session.SendAsync(Head(SwiftPaths.ContainerPath(session.SegmentContainer), "Reading the segment container", SwiftErrorContext.Account, [404]), cancellationToken);
        try
        {
            await Task.WhenAll(account, container, segments).ConfigureAwait(false);
        }
        catch
        {
            foreach (Task<HttpResponseMessage> task in new[] { account, container, segments })
            {
                if (task.IsCompletedSuccessfully)
                {
                    task.Result.Dispose();
                }
            }

            throw;
        }

        using HttpResponseMessage accountResponse = await account.ConfigureAwait(false);
        using HttpResponseMessage containerResponse = await container.ConfigureAwait(false);
        using HttpResponseMessage segmentResponse = await segments.ConfigureAwait(false);

        long? accountUsed = Number(accountResponse, "X-Account-Bytes-Used");
        long? accountQuota = Number(accountResponse, "X-Account-Meta-Quota-Bytes");
        long? containerUsed = Number(containerResponse, "X-Container-Bytes-Used");
        long? containerQuota = Number(containerResponse, "X-Container-Meta-Quota-Bytes");
        long segmentUsed = segmentResponse.StatusCode == HttpStatusCode.NotFound ? 0 : Number(segmentResponse, "X-Container-Bytes-Used") ?? 0;
        long? accountFree = accountQuota is { } quota && accountUsed is { } used ? Math.Max(0, quota - used) : null;

        if (containerQuota is { } limit)
        {
            long usedHere = containerUsed ?? 0;
            long free = Math.Max(0, limit - usedHere);
            return new SpaceInfo(limit, usedHere, accountFree is { } accountLeft ? Math.Min(free, accountLeft) : free);
        }

        if (accountQuota is { } total)
        {
            return new SpaceInfo(total, accountUsed, accountFree);
        }

        return containerUsed is null && accountUsed is null
            ? null
            : new SpaceInfo(null, (containerUsed ?? 0) + segmentUsed, null);
    }

    private static SwiftRequest Head(string path, string operation, SwiftErrorContext context, int[] accept) => new()
    {
        Method = HttpMethod.Head,
        Path = path,
        Operation = operation,
        ErrorContext = context,
        Accept = accept,
    };

    private static long? Number(HttpResponseMessage response, string header) =>
        long.TryParse(ObjectHead.Get(response, header), NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value >= 0 ? value : null;
}
