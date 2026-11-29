using Drivio.Core.Providers;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// Switches for tests: the in-process fake service stands in for the API and the sign-in service, and waits
/// can be shortened. Never set in the product.
/// </summary>
internal sealed record GraphTestHooks
{
    /// <summary>Replaces the API base address of every cloud (ending with '/').</summary>
    public Uri? ApiBase { get; init; }

    /// <summary>Replaces the sign-in base address of every cloud (ending with '/').</summary>
    public Uri? LoginBase { get; init; }

    /// <summary>Replaces the SharePoint REST origin for fake-server tests only.</summary>
    public Uri? SharePointRestBase { get; init; }

    /// <summary>Replaces <see cref="GraphConstants.CopyPollInitialDelay"/>.</summary>
    public TimeSpan? CopyPollDelay { get; init; }

    /// <summary>Replaces <see cref="GraphConstants.DownloadUrlLifetime"/>.</summary>
    public TimeSpan? DownloadUrlLifetime { get; init; }
}

/// <summary>The addresses one drive talks to, resolved from its catalogue entry.</summary>
/// <param name="Cloud">The national cloud of the entry.</param>
/// <param name="ApiBase">The base address of Graph v1.0 (ending with '/').</param>
/// <param name="SignIn">The sign-in description of the entry (drive or site, in its cloud).</param>
/// <param name="MountsSite">Whether the entry mounts a SharePoint site (<see cref="PresetKeys.Resource"/> <c>site</c>).</param>
/// <param name="Business">Whether the entry is for work or school accounts (<see cref="PresetKeys.AccountType"/> <c>business</c>).</param>
internal sealed record GraphEndpoints(GraphNationalCloud Cloud, Uri ApiBase, OAuthServiceDescription SignIn, bool MountsSite, bool Business)
{
    /// <summary>Resolves the addresses of a catalogue entry of the family.</summary>
    /// <param name="descriptor">The entry.</param>
    /// <param name="hooks">Test switches; <c>null</c> in the product.</param>
    public static GraphEndpoints Resolve(ProviderDescriptor descriptor, GraphTestHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        GraphNationalCloud cloud = GraphNationalClouds.ForDescriptor(descriptor);
        bool site = string.Equals(descriptor.Preset.GetValue(PresetKeys.Resource), "site", StringComparison.Ordinal);
        bool business = string.Equals(descriptor.Preset.GetValue(PresetKeys.AccountType), "business", StringComparison.Ordinal);

        Uri api = hooks?.ApiBase ?? WithSlash(descriptor.Preset.GetValue(PresetKeys.ApiEndpoint)) ?? cloud.ApiBase;
        OAuthServiceDescription signIn = cloud.GetSignIn(site);
        Uri? login = hooks?.LoginBase;
        if (login is null && WithSlash(descriptor.Preset.GetValue(PresetKeys.LoginEndpoint)) is { } presetLogin && presetLogin != cloud.LoginBase)
        {
            login = presetLogin;
        }

        if (login is not null)
        {
            string authority = login.AbsoluteUri.TrimEnd('/') + "/" + OAuthServiceDescription.TenantPlaceholder + "/oauth2/v2.0/";
            signIn = signIn with
            {
                AuthorizationEndpoint = new Uri(authority + "authorize"),
                TokenEndpoint = new Uri(authority + "token"),
            };
        }

        return new GraphEndpoints(cloud, api, signIn, site, business);
    }

    private static Uri? WithSlash(string? address) =>
        string.IsNullOrWhiteSpace(address) ? null : new Uri(address.Trim().TrimEnd('/') + "/");
}
