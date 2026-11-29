using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

internal sealed partial class ItemBrowserViewModel
{
    private static bool HasShareLinkOptions(ShareLinkSupport support) =>
        support.Audiences.Distinct().Count() > 1 || support.Roles.Distinct().Count() > 1 || support.Expiration || support.Password;

    private async Task<bool> CreateShareLinkWithOptionsAsync(IDriveItemService items, ShareLinkSupport support)
    {
        if (SelectedEntry is not { } selected || _shareLinks.ChooseOptions(support) is not { } request)
            return false;

        if ((request.Audience != ShareLinkAudience.Default && !support.Audiences.Contains(request.Audience))
            || (request.Role != ShareLinkRole.Default && !support.Roles.Contains(request.Role))
            || (request.Audience == ShareLinkAudience.ExistingAccess && request.Role != ShareLinkRole.Default)
            || (request.Password is not null && !support.Password)
            || (request.ExpiresUtc is { } expiry && (!support.Expiration || expiry <= DateTimeOffset.UtcNow)))
        {
            StatusText = _text[UiStringKeys.Items.LinkOptionsUnconfirmed];
            return false;
        }

        return await CreateShareLinkAsync(items, selected.Path, request, support.ExpirationByDate).ConfigureAwait(true);
    }

    private async Task<bool> CreateShareLinkAsync(IDriveItemService items, string path, ShareLinkRequest? request, bool expirationByDate = false)
    {
        ActionCancellationToken.ThrowIfCancellationRequested();
        EngineResult<ShareLink> result = await items.CreateShareLinkAsync(path, request, ActionCancellationToken).ConfigureAwait(true);
        if (!await ReportAsync(result.Error).ConfigureAwait(true) || result.Value is not { } link)
            return false;

        if (request is not null && !ConfirmsOptions(link, request, expirationByDate))
        {
            StatusText = _text[UiStringKeys.Items.LinkOptionsUnconfirmed];
            return false;
        }

        ActionCancellationToken.ThrowIfCancellationRequested();
        CopyShareLink(link.Url, UiStringKeys.Items.LinkCreated);
        return false;
    }

    private async Task<bool> ManageShareLinksAsync(IDriveItemService items)
    {
        if (SelectedEntry is not { } selected)
            return false;

        EngineResult<ItemLinks> result = await items.GetLinksAsync(selected.Path, ActionCancellationToken).ConfigureAwait(true);
        if (!await ReportAsync(result.Error).ConfigureAwait(true) || result.Value is not { } listed)
            return false;

        ShareLink[] links = [.. listed.ShareLinks.Where(link => IsWebLink(link.Url))];
        if (links.Length == 0)
        {
            StatusText = _text[UiStringKeys.Explorer.LinkNone];
            return false;
        }

        ActionCancellationToken.ThrowIfCancellationRequested();
        if (_shareLinks.ChooseLinkToRevoke(links) is not { } choice || choice < 0 || choice >= links.Length)
            return false;

        ShareLink link = links[choice];
        if (string.IsNullOrEmpty(link.RevocationMarker))
            return false;

        if (!await _dialogs.ConfirmAsync(selected.Name, _text[UiStringKeys.Items.LinkRevokeConfirm],
                _text[UiStringKeys.Items.LinkRevoke]).ConfigureAwait(true))
            return false;

        ActionCancellationToken.ThrowIfCancellationRequested();
        EngineResult revoked = await items.RevokeShareLinkAsync(selected.Path, link.Id, ActionCancellationToken, link.RevocationMarker).ConfigureAwait(true);
        if (revoked.Error?.StorageKind is StorageErrorKind.Conflict or StorageErrorKind.NotFound)
            StatusText = _text[UiStringKeys.Items.LinkChanged];
        else if (await ReportAsync(revoked).ConfigureAwait(true))
            StatusText = _text[UiStringKeys.Items.LinkRevoked];
        return false;
    }

    private void CopyShareLink(Uri link, string successKey)
    {
        StatusText = _text[!IsWebLink(link) ? UiStringKeys.Explorer.LinkNone
            : _shareLinks.Copy(link) ? successKey : UiStringKeys.Items.LinkCopyFailed];
    }

    private static bool IsWebLink(Uri link) => link.IsAbsoluteUri && link.Scheme is "http" or "https";

    private static bool ConfirmsOptions(ShareLink link, ShareLinkRequest request, bool expirationByDate) =>
        (request.Audience == ShareLinkAudience.Default || request.Audience == link.Audience)
        && (request.Role == ShareLinkRole.Default || request.Role == link.Role)
        && (request.Password is null || link.HasPassword)
        && (request.ExpiresUtc is not { } requested || link.ExpiresUtc is { } actual && actual > DateTimeOffset.UtcNow
            && (expirationByDate ? actual - requested.UtcDateTime.Date == TimeSpan.FromDays(1)
                : (actual - requested).Duration() <= TimeSpan.FromMinutes(1)));
}
