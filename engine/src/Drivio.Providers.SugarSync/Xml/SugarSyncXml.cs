using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Drivio.Core.Storage;

namespace Drivio.Providers.SugarSync.Xml;

/// <summary>
/// Reading and writing the XML documents of the service.
/// </summary>
/// <remarks>
/// <para>
/// Namespaces are handled strictly. The service's documents have no namespace: every element this package
/// reads is looked up by its full name in the empty namespace, so an element of a foreign namespace is never
/// taken for one of the service's elements just because its local name matches, and a document whose root sits
/// in a namespace (for example under a default <c>xmlns</c>) is not the expected document and is refused.
/// Unknown elements of the empty namespace are ignored, so that the service may add fields.
/// </para>
/// <para>
/// Reading prohibits document type definitions and resolves no external entity. Writing produces UTF-8 without
/// a byte-order mark, with an XML declaration and without any namespace declaration; text is escaped by the
/// writer, so names with markup characters travel intact.
/// </para>
/// </remarks>
internal static class SugarSyncXml
{
    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        Async = true,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CloseInput = false,
        MaxCharactersFromEntities = 1024,
    };

    private static readonly XmlWriterSettings WriterSettings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        OmitXmlDeclaration = false,
        Indent = false,
        NamespaceHandling = NamespaceHandling.OmitDuplicates,
        CheckCharacters = true,
    };

    // ------------------------------------------------------------------------------------ reading

    /// <summary>Reads a document from a stream.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the text is not well-formed XML.</exception>
    public static async Task<XDocument> LoadAsync(Stream stream, string operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            using XmlReader reader = XmlReader.Create(stream, ReaderSettings);
            return await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        }
        catch (XmlException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the service answered with a document that is not well-formed XML.", exception);
        }
    }

    /// <summary>Reads a document from text (tests and error bodies).</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the text is not well-formed XML.</exception>
    public static XDocument Parse(string text, string operation)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersFromEntities = 1024,
            });
            return XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the service answered with a document that is not well-formed XML.", exception);
        }
    }

    /// <summary>The root element, which must be one of the expected names in the empty namespace.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> for any other document.</exception>
    public static XElement RequireRoot(XDocument document, string operation, params ReadOnlySpan<string> expected)
    {
        ArgumentNullException.ThrowIfNull(document);
        XElement root = document.Root ?? throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the service answered with an empty document.");
        if (root.Name.Namespace == XNamespace.None)
        {
            foreach (string name in expected)
            {
                if (string.Equals(root.Name.LocalName, name, StringComparison.Ordinal))
                {
                    return root;
                }
            }
        }

        throw new StorageException(
            StorageErrorKind.Unknown,
            $"{operation}: the service answered with the document '{Describe(root.Name)}' instead of '{string.Join("' or '", expected.ToArray())}'.");
    }

    /// <summary>The access-token answer.</summary>
    public static SsAuthorization ReadAuthorization(XDocument document, string operation)
    {
        XElement root = RequireRoot(document, operation, "authorization");
        return new SsAuthorization(Time(root, "expiration"), Text(root, "user"));
    }

    /// <summary>The user resource.</summary>
    public static SsUser ReadUser(XDocument document, string operation)
    {
        XElement root = RequireRoot(document, operation, "user");
        XElement? quota = Child(root, "quota");
        return new SsUser
        {
            UserName = Text(root, "username"),
            Nickname = Text(root, "nickname"),
            QuotaLimit = quota is null ? null : Int64(quota, "limit"),
            QuotaUsage = quota is null ? null : Int64(quota, "usage"),
            Workspaces = Text(root, "workspaces"),
            SyncFolders = Text(root, "syncfolders"),
            Deleted = Text(root, "deleted"),
            MagicBriefcase = Text(root, "magicBriefcase"),
            WebArchive = Text(root, "webArchive"),
            MobilePhotos = Text(root, "mobilePhotos"),
            ReceivedShares = Text(root, "receivedShares"),
            PublicLinks = Text(root, "publicLinks"),
            MaximumPublicLinkSize = Int64(root, "maximumPublicLinkSize"),
        };
    }

    /// <summary>The file resource.</summary>
    public static SsFile ReadFile(XDocument document, string operation) => ReadFileElement(RequireRoot(document, operation, "file"));

    /// <summary>The folder resource (also a sync folder's).</summary>
    public static SsCollection ReadFolder(XDocument document, string operation)
    {
        XElement root = RequireRoot(document, operation, "folder", "syncFolder");
        return new SsCollection
        {
            Type = root.Name.LocalName,
            Name = Text(root, "displayName") ?? string.Empty,
            Ref = Text(root, "ref"),
            Contents = Text(root, "contents"),
            Parent = Text(root, "parent"),
            TimeCreated = Time(root, "timeCreated"),
        };
    }

    /// <summary>One page of a collection listing.</summary>
    public static SsPage ReadPage(XDocument document, string operation)
    {
        XElement root = RequireRoot(document, operation, "collectionContents");
        var entries = new List<SsEntry>();
        foreach (XElement element in root.Elements())
        {
            if (element.Name == XName.Get("file"))
            {
                entries.Add(new SsEntry(ReadFileElement(element), null));
            }
            else if (element.Name == XName.Get("collection"))
            {
                entries.Add(new SsEntry(null, new SsCollection
                {
                    Type = Attribute(element, "type") ?? string.Empty,
                    Name = Text(element, "displayName") ?? string.Empty,
                    Ref = Text(element, "ref"),
                    Contents = Text(element, "contents"),
                    Parent = Text(element, "parent"),
                    TimeCreated = Time(element, "timeCreated"),
                }));
            }
        }

        int start = Int32Attribute(root, "start") ?? 0;
        int end = Int32Attribute(root, "end") ?? (start + entries.Count - 1);
        bool hasMore = BooleanAttribute(root, "hasMore") ?? false;
        return new SsPage(start, end, hasMore, entries);
    }

    /// <summary>The received-shares list.</summary>
    public static IReadOnlyList<SsReceivedShare> ReadReceivedShares(XDocument document, string operation)
    {
        XElement root = RequireRoot(document, operation, "receivedShares");
        var shares = new List<SsReceivedShare>();
        foreach (XElement element in root.Elements(XName.Get("receivedShare")))
        {
            XElement? permissions = Child(element, "permissions");
            shares.Add(new SsReceivedShare
            {
                Name = Text(element, "displayName") ?? string.Empty,
                Ref = Text(element, "ref"),
                SharedFolder = Text(element, "sharedFolder"),
                ReadAllowed = permissions is not null && Enabled(permissions, "readAllowed"),
                WriteAllowed = permissions is not null && Enabled(permissions, "writeAllowed"),
                TimeReceived = Time(element, "timeReceived"),
                Owner = Text(element, "owner"),
            });
        }

        return shares;
    }

    /// <summary>The version history of a file.</summary>
    public static IReadOnlyList<SsVersion> ReadVersions(XDocument document, string operation)
    {
        XElement root = RequireRoot(document, operation, "fileVersions");
        var versions = new List<SsVersion>();
        foreach (XElement element in root.Elements(XName.Get("fileVersion")))
        {
            string? reference = Text(element, "ref");
            if (reference is null)
            {
                continue;
            }

            bool present = Boolean(element, "presentOnServer") ?? true;
            versions.Add(new SsVersion
            {
                Ref = reference,
                Size = Int64(element, "size") ?? Int64(element, "storedSize"),
                LastModified = Time(element, "lastModified"),
                MediaType = Text(element, "mediaType"),
                PresentOnServer = present,
            });
        }

        return versions;
    }

    /// <summary>
    /// The message an error body carries: the text of an XML or HTML document without markup, or plain text,
    /// shortened; <c>null</c> for an empty body.
    /// </summary>
    public static string? ErrorMessage(string? body, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        string text = body.Trim();
        if (text.StartsWith('<'))
        {
            var plain = new StringBuilder(text.Length);
            bool inTag = false;
            foreach (char c in text)
            {
                if (c == '<')
                {
                    inTag = true;
                    plain.Append(' ');
                }
                else if (c == '>')
                {
                    inTag = false;
                }
                else if (!inTag)
                {
                    plain.Append(c);
                }
            }

            text = string.Join(' ', plain.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            text = System.Net.WebUtility.HtmlDecode(text);
        }

        if (text.Length == 0)
        {
            return null;
        }

        return text.Length <= maxLength ? text : text[..maxLength];
    }

    // ------------------------------------------------------------------------------------ writing

    /// <summary>The refresh-token request (<c>appAuthorization</c>).</summary>
    public static byte[] AppAuthorization(string userName, string password, string applicationId, string accessKeyId, string privateAccessKey) =>
        Write("appAuthorization", writer =>
        {
            writer.WriteElementString("username", userName);
            writer.WriteElementString("password", password);
            writer.WriteElementString("application", applicationId);
            writer.WriteElementString("accessKeyId", accessKeyId);
            writer.WriteElementString("privateAccessKey", privateAccessKey);
        });

    /// <summary>The access-token request (<c>tokenAuthRequest</c>).</summary>
    public static byte[] TokenAuthRequest(string accessKeyId, string privateAccessKey, string refreshToken) =>
        Write("tokenAuthRequest", writer =>
        {
            writer.WriteElementString("accessKeyId", accessKeyId);
            writer.WriteElementString("privateAccessKey", privateAccessKey);
            writer.WriteElementString("refreshToken", refreshToken);
        });

    /// <summary>A new sub-folder (<c>folder</c> with its display name).</summary>
    public static byte[] CreateFolder(string name) =>
        Write("folder", writer => writer.WriteElementString("displayName", name));

    /// <summary>A new sync folder at the top level of the account (<c>syncFolder</c> with its display name).</summary>
    public static byte[] CreateSyncFolder(string name) =>
        Write("syncFolder", writer => writer.WriteElementString("displayName", name));

    /// <summary>A new, empty file (<c>file</c> with display name and media type).</summary>
    public static byte[] CreateFile(string name, string mediaType) =>
        Write("file", writer =>
        {
            writer.WriteElementString("displayName", name);
            writer.WriteElementString("mediaType", mediaType);
        });

    /// <summary>A server-side copy (<c>fileCopy</c> naming the source by its address).</summary>
    public static byte[] CopyFile(string sourceAddress, string name) =>
        Write("fileCopy", writer =>
        {
            writer.WriteAttributeString("source", sourceAddress);
            writer.WriteElementString("displayName", name);
        });

    /// <summary>A rename and/or move (<c>file</c> or <c>folder</c> with display name and, when given, the new parent's address).</summary>
    public static byte[] Move(bool isFolder, string name, string? parentAddress) =>
        Write(isFolder ? "folder" : "file", writer =>
        {
            writer.WriteElementString("displayName", name);
            if (parentAddress is not null)
            {
                writer.WriteElementString("parent", parentAddress);
            }
        });

    /// <summary>Only a new parent (moving into the "Deleted Files" folder and out of it).</summary>
    public static byte[] Reparent(bool isFolder, string parentAddress) =>
        Write(isFolder ? "folder" : "file", writer => writer.WriteElementString("parent", parentAddress));

    /// <summary>Switches the public link of a file on or off (<c>file</c> with <c>publicLink enabled</c>).</summary>
    public static byte[] PublicLink(bool enabled) =>
        Write("file", writer =>
        {
            writer.WriteStartElement("publicLink");
            writer.WriteAttributeString("enabled", enabled ? "true" : "false");
            writer.WriteEndElement();
        });

    /// <summary>A new modification time of a file (<c>file</c> with <c>lastModified</c>).</summary>
    public static byte[] LastModified(DateTimeOffset time) =>
        Write("file", writer => writer.WriteElementString("lastModified", FormatTime(time)));

    /// <summary>A time in the service's notation: local time with milliseconds and offset; written in UTC.</summary>
    public static string FormatTime(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    /// <summary>Parses a time in the service's notation; <c>null</c> when it is missing or not a time.</summary>
    public static DateTimeOffset? ParseTime(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset value)
            ? value
            : null;

    private static byte[] Write(string root, Action<XmlWriter> body)
    {
        using var buffer = new MemoryStream();
        using (XmlWriter writer = XmlWriter.Create(buffer, WriterSettings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement(root);
            body(writer);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return buffer.ToArray();
    }

    // ------------------------------------------------------------------------------------ helpers

    private static SsFile ReadFileElement(XElement element)
    {
        XElement? link = Child(element, "publicLink");
        string? linkText = link is null ? null : Trimmed(link.Value);
        return new SsFile
        {
            Name = Text(element, "displayName") ?? string.Empty,
            Ref = Text(element, "ref"),
            Size = Int64(element, "size"),
            LastModified = Time(element, "lastModified"),
            TimeCreated = Time(element, "timeCreated"),
            MediaType = Text(element, "mediaType"),
            PresentOnServer = Boolean(element, "presentOnServer"),
            Parent = Text(element, "parent"),
            PublicLinkEnabled = link is not null && string.Equals(Attribute(link, "enabled"), "true", StringComparison.OrdinalIgnoreCase),
            PublicLinkUrl = linkText,
        };
    }

    private static XElement? Child(XElement parent, string name) => parent.Element(XName.Get(name));

    private static string? Text(XElement parent, string name) => Child(parent, name) is { } element ? Trimmed(element.Value) : null;

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Attribute(XElement element, string name) => element.Attribute(XName.Get(name))?.Value;

    private static long? Int64(XElement parent, string name) =>
        long.TryParse(Text(parent, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : null;

    private static bool? Boolean(XElement parent, string name) =>
        Text(parent, name) is { } text && bool.TryParse(text, out bool value) ? value : null;

    private static DateTimeOffset? Time(XElement parent, string name) => ParseTime(Text(parent, name));

    private static int? Int32Attribute(XElement element, string name) =>
        int.TryParse(Attribute(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;

    private static bool? BooleanAttribute(XElement element, string name) =>
        bool.TryParse(Attribute(element, name), out bool value) ? value : null;

    /// <summary>A permission element: <c>&lt;readAllowed enabled="true"/&gt;</c>, or its text <c>true</c>.</summary>
    private static bool Enabled(XElement permissions, string name)
    {
        XElement? element = Child(permissions, name);
        if (element is null)
        {
            return false;
        }

        string? value = Attribute(element, "enabled") ?? Trimmed(element.Value);
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string Describe(XName name) =>
        name.Namespace == XNamespace.None ? name.LocalName : "{" + name.NamespaceName + "}" + name.LocalName;
}
