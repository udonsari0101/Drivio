using System.Net;
using System.Text;

namespace Drivio.Providers.OAuth.Loopback;

/// <summary>Which landing page the browser gets after the redirect.</summary>
public enum SignInPageOutcome
{
    /// <summary>The redirect carried a code and the expected state: the application continues.</summary>
    Success = 0,

    /// <summary>The redirect carried an error, no code, or a state of another sign-in: the application shows why.</summary>
    Failure = 1,
}

/// <summary>
/// The small, neutral page the loopback listener answers the browser's redirect with. Its texts are looked up
/// by string key (<see cref="OAuthStringKeys.LandingPageKeys"/>) through a function supplied by the
/// application; built-in English is used for keys the function does not know.
/// </summary>
/// <remarks>The page has no script, no link, no external resource and no product branding; every text is HTML-encoded.</remarks>
public static class SignInLandingPage
{
    /// <summary>The built-in English texts by key.</summary>
    public static IReadOnlyDictionary<string, string> DefaultTexts { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [OAuthStringKeys.SignInPageTitle] = "Sign-in",
        [OAuthStringKeys.SignInPageSuccess] = "The sign-in is complete.",
        [OAuthStringKeys.SignInPageFailure] = "The sign-in did not complete. The application shows what happened.",
        [OAuthStringKeys.SignInPageClose] = "You can close this window now.",
    }.AsReadOnly();

    /// <summary>Renders the page.</summary>
    /// <param name="outcome">Which page.</param>
    /// <param name="text">Looks a string key up in the user's language; <c>null</c>, or a <c>null</c> or empty answer, for the built-in English.</param>
    /// <returns>The HTML document.</returns>
    public static string Render(SignInPageOutcome outcome, Func<string, string?>? text = null)
    {
        string title = Lookup(OAuthStringKeys.SignInPageTitle, text);
        string message = Lookup(outcome == SignInPageOutcome.Success ? OAuthStringKeys.SignInPageSuccess : OAuthStringKeys.SignInPageFailure, text);
        string close = Lookup(OAuthStringKeys.SignInPageClose, text);

        var html = new StringBuilder(1024);
        html.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<title>").Append(WebUtility.HtmlEncode(title)).Append("</title>")
            .Append("<style>")
            .Append(":root{color-scheme:light dark}")
            .Append("body{font-family:system-ui,'Segoe UI',sans-serif;margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#f5f5f5;color:#1f1f1f}")
            .Append("main{max-width:28rem;padding:2rem;text-align:center}")
            .Append("h1{font-size:1.25rem;font-weight:600;margin:0 0 .75rem}")
            .Append("p{margin:0;color:#555}")
            .Append("@media (prefers-color-scheme:dark){body{background:#1f1f1f;color:#f0f0f0}p{color:#bbb}}")
            .Append("</style></head><body><main>")
            .Append("<h1>").Append(WebUtility.HtmlEncode(message)).Append("</h1>")
            .Append("<p>").Append(WebUtility.HtmlEncode(close)).Append("</p>")
            .Append("</main></body></html>");
        return html.ToString();
    }

    private static string Lookup(string key, Func<string, string?>? text) =>
        text?.Invoke(key) is { Length: > 0 } localized ? localized : DefaultTexts[key];
}
