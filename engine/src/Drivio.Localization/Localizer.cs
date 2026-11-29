using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.Localization;

/// <summary>How a <see cref="Localizer"/> starts.</summary>
public sealed record LocalizerOptions
{
    /// <summary>
    /// The culture name of the language to start in (the stored setting), or <see langword="null"/> to follow
    /// the Windows display language. Resolved as <see cref="ILocalizer.SelectLanguage"/> does.
    /// </summary>
    public string? Language { get; init; }

    /// <summary>
    /// The culture name of the Windows display language, used to follow Windows; <see langword="null"/> takes
    /// <see cref="CultureInfo.CurrentUICulture"/> as it is when the localiser is created (later changes of the
    /// thread culture by the user interface do not feed back).
    /// </summary>
    public string? WindowsLanguage { get; init; }

    /// <summary>
    /// The built-in languages to offer, in display order; <see langword="null"/> for
    /// <see cref="BuiltInLanguages.All"/>. When given, the list must contain the fallback language
    /// (<see cref="LanguageSettings.FallbackLanguage"/>) and no culture twice. Meant for tools and tests.
    /// </summary>
    public IReadOnlyList<LanguagePack>? Languages { get; init; }
}

/// <summary>The <see cref="ILocalizer"/> of the product: built-in languages, fallback, custom language file.</summary>
/// <remarks>
/// The texts in force are one immutable snapshot that every read takes as a whole, so that a text and the
/// culture it is formatted in always belong together, also while another thread switches the language.
/// Changes are serialised; a read of the language file runs without holding any lock, and a read that was
/// overtaken by a newer load, a reload or a clear is dropped when it ends.
/// </remarks>
public sealed partial class Localizer : ILocalizer
{
    private static readonly string[] ChangedProperties =
    [
        "Item[]",
        nameof(Culture),
        nameof(IsRightToLeft),
        nameof(LanguageName),
        nameof(FollowsWindows),
        nameof(BaseLanguage),
        nameof(CustomLanguage),
        nameof(CustomLanguageFilePath),
        nameof(CustomLanguageFileResult),
    ];

    private readonly object _gate = new();
    private readonly ILogger _logger;
    private readonly string? _windowsLanguage;
    private readonly IReadOnlyList<LanguagePack> _languages;
    private readonly IReadOnlyList<string> _languageNames;
    private readonly FrozenDictionary<string, LanguagePack> _byName;
    private readonly LanguagePack _fallback;

    private State _state;
    private long _customGeneration;
    private (string Path, long Revision)? _appliedFile;

    /// <summary>Creates a localiser in the language the options name.</summary>
    /// <param name="options">How to start; <see langword="null"/> for the defaults (follow Windows, built-in languages).</param>
    /// <param name="logger">Where to log language changes and language-file outcomes; <see langword="null"/> for none.</param>
    /// <exception cref="ArgumentException"><see cref="LocalizerOptions.Languages"/> is empty, lacks the fallback language or names a culture twice.</exception>
    public Localizer(LocalizerOptions? options = null, ILogger<Localizer>? logger = null)
    {
        options ??= new LocalizerOptions();
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _windowsLanguage = options.WindowsLanguage ?? CultureInfo.CurrentUICulture.Name;

        _languages = options.Languages is { } languages ? [.. languages] : BuiltInLanguages.All;
        var byName = new Dictionary<string, LanguagePack>(StringComparer.OrdinalIgnoreCase);
        foreach (LanguagePack pack in _languages)
        {
            ArgumentNullException.ThrowIfNull(pack, nameof(options));
            if (!byName.TryAdd(pack.CultureName, pack))
            {
                throw new ArgumentException($"The language '{pack.CultureName}' is listed twice.", nameof(options));
            }
        }

        if (!byName.TryGetValue(LanguageSettings.FallbackLanguage, out LanguagePack? fallback))
        {
            throw new ArgumentException($"The languages must include the fallback language '{LanguageSettings.FallbackLanguage}'.", nameof(options));
        }

        _byName = byName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _fallback = fallback;
        _languageNames = [.. _languages.Select(pack => pack.CultureName)];
        AvailableLanguages = [.. _languages.Select(pack => pack.ToLanguageInfo())];

        LanguagePack selected = Resolve(options.Language);
        _state = State.Create(selected, string.IsNullOrWhiteSpace(options.Language), custom: null, customPath: null, customResult: null, this);
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc/>
    public event EventHandler<LocalizerChangedEventArgs>? Changed;

    /// <inheritdoc/>
    public IReadOnlyList<LanguageInfo> AvailableLanguages { get; }

    /// <inheritdoc/>
    public string LanguageName => Current.Selected.CultureName;

    /// <inheritdoc/>
    public bool FollowsWindows => Current.FollowsWindows;

    /// <inheritdoc/>
    public LanguagePack BaseLanguage => Current.Base;

    /// <inheritdoc/>
    public LanguagePack? CustomLanguage => Current.Custom;

    /// <inheritdoc/>
    public CultureInfo Culture => Current.Culture;

    /// <inheritdoc/>
    public bool IsRightToLeft => Current.Culture.TextInfo.IsRightToLeft;

    /// <inheritdoc/>
    public string? CustomLanguageFilePath => Current.CustomPath;

    /// <inheritdoc/>
    public LanguageFileReadResult? CustomLanguageFileResult => Current.CustomResult;

    private State Current => Volatile.Read(ref _state);

    /// <inheritdoc/>
    public string this[string key]
    {
        get
        {
            ArgumentNullException.ThrowIfNull(key);
            return Current.TryGetText(key, out string? text) ? text : Missing(key);
        }
    }

    /// <summary>The text that stands in for a key that no language has: the key between exclamation marks.</summary>
    /// <param name="key">The key.</param>
    /// <returns><c>!key!</c>.</returns>
    public static string Missing(string key) => "!" + key + "!";

    /// <inheritdoc/>
    public bool TryGetText(string key, [MaybeNullWhen(false)] out string text)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Current.TryGetText(key, out text);
    }

    /// <inheritdoc/>
    public string Format(string key, params object?[] arguments)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(arguments);
        State state = Current;
        return state.TryGetText(key, out string? text) ? TextTemplate.Format(text, state.Culture, arguments) : Missing(key);
    }

    /// <inheritdoc/>
    public string Format(string key, IReadOnlyList<object?> arguments)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(arguments);
        State state = Current;
        return state.TryGetText(key, out string? text) ? TextTemplate.Format(text, state.Culture, arguments) : Missing(key);
    }

    /// <inheritdoc/>
    public string Format(string key, IReadOnlyDictionary<string, string> arguments)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(arguments);
        State state = Current;
        if (!state.TryGetText(key, out string? text))
        {
            return Missing(key);
        }

        IReadOnlyList<string> names = TextKeys.GetArguments(key);
        return TextTemplate.Format(text, state.Culture, (int index, string? name, out object? value) =>
        {
            string? argumentName;
            string? raw;
            if (name is null)
            {
                argumentName = index < names.Count ? names[index] : null;
                if (argumentName is null || !arguments.TryGetValue(argumentName, out raw))
                {
                    arguments.TryGetValue(index.ToString(CultureInfo.InvariantCulture), out raw);
                }
            }
            else
            {
                argumentName = name;
                arguments.TryGetValue(name, out raw);
            }

            if (raw is not null)
            {
                value = Present(state, argumentName, raw);
                return true;
            }

            // A value the text may have but was not given reads as "unknown"; a placeholder the text cannot
            // have is left as written, so that the mistake in the text shows.
            bool known = name is null ? index < names.Count : names.Contains(name, StringComparer.Ordinal);
            value = known ? state.Text(UiStringKeys.Common.Unknown) : null;
            return known;
        });
    }

    /// <inheritdoc/>
    public string SelectLanguage(string? cultureName)
    {
        LanguagePack selected = Resolve(cultureName);
        Select(selected, string.IsNullOrWhiteSpace(cultureName));
        return selected.CultureName;
    }

    /// <inheritdoc/>
    public async ValueTask<LanguageFileReadResult> LoadCustomLanguageFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        cancellationToken.ThrowIfCancellationRequested();

        long generation;
        lock (_gate)
        {
            generation = ++_customGeneration;
        }

        LanguageFileReadResult result = await LanguageFileReader.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
        ApplyFileResult(generation, path, result);
        return result;
    }

    /// <inheritdoc/>
    public async ValueTask<LanguageFileReadResult?> ReloadCustomLanguageFileAsync(CancellationToken cancellationToken)
    {
        string? path = Current.CustomPath;
        return path is null ? null : await LoadCustomLanguageFileAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void UseCustomLanguage(LanguagePack? pack)
    {
        Change change;
        lock (_gate)
        {
            _customGeneration++;
            _appliedFile = null;
            State before = _state;
            change = Commit(before, State.Create(before.Selected, before.FollowsWindows, pack, customPath: null, customResult: null, this));
        }

        if (pack is not null)
        {
            Log.CustomLanguageInUse(_logger, pack.CultureName, pack.Count);
        }

        Raise(change);
    }

    /// <inheritdoc/>
    public void ClearCustomLanguage() => UseCustomLanguage(null);

    /// <inheritdoc/>
    public async ValueTask<LanguageFileReadResult?> ApplyAsync(PresentationSettings presentation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(presentation);

        // The engine resolved the language already, with the Windows language the user interface reported.
        Select(Resolve(presentation.Language), presentation.FollowsWindows);

        string? path = presentation.LanguageFilePath;
        if (presentation.LanguageFile != LanguageFileState.Loaded || string.IsNullOrEmpty(path))
        {
            bool inUse;
            lock (_gate)
            {
                inUse = _state.Custom is not null || _state.CustomPath is not null || _appliedFile is not null;
            }

            if (inUse)
            {
                ClearCustomLanguage();
            }

            return null;
        }

        lock (_gate)
        {
            if (_appliedFile == (path, presentation.LanguageFileRevision) && string.Equals(_state.CustomPath, path, StringComparison.Ordinal))
            {
                return null;
            }

            _appliedFile = (path, presentation.LanguageFileRevision);
        }

        return await LoadCustomLanguageFileAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private static object Present(State state, string? argumentName, string raw)
    {
        // By the convention of the contracts' argument names, a value named "bytes" or "<something>.bytes" is a byte count.
        if (argumentName is not null
            && (argumentName == "bytes" || argumentName.EndsWith(".bytes", StringComparison.Ordinal))
            && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long bytes))
        {
            return TextValues.FormatSize(state.Text, state.Culture, bytes);
        }

        return raw;
    }

    private LanguagePack Resolve(string? cultureName)
    {
        // "ko_KR" is accepted for "ko-KR", as in language files.
        string? requested = string.IsNullOrWhiteSpace(cultureName) ? null : cultureName.Trim().Replace('_', '-');
        string name = new LanguageSettings { Language = requested }.Resolve(_windowsLanguage, _languageNames);
        return _byName.TryGetValue(name, out LanguagePack? pack) ? pack : _fallback;
    }

    private void Select(LanguagePack selected, bool followsWindows)
    {
        Change change;
        lock (_gate)
        {
            State before = _state;
            if (ReferenceEquals(before.Selected, selected) && before.FollowsWindows == followsWindows)
            {
                return;
            }

            change = Commit(before, State.Create(selected, followsWindows, before.Custom, before.CustomPath, before.CustomResult, this));
        }

        Log.LanguageSelected(_logger, selected.CultureName, followsWindows);
        Raise(change);
    }

    private void ApplyFileResult(long generation, string path, LanguageFileReadResult result)
    {
        Change change;
        lock (_gate)
        {
            if (generation != _customGeneration)
            {
                Log.LanguageFileSuperseded(_logger);
                return;
            }

            State before = _state;
            change = Commit(before, State.Create(before.Selected, before.FollowsWindows, result.Pack, path, result, this));
        }

        string fileName = Path.GetFileName(path);
        if (result.Succeeded)
        {
            Log.LanguageFileLoaded(_logger, fileName, result.Pack!.CultureName, result.EntryCount, result.Problems.Count);
        }
        else
        {
            Log.LanguageFileNotUsed(_logger, fileName, result.State);
            Log.LanguageFileDetail(_logger, result.Detail);
        }

        Raise(change);
    }

    // Called under the gate: publishes the new state and says what the events should report.
    private Change Commit(State before, State after)
    {
        Volatile.Write(ref _state, after);
        return new Change(
            before.Culture,
            after.Culture,
            LanguageChanged: !ReferenceEquals(before.Selected, after.Selected) || before.FollowsWindows != after.FollowsWindows,
            CustomChanged: !ReferenceEquals(before.Custom, after.Custom),
            FileStateChanged: !ReferenceEquals(before.CustomResult, after.CustomResult) || !string.Equals(before.CustomPath, after.CustomPath, StringComparison.Ordinal));
    }

    private void Raise(Change change)
    {
        if (!change.LanguageChanged && !change.CustomChanged && !change.FileStateChanged)
        {
            return;
        }

        PropertyChangedEventHandler? propertyChanged = PropertyChanged;
        if (propertyChanged is not null)
        {
            foreach (string property in ChangedProperties)
            {
                propertyChanged(this, new PropertyChangedEventArgs(property));
            }
        }

        if (change.LanguageChanged || change.CustomChanged)
        {
            Changed?.Invoke(this, new LocalizerChangedEventArgs(change.PreviousCulture, change.Culture, change.LanguageChanged, change.CustomChanged));
        }
    }

    private readonly record struct Change(
        CultureInfo PreviousCulture,
        CultureInfo Culture,
        bool LanguageChanged,
        bool CustomChanged,
        bool FileStateChanged);

    /// <summary>The texts in force: one immutable snapshot.</summary>
    private sealed class State
    {
        private State(
            LanguagePack selected,
            bool followsWindows,
            LanguagePack? custom,
            LanguagePack @base,
            LanguagePack fallback,
            string? customPath,
            LanguageFileReadResult? customResult)
        {
            Selected = selected;
            FollowsWindows = followsWindows;
            Custom = custom;
            Base = @base;
            Fallback = fallback;
            CustomPath = customPath;
            CustomResult = customResult;
            Culture = custom?.Culture ?? selected.Culture;
        }

        public LanguagePack Selected { get; }

        public bool FollowsWindows { get; }

        public LanguagePack? Custom { get; }

        public LanguagePack Base { get; }

        public LanguagePack Fallback { get; }

        public string? CustomPath { get; }

        public LanguageFileReadResult? CustomResult { get; }

        public CultureInfo Culture { get; }

        public static State Create(
            LanguagePack selected,
            bool followsWindows,
            LanguagePack? custom,
            string? customPath,
            LanguageFileReadResult? customResult,
            Localizer owner)
        {
            // A custom file in a built-in language is completed by that language, not by the selected one,
            // so that its gaps do not show a second language.
            LanguagePack @base = custom is not null ? owner.FindBuiltIn(custom.Culture) ?? selected : selected;
            return new State(selected, followsWindows, custom, @base, owner._fallback, customPath, customResult);
        }

        public bool TryGetText(string key, [MaybeNullWhen(false)] out string text) =>
            (Custom is not null && Custom.TryGetText(key, out text))
            || Base.TryGetText(key, out text)
            || Fallback.TryGetText(key, out text);

        public string Text(string key) => TryGetText(key, out string? text) ? text : Missing(key);
    }

    private LanguagePack? FindBuiltIn(CultureInfo culture) =>
        LanguageSettings.FindAvailableLanguage(culture.Name, _languageNames) is { } name ? _byName[name] : null;

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Interface language {Culture} selected (follows Windows: {FollowsWindows}).")]
        public static partial void LanguageSelected(ILogger logger, string culture, bool followsWindows);

        [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Language file {FileName} loaded: culture {Culture}, {EntryCount} texts, {ProblemCount} problems.")]
        public static partial void LanguageFileLoaded(ILogger logger, string fileName, string culture, int entryCount, int problemCount);

        [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Language file {FileName} cannot be used ({State}); the built-in texts are shown.")]
        public static partial void LanguageFileNotUsed(ILogger logger, string fileName, LanguageFileState state);

        [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Language file detail: {Detail}")]
        public static partial void LanguageFileDetail(ILogger logger, string? detail);

        [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "A language file read was overtaken by a newer request; its result is dropped.")]
        public static partial void LanguageFileSuperseded(ILogger logger);

        [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Custom language {Culture} in use: {EntryCount} texts.")]
        public static partial void CustomLanguageInUse(ILogger logger, string culture, int entryCount);
    }
}
