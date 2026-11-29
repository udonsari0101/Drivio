using System.Xml.Linq;

namespace Drivio.Providers.WebDav.Protocol;

/// <summary>XML namespaces and element names used by the provider.</summary>
internal static class DavNames
{
    public static readonly XNamespace Dav = "DAV:";
    public static readonly XNamespace Microsoft = "urn:schemas-microsoft-com:";
    public static readonly XNamespace OwnCloud = "http://owncloud.org/ns";
    public static readonly XNamespace Nextcloud = "http://nextcloud.org/ns";
    public static readonly XNamespace Sabre = "http://sabredav.org/ns";

    public static readonly XName MultiStatus = Dav + "multistatus";
    public static readonly XName Response = Dav + "response";
    public static readonly XName Href = Dav + "href";
    public static readonly XName PropStat = Dav + "propstat";
    public static readonly XName Prop = Dav + "prop";
    public static readonly XName Status = Dav + "status";
    public static readonly XName ResponseDescription = Dav + "responsedescription";

    public static readonly XName ResourceType = Dav + "resourcetype";
    public static readonly XName Collection = Dav + "collection";
    public static readonly XName GetContentLength = Dav + "getcontentlength";
    public static readonly XName GetLastModified = Dav + "getlastmodified";
    public static readonly XName CreationDate = Dav + "creationdate";
    public static readonly XName GetETag = Dav + "getetag";
    public static readonly XName GetContentType = Dav + "getcontenttype";
    public static readonly XName DisplayName = Dav + "displayname";
    public static readonly XName QuotaAvailableBytes = Dav + "quota-available-bytes";
    public static readonly XName QuotaUsedBytes = Dav + "quota-used-bytes";
    public static readonly XName CurrentUserPrincipal = Dav + "current-user-principal";
    public static readonly XName LockDiscovery = Dav + "lockdiscovery";
    public static readonly XName SupportedLock = Dav + "supportedlock";
    public static readonly XName ActiveLock = Dav + "activelock";
    public static readonly XName LockEntry = Dav + "lockentry";
    public static readonly XName LockScope = Dav + "lockscope";
    public static readonly XName LockType = Dav + "locktype";
    public static readonly XName Exclusive = Dav + "exclusive";
    public static readonly XName Shared = Dav + "shared";
    public static readonly XName Write = Dav + "write";
    public static readonly XName Depth = Dav + "depth";
    public static readonly XName Owner = Dav + "owner";
    public static readonly XName Timeout = Dav + "timeout";
    public static readonly XName LockToken = Dav + "locktoken";
    public static readonly XName LockRoot = Dav + "lockroot";

    /// <summary>Sabre (Nextcloud) property that sets the modification time as Unix seconds.</summary>
    public static readonly XName LastModifiedUnix = Dav + "lastmodified";

    public static readonly XName Win32LastModifiedTime = Microsoft + "Win32LastModifiedTime";
    public static readonly XName Win32CreationTime = Microsoft + "Win32CreationTime";
    public static readonly XName Win32FileAttributes = Microsoft + "Win32FileAttributes";

    public static readonly XName OcFileId = OwnCloud + "fileid";
    public static readonly XName OcPermissions = OwnCloud + "permissions";
    public static readonly XName OcChecksums = OwnCloud + "checksums";
    public static readonly XName OcChecksum = OwnCloud + "checksum";

    public static readonly XName SabreException = Sabre + "exception";
    public static readonly XName SabreMessage = Sabre + "message";
    public static readonly XName Error = Dav + "error";
}
