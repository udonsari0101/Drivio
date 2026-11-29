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
}
