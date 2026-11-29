using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Drivio.Core.Engine;
using Drivio.ShellExtension.Com;
using Drivio.ShellExtension.Interop;
using Drivio.ShellExtension.Shell;

namespace Drivio.ShellExtension.Handlers;

/// <summary>
/// The command of the modern (Windows 11) context menu: one entry "Drivio" whose sub-commands are the same
/// entries the classic menu draws (EXP-005), built from the marker and the engine's menu. Windows shows it at
/// the top level only for an application with package identity (a sparse package registration, an
/// owner-approved step); without it the command objects exist and are tested in-process.
/// </summary>
[GeneratedComClass]
internal sealed partial class ExplorerCommandRoot : IExplorerCommand, IObjectWithSite
{
    /// <summary>EXPCMDSTATE: enabled.</summary>
    internal const uint ECS_ENABLED = 0x0;

    /// <summary>EXPCMDSTATE: hidden.</summary>
    internal const uint ECS_HIDDEN = 0x2;

    /// <summary>EXPCMDFLAGS: has sub-commands.</summary>
    internal const uint ECF_HASSUBCOMMANDS = 0x1;

    /// <summary>EXPCMDFLAGS: a separator.</summary>
    internal const uint ECF_ISSEPARATOR = 0x8;

    private readonly object _gate = new();
    private Selection? _selection;
    private List<MenuItem> _entries = [];
    private nint _site;

    /// <summary>The sub-commands computed by the last <see cref="GetState"/> (tests).</summary>
    internal IReadOnlyList<MenuItem> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries;
            }
        }
    }

    /// <inheritdoc />
    public int GetTitle(nint items, out nint name)
    {
        name = Win32.CoTaskString(MenuModel.GroupTitle);
        return name == 0 ? Win32.E_FAIL : Win32.S_OK;
    }

    /// <inheritdoc />
    public int GetIcon(nint items, out nint icon)
    {
        icon = 0;
        return Win32.E_NOTIMPL;
    }

    /// <inheritdoc />
    public int GetToolTip(nint items, out nint toolTip)
    {
        toolTip = 0;
        return Win32.E_NOTIMPL;
    }

    /// <inheritdoc />
    public int GetCanonicalName(out Guid name)
    {
        name = ShellExtensionClasses.ExplorerCommand;
        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int GetState(nint items, int okToBeSlow, out uint state)
    {
        state = ECS_HIDDEN;
        try
        {
            if (okToBeSlow == 0)
            {
                return Win32.E_PENDING; // The marker probe and the menu request need the slow path.
            }

            Compute(ComCalls.PathsOf(items));
            lock (_gate)
            {
                state = _entries.Count > 0 ? ECS_ENABLED : ECS_HIDDEN;
            }

            return Win32.S_OK;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.S_OK;
        }
    }

    /// <summary>Computes the sub-commands for a selection given by paths.</summary>
    /// <param name="paths">The selected items (one folder for a background).</param>
    internal void Compute(IReadOnlyList<string> paths)
    {
        Selection? selection = Shell.Selection.Classify(SelectionMode.Items, null, paths, ItemDropEffects.None, MarkerReader.Read, Shell.Selection.IsFolderOnDisk);
        List<MenuItem> entries = selection is not null && ShellPipeClient.Exists(selection.PipeName)
            ? ContextMenuHandler.ContextMenu(selection)
            : [];
        lock (_gate)
        {
            _selection = selection;
            _entries = entries;
        }
    }

    /// <inheritdoc />
    public int Invoke(nint items, nint bindContext) => Win32.E_NOTIMPL;

    /// <inheritdoc />
    public int GetFlags(out uint flags)
    {
        flags = ECF_HASSUBCOMMANDS;
        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int EnumSubCommands(out nint enumerator)
    {
        enumerator = 0;
        try
        {
            Selection? selection;
            List<MenuItem> entries;
            lock (_gate)
            {
                selection = _selection;
                entries = _entries;
            }

            if (selection is null)
            {
                return Win32.E_FAIL;
            }

            return ComServer.GetInterface(new ExplorerCommandEnumerator(entries, selection), ComCalls.IID_IEnumExplorerCommand, out enumerator);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.E_FAIL;
        }
    }

    /// <inheritdoc />
    public int SetSite(nint site)
    {
        if (site != 0)
        {
            Marshal.AddRef(site);
        }

        nint previous = Interlocked.Exchange(ref _site, site);
        if (previous != 0)
        {
            Marshal.Release(previous);
        }

        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int GetSite(in Guid iid, out nint site)
    {
        site = 0;
        nint current = _site;
        return current == 0 ? Win32.E_FAIL : Marshal.QueryInterface(current, iid, out site);
    }
}

/// <summary>One sub-command of the modern menu: an entry, a sub-menu or a separator.</summary>
[GeneratedComClass]
internal sealed partial class ExplorerSubCommand(MenuItem entry, Selection selection) : IExplorerCommand
{
    /// <summary>Replaces the owner window of an invocation (tests); <see langword="null"/> for the foreground window.</summary>
    internal static Func<nint>? OwnerOverride { get; set; }

    /// <summary>True to run invocations at once and silently (tests); otherwise they run on a thread of their own with user interface.</summary>
    internal static bool SilentInvocation { get; set; }

    /// <summary>The entry.</summary>
    internal MenuItem Entry => entry;

    /// <inheritdoc />
    public int GetTitle(nint items, out nint name)
    {
        name = entry.IsSeparator ? 0 : Win32.CoTaskString(entry.Title);
        return entry.IsSeparator ? Win32.S_FALSE : name == 0 ? Win32.E_FAIL : Win32.S_OK;
    }

    /// <inheritdoc />
    public int GetIcon(nint items, out nint icon)
    {
        icon = 0;
        return Win32.E_NOTIMPL;
    }

    /// <inheritdoc />
    public int GetToolTip(nint items, out nint toolTip)
    {
        toolTip = 0;
        return Win32.E_NOTIMPL;
    }

    /// <inheritdoc />
    public int GetCanonicalName(out Guid name)
    {
        name = Guid.Empty;
        return Win32.E_NOTIMPL;
    }

    /// <inheritdoc />
    public int GetState(nint items, int okToBeSlow, out uint state)
    {
        state = ExplorerCommandRoot.ECS_ENABLED;
        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int Invoke(nint items, nint bindContext)
    {
        if (entry.IsGroup || entry.IsSeparator)
        {
            return Win32.E_NOTIMPL;
        }

        try
        {
            nint owner = OwnerOverride?.Invoke() ?? Win32.GetForegroundWindow();
            return ContextMenuHandler.Invoke(entry, selection, owner, SilentInvocation);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.E_FAIL;
        }
    }

    /// <inheritdoc />
    public int GetFlags(out uint flags)
    {
        flags = entry.IsSeparator ? ExplorerCommandRoot.ECF_ISSEPARATOR : entry.IsGroup ? ExplorerCommandRoot.ECF_HASSUBCOMMANDS : 0;
        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int EnumSubCommands(out nint enumerator)
    {
        enumerator = 0;
        return entry.IsGroup
            ? ComServer.GetInterface(new ExplorerCommandEnumerator(entry.Children, selection), ComCalls.IID_IEnumExplorerCommand, out enumerator)
            : Win32.E_NOTIMPL;
    }
}

/// <summary>The enumerator of sub-commands.</summary>
[GeneratedComClass]
internal sealed partial class ExplorerCommandEnumerator(IReadOnlyList<MenuItem> entries, Selection selection) : IEnumExplorerCommand
{
    private int _position;

    /// <inheritdoc />
    public unsafe int Next(uint count, nint commands, nint fetched)
    {
        if (commands == 0)
        {
            return Win32.E_POINTER;
        }

        uint done = 0;
        var target = (nint*)commands;
        while (done < count && _position < entries.Count)
        {
            int hr = ComServer.GetInterface(new ExplorerSubCommand(entries[_position], selection), ComCalls.IID_IExplorerCommand, out nint command);
            if (hr < 0)
            {
                break;
            }

            target[done++] = command;
            _position++;
        }

        if (fetched != 0)
        {
            *(uint*)fetched = done;
        }

        return done == count ? Win32.S_OK : Win32.S_FALSE;
    }

    /// <inheritdoc />
    public int Skip(uint count)
    {
        _position = (int)Math.Min(entries.Count, _position + count);
        return _position < entries.Count ? Win32.S_OK : Win32.S_FALSE;
    }

    /// <inheritdoc />
    public int Reset()
    {
        _position = 0;
        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int Clone(out nint enumerator) =>
        ComServer.GetInterface(new ExplorerCommandEnumerator(entries, selection) { _position = _position }, ComCalls.IID_IEnumExplorerCommand, out enumerator);
}
