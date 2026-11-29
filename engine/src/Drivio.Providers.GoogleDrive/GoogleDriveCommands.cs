using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// The service commands of Google Drive: a native document can be saved as its office format or as PDF. The
/// generic "copy link" and "view on the web" come from <see cref="IShareLinkOperations"/>.
/// </summary>
internal sealed class GoogleDriveCommands : ICustomCommands
{
    /// <summary>Command key: export a native document to its office format.</summary>
    public const string ExportOffice = "google-drive.export.office";

    /// <summary>Command key: export a native document to PDF.</summary>
    public const string ExportPdf = "google-drive.export.pdf";

    private readonly GoogleDriveStorageProvider _owner;

    public GoogleDriveCommands(GoogleDriveStorageProvider owner) => _owner = owner;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProviderCommand>> GetCommandsAsync(IReadOnlyList<ItemId> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        if (items.Count != 1)
        {
            return [];
        }

        DriveFile? document = await TryGetDocumentAsync(items[0], cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return [];
        }

        var commands = new List<ProviderCommand>(2);
        if (_owner.Exports.OfficeFormat(document.MimeType) is { } office)
        {
            commands.Add(new ProviderCommand
            {
                Key = ExportOffice,
                Kind = ProviderCommandKind.Download,
                TitleKey = ProviderStringKeys.Commands.ExportOffice,
                Targets = CommandTargets.NativeDocument,
                Parameter = office.MimeType,
                Execution = CommandExecution.WithProgress,
            });
        }

        if (_owner.Exports.PdfFormat(document.MimeType) is { } pdf)
        {
            commands.Add(new ProviderCommand
            {
                Key = ExportPdf,
                Kind = ProviderCommandKind.Download,
                TitleKey = ProviderStringKeys.Commands.ExportPdf,
                Targets = CommandTargets.NativeDocument,
                Parameter = pdf.MimeType,
                Execution = CommandExecution.WithProgress,
            });
        }

        return commands;
    }

    /// <inheritdoc />
    public async Task<ProviderCommandResult> InvokeAsync(ProviderCommandInvocation invocation, IProgress<BulkProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        if (invocation.CommandKey is not (ExportOffice or ExportPdf))
        {
            throw StorageException.NotSupported("command " + invocation.CommandKey);
        }

        if (invocation.Items.Count != 1)
        {
            throw StorageException.NotSupported("exporting several documents at once");
        }

        ItemId item = invocation.Items[0];
        DriveFile document = await TryGetDocumentAsync(item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotSupported("exporting an item that is not a native document");
        ExportFormat format = (invocation.CommandKey == ExportOffice ? _owner.Exports.OfficeFormat(document.MimeType) : _owner.Exports.PdfFormat(document.MimeType))
            ?? throw StorageException.NotSupported("this export format for this document");
        if (invocation.Parameter is { Length: > 0 } wanted && !string.Equals(wanted, format.MimeType, StringComparison.OrdinalIgnoreCase))
        {
            throw StorageException.NotSupported("this export format for this document");
        }

        progress?.Report(new BulkProgress { Operation = BulkOperationKind.Download, State = BulkOperationState.Started, ItemsTotal = 1, CurrentSource = document.Name });
        Stream content = await _owner.OpenReadAsync(item, 0, null, new ReadOptions { ExportMimeType = format.MimeType, Sequential = true }, cancellationToken).ConfigureAwait(false);
        progress?.Report(new BulkProgress { Operation = BulkOperationKind.Download, State = BulkOperationState.Completed, ItemsTotal = 1, ItemsDone = 1 });
        return new ProviderCommandResult { Download = new CommandDownload(content, SuggestedName(document.Name, format.Extension), format.MimeType) };
    }

    /// <summary>A file name for an exported document: its name without characters Windows refuses, with the format's extension.</summary>
    internal static string SuggestedName(string? name, string extension)
    {
        string baseName = string.IsNullOrWhiteSpace(name) ? "document" : name.Trim();
        char[] invalid = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];
        var builder = new System.Text.StringBuilder(baseName.Length + extension.Length);
        foreach (char c in baseName)
        {
            builder.Append(c < ' ' || invalid.Contains(c) ? '_' : c);
        }

        string result = builder.ToString().TrimEnd('.', ' ');
        if (result.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return result;
        }

        return (result.Length == 0 ? "document" : result) + extension;
    }

    private async Task<DriveFile?> TryGetDocumentAsync(ItemId item, CancellationToken cancellationToken)
    {
        if (!DriveHandle.TryParse(item, out DriveHandle handle) || handle.IsVirtual)
        {
            return null;
        }

        DriveFile? file = await _owner.Api.TryGetFileAsync(handle.ContentId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed)
        {
            throw StorageException.NotFound(item);
        }

        return DriveMimeTypes.IsNativeDocument(file.MimeType) ? file : null;
    }
}
