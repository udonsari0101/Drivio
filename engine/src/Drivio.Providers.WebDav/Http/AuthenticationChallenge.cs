using System.Net.Http.Headers;
using System.Text;

namespace Drivio.Providers.WebDav.Http;

/// <summary>One challenge of a <c>WWW-Authenticate</c> header: a scheme and its parameters.</summary>
internal sealed class AuthenticationChallenge
{
    private AuthenticationChallenge(string scheme, IReadOnlyDictionary<string, string> parameters)
    {
        Scheme = scheme;
        Parameters = parameters;
    }

    /// <summary>The scheme, as sent (Basic, Digest, NTLM, Negotiate, Bearer, ...).</summary>
    public string Scheme { get; }

    /// <summary>The auth-params, keys compared without regard to case.</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; }

    public bool Is(string scheme) => string.Equals(Scheme, scheme, StringComparison.OrdinalIgnoreCase);

    public string? Get(string name) => Parameters.TryGetValue(name, out string? value) ? value : null;

    /// <summary>The challenges of a 401 response.</summary>
    public static IReadOnlyList<AuthenticationChallenge> FromResponse(HttpResponseMessage response)
    {
        var result = new List<AuthenticationChallenge>();
        foreach (AuthenticationHeaderValue value in response.Headers.WwwAuthenticate)
        {
            result.Add(new AuthenticationChallenge(value.Scheme, ParseParameters(value.Parameter)));
        }

        return result;
    }

    /// <summary>Parses <c>name=value, name="quoted, value"</c> lists; malformed parts are skipped.</summary>
    internal static IReadOnlyDictionary<string, string> ParseParameters(string? text)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
        {
            return parameters;
        }

        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && (text[i] == ',' || char.IsWhiteSpace(text[i])))
            {
                i++;
            }

            int nameStart = i;
            while (i < text.Length && text[i] != '=' && text[i] != ',' && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            string name = text[nameStart..i];
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length || text[i] != '=')
            {
                // A token68 (NTLM / Negotiate data) or garbage: skip to the next comma.
                while (i < text.Length && text[i] != ',')
                {
                    i++;
                }

                continue;
            }

            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            string value;
            if (i < text.Length && text[i] == '"')
            {
                i++;
                var builder = new StringBuilder();
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                    }

                    builder.Append(text[i]);
                    i++;
                }

                i++;
                value = builder.ToString();
            }
            else
            {
                int valueStart = i;
                while (i < text.Length && text[i] != ',')
                {
                    i++;
                }

                value = text[valueStart..i].Trim();
            }

            if (name.Length > 0)
            {
                parameters[name] = value;
            }
        }

        return parameters;
    }
}
