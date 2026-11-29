using Drivio.Core.Engine;

namespace Drivio.Localization;

/// <summary>What can be wrong with a custom language file. The numeric values are stable.</summary>
public enum LanguageFileProblemKind
{
    /// <summary>The file does not exist. The file is not used.</summary>
    NotFound = 1,

    /// <summary>The file cannot be opened or read (access rights, in use, a device error). The file is not used.</summary>
    Unreadable = 2,

    /// <summary>The file is larger than <see cref="LanguageFileReader.MaxFileBytes"/>. The file is not used.</summary>
    TooLarge = 3,

    /// <summary>The content is not JSON. The file is not used.</summary>
    NotJson = 10,

    /// <summary>The top level of the file is not a JSON object. The file is not used.</summary>
    RootNotObject = 11,

    /// <summary>The <c>culture</c> entry is missing, empty or not text. The file is not used.</summary>
    CultureMissing = 12,

    /// <summary>The <c>culture</c> entry is not the name of a culture. The file is not used.</summary>
    CultureInvalid = 13,

    /// <summary>The <c>strings</c> entry is missing or is not an object. The file is not used.</summary>
    StringsMissing = 14,

    /// <summary>The <c>displayName</c> entry is present but not text. The culture's own name is shown instead.</summary>
    DisplayNameInvalid = 20,

    /// <summary>The product has no text with this key. The entry is ignored.</summary>
    UnknownKey = 30,

    /// <summary>A key appears more than once. The last text is used.</summary>
    DuplicateKey = 31,

    /// <summary>The value of a key is not text. The entry is ignored.</summary>
    NotText = 32,

    /// <summary>The text of a key is empty or blank. The entry is ignored; the built-in text is shown.</summary>
    EmptyText = 33,

    /// <summary>A text uses a placeholder for a value that is not passed to it. The text is used; the placeholder is shown as written.</summary>
    UnknownPlaceholder = 40,

    /// <summary>A text has a brace that neither belongs to a placeholder nor is doubled. The text is used; the brace is shown as written.</summary>
    MalformedPlaceholder = 41,
}

/// <summary>One problem found while a custom language file was read.</summary>
/// <remarks>
/// The problem carries a string key and its arguments, so that the settings can list the problems in the
/// user's language, and an English line for the log.
/// </remarks>
public sealed record LanguageFileProblem
{
    /// <summary>What is wrong.</summary>
    public required LanguageFileProblemKind Kind { get; init; }

    /// <summary>The string key of the entry concerned; <see langword="null"/> for a problem of the file as a whole.</summary>
    public string? Key { get; init; }

    /// <summary>The values for the placeholders of the text of <see cref="MessageKey"/>, in order. Never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>One English line for the log. Not user-interface text.</summary>
    public required string Detail { get; init; }

    /// <summary>True when the problem keeps the whole file from being used.</summary>
    public bool IsFatal => Kind < LanguageFileProblemKind.DisplayNameInvalid;

    /// <summary>The string key of the message for the problem: a key of <see cref="UiStringKeys.LanguageFile"/>.</summary>
    public string MessageKey => Kind switch
    {
        LanguageFileProblemKind.NotFound => UiStringKeys.LanguageFile.ProblemNotFound,
        LanguageFileProblemKind.Unreadable => UiStringKeys.LanguageFile.ProblemUnreadable,
        LanguageFileProblemKind.TooLarge => UiStringKeys.LanguageFile.ProblemTooLarge,
        LanguageFileProblemKind.NotJson => UiStringKeys.LanguageFile.ProblemNotJson,
        LanguageFileProblemKind.RootNotObject => UiStringKeys.LanguageFile.ProblemRootNotObject,
        LanguageFileProblemKind.CultureMissing => UiStringKeys.LanguageFile.ProblemCultureMissing,
        LanguageFileProblemKind.CultureInvalid => UiStringKeys.LanguageFile.ProblemCultureInvalid,
        LanguageFileProblemKind.StringsMissing => UiStringKeys.LanguageFile.ProblemStringsMissing,
        LanguageFileProblemKind.DisplayNameInvalid => UiStringKeys.LanguageFile.ProblemDisplayNameInvalid,
        LanguageFileProblemKind.UnknownKey => UiStringKeys.LanguageFile.ProblemUnknownKey,
        LanguageFileProblemKind.DuplicateKey => UiStringKeys.LanguageFile.ProblemDuplicateKey,
        LanguageFileProblemKind.NotText => UiStringKeys.LanguageFile.ProblemNotText,
        LanguageFileProblemKind.EmptyText => UiStringKeys.LanguageFile.ProblemEmptyText,
        LanguageFileProblemKind.UnknownPlaceholder => UiStringKeys.LanguageFile.ProblemUnknownPlaceholder,
        LanguageFileProblemKind.MalformedPlaceholder => UiStringKeys.LanguageFile.ProblemMalformedPlaceholder,
        _ => UiStringKeys.LanguageFile.ProblemUnreadable,
    };
}

/// <summary>The outcome of reading a custom language file.</summary>
public sealed record LanguageFileReadResult
{
    /// <summary>
    /// What became of the file, in the terms of the engine surface: <see cref="LanguageFileState.Loaded"/>,
    /// <see cref="LanguageFileState.NotFound"/>, <see cref="LanguageFileState.Unreadable"/> or
    /// <see cref="LanguageFileState.InvalidFormat"/>; <see cref="LanguageFileState.None"/> when there was no
    /// file to read.
    /// </summary>
    public required LanguageFileState State { get; init; }

    /// <summary>The texts of the file, for <see cref="LanguageFileState.Loaded"/>; otherwise <see langword="null"/>.</summary>
    public LanguagePack? Pack { get; init; }

    /// <summary>
    /// The problems found, in the order they were met; at most <see cref="LanguageFileReader.MaxReportedProblems"/>
    /// (the counts below stay exact). Empty for a file without fault. Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<LanguageFileProblem> Problems { get; init; } = [];

    /// <summary>The number of texts the file supplies.</summary>
    public int EntryCount => Pack?.Count ?? 0;

    /// <summary>The number of entries whose key the product does not know (ignored).</summary>
    public int UnknownKeyCount { get; init; }

    /// <summary>The number of entries that were ignored for any reason: unknown key, value that is not text, empty text.</summary>
    public int IgnoredEntryCount { get; init; }

    /// <summary>True when the file is in use.</summary>
    public bool Succeeded => State == LanguageFileState.Loaded;

    /// <summary>The string key of the message for a state that is not a success (<see cref="EngineStringKeys.LanguageFile"/>); <see langword="null"/> for a success.</summary>
    public string? MessageKey => EngineStringKeys.LanguageFile(State);

    /// <summary>One English line for the log: the problem that keeps the file from being used; <see langword="null"/> when there is none.</summary>
    public string? Detail => Problems.FirstOrDefault(problem => problem.IsFatal)?.Detail;

    /// <summary>Converts the outcome into the answer of the engine surface.</summary>
    /// <returns>State, counts and detail as a <see cref="LanguageFileResult"/>; its settings update is left unset.</returns>
    public LanguageFileResult ToEngineResult() => new()
    {
        State = State,
        EntryCount = EntryCount,
        UnknownKeyCount = UnknownKeyCount,
        Detail = Detail,
    };
}
