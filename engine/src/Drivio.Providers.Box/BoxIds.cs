using Drivio.Core.Storage;

namespace Drivio.Providers.Box;

/// <summary>The kinds of items the Content API addresses, each with its own id space and resource path.</summary>
internal enum BoxItemType
{
    /// <summary>A file (<c>/files/{id}</c>).</summary>
    File = 0,

    /// <summary>A folder (<c>/folders/{id}</c>).</summary>
    Folder = 1,

    /// <summary>A bookmark to a web address (<c>/web_links/{id}</c>).</summary>
    WebLink = 2,
}

/// <summary>A parsed handle: the item's type and the service's id, and whether it names an item in the trash.</summary>
/// <param name="Type">The item's type.</param>
/// <param name="Id">The service's id.</param>
/// <param name="Trashed">Whether the handle came from a trash listing.</param>
internal readonly record struct BoxRef(BoxItemType Type, string Id, bool Trashed = false)
{
    /// <summary>The root folder.</summary>
    public static BoxRef Root { get; } = new(BoxItemType.Folder, BoxConstants.RootFolderId);

    /// <summary>Whether this is the root folder.</summary>
    public bool IsRoot => Type == BoxItemType.Folder && Id == BoxConstants.RootFolderId && !Trashed;

    /// <summary>The resource collection of the type: <c>files</c>, <c>folders</c> or <c>web_links</c>.</summary>
    public string Collection => BoxIds.Collection(Type);

    /// <summary>The path of the item below the API base: <c>files/123</c>.</summary>
    public string Path => Collection + "/" + Uri.EscapeDataString(Id);

    /// <summary>The handle of the live item.</summary>
    public ItemId ToItemId() => BoxIds.ToItemId(Type, Id);

    /// <summary>The handle of the item in the trash.</summary>
    public ItemId ToTrashId() => new("t" + BoxIds.ToItemId(Type, Id).Value);
}

/// <summary>
/// The handles of this provider. A handle is the service's id with a one-letter type prefix: <c>d</c> for
/// folders, <c>f</c> for files, <c>w</c> for web links, because the service keeps separate id spaces and
/// resource paths per type. Items in the trash carry a further <c>t</c> in front, so that a trash handle is
/// never mistaken for a live item.
/// </summary>
internal static class BoxIds
{
    /// <summary>The handle of the root folder.</summary>
    public static ItemId Root { get; } = new("d" + BoxConstants.RootFolderId);

    /// <summary>The handle of an item.</summary>
    public static ItemId ToItemId(BoxItemType type, string id) => new(Prefix(type) + id);

    /// <summary>The resource collection of a type.</summary>
    public static string Collection(BoxItemType type) => type switch
    {
        BoxItemType.File => "files",
        BoxItemType.Folder => "folders",
        _ => "web_links",
    };

    /// <summary>The type of a JSON <c>type</c> value; <c>null</c> for anything that is not a file, folder or web link.</summary>
    public static BoxItemType? ParseType(string? type) => type switch
    {
        "file" => BoxItemType.File,
        "folder" => BoxItemType.Folder,
        "web_link" => BoxItemType.WebLink,
        _ => null,
    };

    /// <summary>The JSON <c>type</c> value of a type.</summary>
    public static string TypeName(BoxItemType type) => type switch
    {
        BoxItemType.File => "file",
        BoxItemType.Folder => "folder",
        _ => "web_link",
    };

    /// <summary>Parses a live handle.</summary>
    /// <exception cref="ArgumentException">The handle was not issued by this provider for a live item.</exception>
    public static BoxRef Parse(ItemId item, string? parameterName = null)
    {
        if (TryParse(item, out BoxRef parsed) && !parsed.Trashed)
        {
            return parsed;
        }

        throw new ArgumentException($"'{item}' is not a handle of a Box item.", parameterName ?? nameof(item));
    }

    /// <summary>Parses a handle of an item in the trash.</summary>
    /// <exception cref="ArgumentException">The handle is not a trash handle of this provider.</exception>
    public static BoxRef ParseTrashed(ItemId item, string? parameterName = null)
    {
        if (TryParse(item, out BoxRef parsed) && parsed.Trashed)
        {
            return parsed;
        }

        throw new ArgumentException($"'{item}' is not a handle of an item in the Box trash.", parameterName ?? nameof(item));
    }

    /// <summary>Parses a live or trash handle.</summary>
    public static bool TryParse(ItemId item, out BoxRef parsed)
    {
        string value = item.Value;
        bool trashed = false;
        if (value.Length > 1 && value[0] == 't')
        {
            trashed = true;
            value = value[1..];
        }

        parsed = default;
        if (value.Length < 2)
        {
            return false;
        }

        BoxItemType? type = value[0] switch
        {
            'f' => BoxItemType.File,
            'd' => BoxItemType.Folder,
            'w' => BoxItemType.WebLink,
            _ => null,
        };

        string id = value[1..];
        if (type is null || !IsValidId(id))
        {
            return false;
        }

        parsed = new BoxRef(type.Value, id, trashed);
        return true;
    }

    /// <summary>The service's ids are decimal digits; anything else cannot be a handle of this provider.</summary>
    private static bool IsValidId(string id)
    {
        foreach (char c in id)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return id.Length > 0;
    }

    private static char Prefix(BoxItemType type) => type switch
    {
        BoxItemType.File => 'f',
        BoxItemType.Folder => 'd',
        _ => 'w',
    };
}
