using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.Dropbox.Api;

/// <summary>The namespaces of an account (<c>root_info</c>).</summary>
/// <param name="Kind"><c>user</c> for an account whose root is its home, <c>team</c> for a member of a team with a team space.</param>
/// <param name="RootNamespaceId">The namespace at the top of everything the account sees (the team space for team members).</param>
/// <param name="HomeNamespaceId">The account's own namespace (the member folder for team members).</param>
internal sealed record DropboxRoot(string Kind, string RootNamespaceId, string HomeNamespaceId)
{
    /// <summary>Whether the root differs from the home namespace: a member of a team with a team space.</summary>
    public bool HasTeamSpace => !string.Equals(RootNamespaceId, HomeNamespaceId, StringComparison.Ordinal);

    /// <summary>Reads a <c>RootInfo</c> document; <c>null</c> when it is incomplete.</summary>
    public static DropboxRoot? Read(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value)
        {
            return null;
        }

        string? root = DropboxJson.String(value, "root_namespace_id");
        string? home = DropboxJson.String(value, "home_namespace_id");
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(home))
        {
            return null;
        }

        return new DropboxRoot(DropboxJson.Tag(value) ?? "user", root, home);
    }
}

/// <summary>The signed-in account (<c>users/get_current_account</c>).</summary>
internal sealed record DropboxAccount
{
    /// <summary>The account id.</summary>
    public string? AccountId { get; init; }

    /// <summary>The display name.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The e-mail address.</summary>
    public string? Email { get; init; }

    /// <summary><c>basic</c>, <c>pro</c> or <c>business</c>.</summary>
    public required string AccountType { get; init; }

    /// <summary>The team's name for team members.</summary>
    public string? TeamName { get; init; }

    /// <summary>Whether the account is a member of a team.</summary>
    public bool IsTeamMember { get; init; }

    /// <summary>The namespaces.</summary>
    public required DropboxRoot Root { get; init; }

    /// <summary>Reads the account document.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Transient"/> when the document lacks the root namespaces.</exception>
    public static DropboxAccount Read(JsonElement account)
    {
        DropboxRoot root = DropboxRoot.Read(DropboxJson.Child(account, "root_info"))
            ?? throw new StorageException(StorageErrorKind.Transient, "The account answer of Dropbox lacks the root namespaces.");
        string? email = DropboxJson.String(account, "email");
        string? name = DropboxJson.Child(account, "name") is { } names ? DropboxJson.String(names, "display_name") : null;
        JsonElement? team = DropboxJson.Child(account, "team");
        return new DropboxAccount
        {
            AccountId = DropboxJson.String(account, "account_id"),
            DisplayName = !string.IsNullOrWhiteSpace(email) ? email : !string.IsNullOrWhiteSpace(name) ? name : "Dropbox",
            Email = string.IsNullOrWhiteSpace(email) ? null : email,
            AccountType = DropboxJson.Child(account, "account_type") is { } type ? DropboxJson.Tag(type) ?? "basic" : "basic",
            TeamName = team is { } t ? DropboxJson.String(t, "name") : null,
            IsTeamMember = team is not null || DropboxJson.String(account, "team_member_id") is not null,
            Root = root,
        };
    }

    /// <summary>The account for display.</summary>
    public AccountInfo ToAccountInfo() => new()
    {
        Id = AccountId,
        DisplayName = DisplayName,
        Email = Email,
        Organization = TeamName,
    };

    /// <summary>Hides the personal values.</summary>
    public override string ToString() => $"DropboxAccount {{ AccountType = {AccountType}, IsTeamMember = {IsTeamMember}, TeamSpace = {Root.HasTeamSpace} }}";
}
