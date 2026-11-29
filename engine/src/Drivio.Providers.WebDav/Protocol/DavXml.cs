using System.Text;
using System.Xml.Linq;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Protocol;

/// <summary>Builds the XML bodies the provider sends.</summary>
internal static class DavXml
{
    private const string Declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";

    /// <summary>A PROPFIND body asking for the named properties.</summary>
    public static string Propfind(IEnumerable<XName> properties)
    {
        var prop = new XElement(DavNames.Prop);
        foreach (XName name in properties)
        {
            prop.Add(new XElement(name));
        }

        return Serialize(new XElement(Dav("propfind"), prop));
    }

    /// <summary>A PROPPATCH body setting the given properties to the given text values.</summary>
    public static string Proppatch(IEnumerable<KeyValuePair<XName, string>> values)
    {
        var prop = new XElement(DavNames.Prop);
        foreach (KeyValuePair<XName, string> pair in values)
        {
            prop.Add(new XElement(pair.Key, pair.Value));
        }

        return Serialize(new XElement(Dav("propertyupdate"), new XElement(Dav("set"), prop)));
    }

    /// <summary>A LOCK body for a write lock of the given scope, naming the holder.</summary>
    public static string LockInfo(LockScope scope, string? owner)
    {
        var info = new XElement(
            Dav("lockinfo"),
            new XElement(DavNames.LockScope, new XElement(scope == LockScope.Shared ? DavNames.Shared : DavNames.Exclusive)),
            new XElement(DavNames.LockType, new XElement(DavNames.Write)));
        if (!string.IsNullOrEmpty(owner))
        {
            info.Add(new XElement(DavNames.Owner, new XElement(DavNames.Href, owner)));
        }

        return Serialize(info);
    }

    private static XName Dav(string localName) => DavNames.Dav + localName;

    private static string Serialize(XElement root)
    {
        // Short, stable prefixes; servers of every age accept them.
        root.SetAttributeValue(XNamespace.Xmlns + "D", DavNames.Dav.NamespaceName);
        AddPrefix(root, "Z", DavNames.Microsoft);
        AddPrefix(root, "oc", DavNames.OwnCloud);
        AddPrefix(root, "nc", DavNames.Nextcloud);
        var builder = new StringBuilder(Declaration);
        builder.Append(root.ToString(SaveOptions.DisableFormatting));
        return builder.ToString();
    }

    private static void AddPrefix(XElement root, string prefix, XNamespace ns)
    {
        if (root.DescendantsAndSelf().Any(element => element.Name.Namespace == ns))
        {
            root.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
        }
    }
}
