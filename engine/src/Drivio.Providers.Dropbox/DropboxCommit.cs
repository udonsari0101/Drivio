using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox;

/// <summary>How an upload is committed (the <c>CommitInfo</c> of the API).</summary>
internal enum DropboxWriteMode
{
    /// <summary>Do not overwrite: a taken name is a conflict, or with autorename a new name.</summary>
    Add,

    /// <summary>Always overwrite a file at the path.</summary>
    Overwrite,

    /// <summary>Overwrite only while the file still has the given revision.</summary>
    Update,
}

/// <summary>Where an upload goes and under which rule; also the persistent part of a session's resume token.</summary>
/// <param name="Path">The API path of the file.</param>
/// <param name="Mode">The write mode.</param>
/// <param name="Rev">The revision for <see cref="DropboxWriteMode.Update"/>.</param>
/// <param name="Autorename">Whether a conflict picks another name instead of failing.</param>
/// <param name="ClientModified">The modification time to store, whole seconds.</param>
/// <param name="ExpectedHash">A content hash (service algorithm) the caller computed, for the service to check.</param>
internal sealed record DropboxCommit(
    string Path,
    DropboxWriteMode Mode,
    string? Rev,
    bool Autorename,
    DateTimeOffset? ClientModified,
    string? ExpectedHash)
{
    /// <summary>The handle of the file the commit writes, for failures.</summary>
    public ItemId Item => DropboxPaths.FromApi(DropboxPaths.Lower(Path));

    /// <summary>Writes the members of <c>CommitInfo</c> into an object that is already open.</summary>
    public void WriteMembers(Utf8JsonWriter writer)
    {
        writer.WriteString("path", Path);
        writer.WriteStartObject("mode");
        switch (Mode)
        {
            case DropboxWriteMode.Add:
                writer.WriteString(".tag", "add");
                break;
            case DropboxWriteMode.Overwrite:
                writer.WriteString(".tag", "overwrite");
                break;
            default:
                writer.WriteString(".tag", "update");
                writer.WriteString("update", Rev);
                break;
        }

        writer.WriteEndObject();
        writer.WriteBoolean("autorename", Autorename);
        if (ClientModified is { } modified)
        {
            DropboxJson.WriteTime(writer, "client_modified", modified);
        }

        writer.WriteBoolean("mute", false);

        // Strict: a revision mismatch is a conflict also when the file was deleted, and "add" refuses a taken
        // name also when the file there has identical content.
        writer.WriteBoolean("strict_conflict", true);
    }

    /// <summary>The argument document of <c>files/upload</c>.</summary>
    public byte[] UploadArgs() => DropboxJson.Write(writer =>
    {
        writer.WriteStartObject();
        WriteMembers(writer);
        if (ExpectedHash is not null)
        {
            writer.WriteString("content_hash", ExpectedHash);
        }

        writer.WriteEndObject();
    });

    /// <summary>
    /// Turns a write failure into the kind the contract expects for this commit: a conflict in update mode is
    /// a failed version precondition, in overwrite mode a folder in the way, in add mode a taken name.
    /// </summary>
    public StorageException MapWriteFailure(DropboxApiException exception)
    {
        if (!exception.Error.Has("conflict"))
        {
            return exception;
        }

        if (exception.Error.Has("file_ancestor"))
        {
            return exception.WithKind(StorageErrorKind.WrongItemType);
        }

        return Mode switch
        {
            DropboxWriteMode.Update => exception.WithKind(StorageErrorKind.Conflict),
            DropboxWriteMode.Overwrite => exception.WithKind(StorageErrorKind.WrongItemType),
            _ => exception.WithKind(StorageErrorKind.AlreadyExists),
        };
    }

    /// <summary>Whether a text has the shape of a revision of the service (hexadecimal, at least nine digits).</summary>
    public static bool IsRevision(string? value) =>
        value is { Length: >= 9 and <= 64 } && value.All(char.IsAsciiHexDigitLower);
}
