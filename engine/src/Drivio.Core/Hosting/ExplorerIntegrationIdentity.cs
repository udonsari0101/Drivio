namespace Drivio.Core.Hosting;

/// <summary>Stable registration identity of the File Explorer extension shipped with Drivio.</summary>
public static class ExplorerIntegrationIdentity
{
    /// <summary>The classic context-menu and drag-and-drop COM class.</summary>
    public static readonly Guid ContextMenuHandler = new("8D118AC2-D4B1-45EB-A10C-40D8A7398B6D");

    /// <summary>The Windows 11 Explorer command COM class.</summary>
    public static readonly Guid ExplorerCommand = new("D3B13255-8A83-4012-935A-755DB49AE73B");

    /// <summary>The classic per-type handler key name.</summary>
    public const string HandlerName = "Drivio";

    /// <summary>The file name of the optional signed Windows 11 package.</summary>
    public const string SparsePackageFileName = "Drivio.Shell.msix";

    /// <summary>The current user's root for shell classes.</summary>
    public const string ClassesKey = @"Software\Classes";

    /// <summary>The current user's list of approved shell extensions.</summary>
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";

    /// <summary>The description of the classic context-menu class.</summary>
    public const string Description = "Drivio shell extension";

    /// <summary>The classes that use the classic context menu.</summary>
    public static IReadOnlyList<string> ContextMenuClasses { get; } =
        ["*", "Directory", @"Directory\Background", "Folder", "Drive", "InternetShortcut"];

    /// <summary>The classes that use the drag-and-drop menu.</summary>
    public static IReadOnlyList<string> DragDropClasses { get; } = ["Directory", "Folder", "Drive"];

    /// <summary>The current-user registry values written by the native extension.</summary>
    public static IEnumerable<(string SubKey, string? ValueName, string Value)> ClassicRegistrationValues(string modulePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulePath);
        string handler = ContextMenuHandler.ToString("B").ToUpperInvariant();
        string command = ExplorerCommand.ToString("B").ToUpperInvariant();

        yield return ($@"{ClassesKey}\CLSID\{handler}", null, Description);
        yield return ($@"{ClassesKey}\CLSID\{handler}\InprocServer32", null, modulePath);
        yield return ($@"{ClassesKey}\CLSID\{handler}\InprocServer32", "ThreadingModel", "Apartment");
        yield return ($@"{ClassesKey}\CLSID\{command}", null, "Drivio Explorer command");
        yield return ($@"{ClassesKey}\CLSID\{command}\InprocServer32", null, modulePath);
        yield return ($@"{ClassesKey}\CLSID\{command}\InprocServer32", "ThreadingModel", "Apartment");

        foreach (string shellClass in ContextMenuClasses)
            yield return ($@"{ClassesKey}\{shellClass}\shellex\ContextMenuHandlers\{HandlerName}", null, handler);

        foreach (string shellClass in DragDropClasses)
            yield return ($@"{ClassesKey}\{shellClass}\shellex\DragDropHandlers\{HandlerName}", null, handler);

        yield return (ApprovedKey, handler, Description);
    }
}
