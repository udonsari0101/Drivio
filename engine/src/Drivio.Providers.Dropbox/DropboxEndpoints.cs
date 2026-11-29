using Drivio.Providers.OAuth;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// Where the provider finds the Dropbox service: the three API hosts of the HTTP API v2 (remote procedure
/// calls, content transfers, change notifications), the web interface, and the authorisation server.
/// </summary>
/// <remarks>
/// <see cref="Production"/> holds the public hosts of the service's developer documentation. Tests point every
/// address at an in-process fake server; nothing else ever changes them.
/// </remarks>
internal sealed record DropboxEndpoints
{
    /// <summary>The public hosts of the service.</summary>
    public static DropboxEndpoints Production { get; } = new()
    {
        Api = new Uri("https://api.dropboxapi.com/2/"),
        Content = new Uri("https://content.dropboxapi.com/2/"),
        Notify = new Uri("https://notify.dropboxapi.com/2/"),
        Web = new Uri("https://www.dropbox.com/home"),
        OAuth = OAuthServices.Dropbox,
    };

    /// <summary>Base address of the remote-procedure-call routes (JSON in, JSON out), ending with '/'.</summary>
    public required Uri Api { get; init; }

    /// <summary>Base address of the content routes (argument in a header, bytes in the body), ending with '/'.</summary>
    public required Uri Content { get; init; }

    /// <summary>Base address of the long-poll route, ending with '/'.</summary>
    public required Uri Notify { get; init; }

    /// <summary>The account's home page in the service's web interface.</summary>
    public required Uri Web { get; init; }

    /// <summary>The authorisation server (consent page, token and revocation endpoints).</summary>
    public required OAuthServiceDescription OAuth { get; init; }

    /// <summary>The address of an RPC route such as <c>files/list_folder</c>.</summary>
    public Uri ApiRoute(string route) => new(Api, route);

    /// <summary>The address of a content route such as <c>files/download</c>.</summary>
    public Uri ContentRoute(string route) => new(Content, route);

    /// <summary>The address of a notification route such as <c>files/list_folder/longpoll</c>.</summary>
    public Uri NotifyRoute(string route) => new(Notify, route);
}
