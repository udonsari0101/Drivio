using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Drivio.Core.Providers;

namespace Drivio.Localization;

/// <summary>Offline setup instructions and catalog fields for the selected storage.</summary>
public static class StorageGuide
{
    private const string ResourcePrefix = "Drivio.Localization.StorageGuides.";
    private static readonly Lazy<GuideCatalog> Catalog = new(LoadCatalog);

    /// <summary>Writes a guide next to other local Drivio help and returns the file path.</summary>
    public static string Write(string storageKey, ILocalizer text, bool hasRegistrationEditor = true)
    {
        ProviderDescriptor descriptor = StorageCatalog.Get(storageKey);
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Drivio", "help");
        Directory.CreateDirectory(folder);
        string language = text.Culture.TwoLetterISOLanguageName;
        string file = Path.Combine(folder, $"storage.{descriptor.Key}-{language}.html");
        string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, Build(descriptor, text, hasRegistrationEditor), Encoding.UTF8);
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        return file;
    }

    /// <summary>Builds a standalone HTML guide without using anything from a user's drive configuration.</summary>
    public static string Build(ProviderDescriptor descriptor, ILocalizer text, bool hasRegistrationEditor = true)
    {
        bool korean = text.Culture.TwoLetterISOLanguageName == "ko";
        string language = korean ? "ko" : "en";
        string L(string en, string ko) => korean ? ko : en;
        string title = Encode(descriptor.DisplayName + L(" setup guide", " 연결 가이드"));
        var page = new StringBuilder("<!doctype html><html lang=\"").Append(language)
            .Append("\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>")
            .Append(title).Append("</title><style>:root{color-scheme:light dark}body{font:16px/1.6 system-ui,sans-serif;margin:2rem auto;max-width:48rem;padding:0 1rem}h1,h2{line-height:1.25}section{margin:2rem 0}li{margin:.4rem 0}dt{font-weight:650;margin-top:.75rem}dd{margin:0 0 .5rem}code{overflow-wrap:anywhere}</style>")
            .Append("</head><body><main><h1>").Append(title).Append("</h1>");

        if (!descriptor.IsImplementable)
        {
            string note = descriptor.NoteKey is { } key ? text[key]
                : L("This storage is not available for mounting in Drivio.", "Drivio에서 이 저장소를 마운트할 수 없습니다.");
            return page.Append("<p>").Append(Encode(note)).Append("</p></main></body></html>").ToString();
        }

        JsonElement family = Localized(Catalog.Value.Families.GetValueOrDefault(descriptor.Family), language);
        JsonElement storage = Localized(Catalog.Value.Storages.GetValueOrDefault(descriptor.Key), language);
        if (!hasRegistrationEditor && StorageCatalog.FindApplication(descriptor.Application) is { IsOptional: false })
        {
            page.Append("<p>").Append(Encode(L(
                "Complete the application registration in the Windows client. This client can connect when the engine already has that registration.",
                "애플리케이션 등록은 Windows 앱에서 진행하십시오. 이 앱은 엔진에 등록 정보가 이미 있는 경우 연결할 수 있습니다."))).Append("</p>");
        }

        AppendList(L("Connection steps", "연결 순서"), "ol", ReadItems(family, "steps"));
        AppendList(L("Settings for this service", "이 서비스의 추가 설정"), "ol", ReadItems(storage, "steps"));

        ProviderPreset preset = descriptor.Preset;
        var defaults = new List<string>();
        if (preset.EndpointTemplate is { } endpoint) defaults.Add(L("Endpoint or pattern", "엔드포인트 또는 형식") + " · " + endpoint);
        if (preset.DefaultRegion is { } region) defaults.Add(L("Initial region", "초기 리전") + " · " + region);
        if (preset.SecurePort is { } securePort) defaults.Add(L("Secure port", "보안 연결 포트") + " · " + securePort.ToString(CultureInfo.InvariantCulture));
        if (preset.PlainPort is { } plainPort) defaults.Add(L("Plain port", "일반 연결 포트") + " · " + plainPort.ToString(CultureInfo.InvariantCulture));
        if (preset.Path is { Length: > 0 } path) defaults.Add(L("Remote path", "원격 경로") + " · " + path);
        AppendList(L("Drivio preset defaults", "Drivio 프리셋 기본값"), "ul", defaults);

        AppendFields(L("Connection fields", "연결 화면 입력값"), descriptor.Fields);
        if (StorageCatalog.FindApplication(descriptor.Application) is { } application)
        {
            AppendFields(L("Application registration fields", "애플리케이션 등록 입력값"), application.Fields);
        }

        AppendList(L("Available locations", "선택할 수 있는 위치"), "ul",
            descriptor.SubKinds.Where(kind => kind.IsSelectable).Select(kind => text[kind.LabelKey]));
        AppendList(L("Troubleshooting", "오류 해결"), "ul", ReadItems(family, "problems").Concat(ReadItems(storage, "problems")));

        var links = ReadLinks(family).Concat(ReadLinks(storage)).DistinctBy(link => link.Url).ToArray();
        if (links.Length > 0)
        {
            BeginSection(L("Official documentation", "공식 문서"));
            page.Append("<ul>");
            foreach (var (label, url) in links)
                page.Append("<li><a href=\"").Append(Encode(url.AbsoluteUri)).Append("\">").Append(Encode(label)).Append("</a></li>");
            page.Append("</ul></section>");
        }

        return page.Append("</main></body></html>").ToString();

        void BeginSection(string heading) => page.Append("<section><h2>").Append(Encode(heading)).Append("</h2>");

        void AppendList(string heading, string listTag, IEnumerable<string> values)
        {
            string[] entries = values.ToArray();
            if (entries.Length == 0) return;
            BeginSection(heading);
            page.Append('<').Append(listTag).Append('>');
            foreach (string entry in entries)
                page.Append("<li>").Append(Encode(entry)).Append("</li>");
            page.Append("</").Append(listTag).Append("></section>");
        }

        void AppendFields(string heading, IReadOnlyList<ProviderField> fields)
        {
            ProviderField[] visible = fields.Where(field => field.IsPersisted && field.Group != ProviderFieldGroup.Advanced).ToArray();
            if (visible.Length == 0) return;
            BeginSection(heading);
            page.Append("<dl>");
            foreach (ProviderField field in visible)
            {
                page.Append("<dt>").Append(Encode(text[field.LabelKey])).Append("</dt>");
                if ((field.HelpKey ?? field.DescriptionKey) is { } description)
                    page.Append("<dd>").Append(Encode(text[description])).Append("</dd>");
                if (!field.IsSecret && field.Example is { Length: > 0 } example)
                    page.Append("<dd>").Append(Encode(L("Example", "예시"))).Append(" <code>").Append(Encode(example)).Append("</code></dd>");
            }
            page.Append("</dl></section>");
        }
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static JsonElement Localized(JsonElement entry, string language) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(language, out JsonElement translation) ? translation : default;

    private static IEnumerable<string> ReadItems(JsonElement entry, string key) =>
        Elements(entry, key).Select(item => item.GetString()!);

    private static IEnumerable<(string Label, Uri Url)> ReadLinks(JsonElement entry)
    {
        foreach (JsonElement link in Elements(entry, "links"))
        {
            if (link.GetProperty("label").GetString() is { } label
                && Uri.TryCreate(link.GetProperty("url").GetString(), UriKind.Absolute, out Uri? url)
                && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0)
                yield return (label, url);
        }
    }

    private static JsonElement[] Elements(JsonElement entry, string key) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(key, out JsonElement array) ? [.. array.EnumerateArray()] : [];

    private static GuideCatalog LoadCatalog()
    {
        var assembly = typeof(StorageGuide).Assembly;
        var catalog = new GuideCatalog(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        foreach (string name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            using Stream resource = assembly.GetManifestResourceStream(name)!;
            using JsonDocument document = JsonDocument.Parse(resource);
            Add("families", catalog.Families);
            Add("storages", catalog.Storages);

            void Add(string group, Dictionary<string, JsonElement> target)
            {
                if (document.RootElement.TryGetProperty(group, out JsonElement entries))
                    foreach (JsonProperty entry in entries.EnumerateObject()) target.Add(entry.Name, entry.Value.Clone());
            }
        }

        return catalog;
    }

    private sealed record GuideCatalog(Dictionary<string, JsonElement> Families, Dictionary<string, JsonElement> Storages);
}
