using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Drivio.Providers.OpenDrive.Api;

/// <summary>
/// The JSON object of a POST or PUT request: the parameters of the call, typed as the API guide types them
/// (text, integer, boolean). Values may be secrets (the password of a sign-in); the body is never logged.
/// </summary>
internal sealed class JsonBody
{
    private readonly List<KeyValuePair<string, object>> _fields = [];

    /// <summary>The parameter names, in order.</summary>
    public IEnumerable<string> Names => _fields.Select(pair => pair.Key);

    public JsonBody Add(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _fields.Add(new(name, value));
        return this;
    }

    public JsonBody Add(string name, long value)
    {
        _fields.Add(new(name, value));
        return this;
    }

    public JsonBody Add(string name, bool value)
    {
        _fields.Add(new(name, value));
        return this;
    }

    /// <summary>Adds a text parameter when it has a value.</summary>
    public JsonBody AddIf(string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            _fields.Add(new(name, value));
        }

        return this;
    }

    /// <summary>The UTF-8 bytes of the object.</summary>
    public byte[] ToBytes()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach ((string name, object value) in _fields)
            {
                switch (value)
                {
                    case string text:
                        writer.WriteString(name, text);
                        break;
                    case long number:
                        writer.WriteNumber(name, number);
                        break;
                    case bool flag:
                        writer.WriteBoolean(name, flag);
                        break;
                    default:
                        writer.WriteString(name, Convert.ToString(value, CultureInfo.InvariantCulture));
                        break;
                }
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>The request content: <c>application/json</c> with a known length.</summary>
    public HttpContent ToContent()
    {
        var content = new ByteArrayContent(ToBytes());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    /// <summary>Names the parameters only; values may be secrets.</summary>
    public override string ToString() => "JsonBody { " + string.Join(", ", Names) + " }";
}
