using System.Globalization;
using System.Text;
using Drivio.Providers.SasLsaf.Configuration;

namespace Drivio.Providers.SasLsaf.Api;

/// <summary>
/// The resources of the REST interface, relative to its root (<c>{context}/api/</c>). All of them are kept
/// here, in one place, as data.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description><c>POST logon</c> with Basic credentials opens a session; the token comes back in the
/// <c>X-Auth-Token</c> header and goes with every later request. <c>POST logoff</c> ends it.</description></item>
/// <item><description><c>GET {area}/items{path}?component=properties</c>: one item.</description></item>
/// <item><description><c>GET {area}/folders{path}?component=children&amp;offset=&amp;limit=</c>: the items of a
/// folder, page by page (<c>items</c>, <c>totalCount</c>).</description></item>
/// <item><description><c>GET repository/files{path}?component=versions</c>: the versions of a file.</description></item>
/// <item><description><c>GET repository/files{path}?component=contents[&amp;version=]</c>: the content of a
/// file or of one of its versions, with byte ranges.</description></item>
/// <item><description><c>PUT repository/files{path}?action=checkout|checkin|undocheckout</c> (check-in with
/// <c>comment</c> and <c>version=MAJOR|MINOR</c>): the document-management actions; the answer carries
/// <c>action</c>, <c>status</c> and the <c>item</c> afterwards.</description></item>
/// </list>
/// <para>
/// The member names of the records come from the service's published record shapes (error envelope, item,
/// action result, version list). The resource layout above is this provider's reading of the service's REST
/// interface and could only be checked against the in-process fake of the test project.
/// </para>
/// </remarks>
internal static class LsafRoutes
{
    /// <summary>The header that carries the session token.</summary>
    public const string TokenHeader = "X-Auth-Token";

    /// <summary>The largest page of a folder listing the service is asked for.</summary>
    public const int PageSize = 1000;

    public const string LogOn = "logon";

    public const string LogOff = "logoff";

    public const string CheckOutAction = "checkout";

    public const string CheckInAction = "checkin";

    public const string UndoCheckOutAction = "undocheckout";

    /// <summary>The segment of an area in the REST paths.</summary>
    public static string Area(LsafArea area) => area == LsafArea.Repository ? "repository" : "workspace";

    /// <summary>The properties of one item.</summary>
    public static string Item(LsafArea area, string path) => $"{Area(area)}/items{Encode(path)}?component=properties";

    /// <summary>One page of the items of a folder.</summary>
    public static string Children(LsafArea area, string path, long offset, int limit) =>
        string.Create(CultureInfo.InvariantCulture, $"{Area(area)}/folders{Encode(path)}?component=children&offset={offset}&limit={limit}");

    /// <summary>The versions of a repository file.</summary>
    public static string Versions(string path) => $"repository/files{Encode(path)}?component=versions";

    /// <summary>The content of a repository file, or of one of its versions.</summary>
    public static string Contents(string path, string? version) =>
        $"repository/files{Encode(path)}?component=contents" + (version is null ? string.Empty : "&version=" + Uri.EscapeDataString(version));

    /// <summary>A document-management action on a repository file.</summary>
    public static string Action(string path, string action, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var builder = new StringBuilder("repository/files").Append(Encode(path)).Append("?action=").Append(Uri.EscapeDataString(action));
        foreach ((string key, string value) in parameters)
        {
            builder.Append('&').Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
        }

        return builder.ToString();
    }

    /// <summary>A path inside an area ("/" for the area's root) with every segment percent-encoded.</summary>
    private static string Encode(string path) => path == "/" ? "/" : LsafSettings.EncodePath(path);
}
