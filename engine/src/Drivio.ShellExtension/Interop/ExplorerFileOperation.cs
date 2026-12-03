using System.IO;
using System.Runtime.InteropServices;
using Drivio.Core.Engine;

namespace Drivio.Windows;

/// <summary>Queues one Windows Shell transfer on the caller's STA, using the standard progress and conflict dialogs.</summary>
internal static unsafe partial class ExplorerFileOperation
{
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid FileOperationInterface = new("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8");
    private static readonly Guid ShellItemInterface = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int Cancelled = unchecked((int)0x800704C7);
    private const int UserCancelledCopy = unchecked((int)0x80270000);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid iid, out nint item);

    /// <returns>S_OK on completion, S_FALSE if cancelled or aborted, or the failing HRESULT.</returns>
    public static int Transfer(nint owner, ItemOperationKind kind, IReadOnlyList<string> sources, string destinationFolder)
    {
        if (kind is not (ItemOperationKind.Copy or ItemOperationKind.Move) || sources.Count == 0 || !Path.IsPathFullyQualified(destinationFolder))
            return InvalidArgument;

        int hr = CoCreateInstance(FileOperationClass, 0, 1 /* CLSCTX_INPROC_SERVER */, FileOperationInterface, out nint operation);
        if (hr < 0)
            return hr;

        nint destination = 0;
        try
        {
            void** methods = *(void***)operation;
            if (owner != 0)
            {
                // IFileOperation::SetOwnerWindow
                hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)methods[9])(operation, owner);
                if (hr < 0)
                    return hr;
            }

            hr = SHCreateItemFromParsingName(destinationFolder, 0, ShellItemInterface, out destination);
            if (hr < 0)
                return hr;

            // IFileOperation::CopyItem / MoveItem. Queue the entire selection before running it so Windows
            // owns batching, conflict comparisons, cancellation and its native progress window.
            var queue = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int>)methods[kind == ItemOperationKind.Copy ? 16 : 14];
            foreach (string path in sources)
            {
                if (!Path.IsPathFullyQualified(path))
                    return InvalidArgument;
                hr = SHCreateItemFromParsingName(path, 0, ShellItemInterface, out nint item);
                if (hr < 0)
                    return hr;
                try
                {
                    hr = queue(operation, item, destination, 0, 0);
                }
                finally
                {
                    Release(item);
                }
                if (hr < 0)
                    return hr;
            }

            // Keep the Shell's default operation flags. In particular, never suppress native conflict UI
            // or request automatic rename / overwrite on a collision.
            hr = ((delegate* unmanaged[Stdcall]<nint, int>)methods[21])(operation); // PerformOperations
            int aborted = 0;
            int status = ((delegate* unmanaged[Stdcall]<nint, int*, int>)methods[22])(operation, &aborted); // GetAnyOperationsAborted
            if (hr is Cancelled or UserCancelledCopy || (hr >= 0 && status >= 0 && aborted != 0))
                return 1;
            return hr < 0 ? hr : status;
        }
        finally
        {
            if (destination != 0)
                Release(destination);
            Release(operation);
        }
    }

    private static void Release(nint item) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)item)[2])(item);
}
