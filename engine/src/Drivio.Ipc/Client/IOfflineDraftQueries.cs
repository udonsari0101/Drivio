using Drivio.Core.Engine;
using Drivio.Core.Providers;

namespace Drivio.Ipc.Client;

/// <summary>
/// The questions of the add and edit form that a user interface can answer by itself, with the provider
/// libraries it loads and the credentials typed into the form: the entries of a remote-choice field
/// (buckets, containers, sites), the folders of the folder browser, and a pasted folder link. An
/// <see cref="EngineClient"/> given one (<see cref="EngineClientOptions.OfflineDraftQueries"/>) asks it when
/// the engine cannot be reached, so that the form keeps working while the engine is stopped or restarting.
/// </summary>
/// <remarks>
/// The members have the contract of the <see cref="IDriveManager"/> members of the same name. They receive
/// the draft with its typed secrets; an implementation keeps them in memory for the call only.
/// </remarks>
public interface IOfflineDraftQueries
{
    /// <summary>Loads the entries of a remote-choice field (<see cref="IDriveManager.ListChoicesAsync"/>).</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="fieldKey">The field.</param>
    /// <param name="request">Paging, search text and progress.</param>
    /// <param name="cancellationToken">Cancels loading.</param>
    /// <returns>The entries or an error.</returns>
    ValueTask<EngineResult<RemoteChoiceList>> ListChoicesAsync(DriveDraft draft, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken);

    /// <summary>Lists the sub-folders of a remote folder (<see cref="IDriveManager.BrowseFoldersAsync"/>).</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="request">Field, source, folder and paging.</param>
    /// <param name="cancellationToken">Cancels loading.</param>
    /// <returns>One page of folders or an error.</returns>
    ValueTask<EngineResult<RemoteFolderPage>> BrowseFoldersAsync(DriveDraft draft, RemoteFolderRequest request, CancellationToken cancellationToken);

    /// <summary>Turns a pasted folder link into a folder reference (<see cref="IDriveManager.ResolveFolderLinkAsync"/>).</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="fieldKey">The remote-folder field.</param>
    /// <param name="link">The pasted text.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The folder or an error.</returns>
    ValueTask<EngineResult<RemoteFolderLink>> ResolveFolderLinkAsync(DriveDraft draft, string fieldKey, string link, CancellationToken cancellationToken);
}
