namespace Drivio.Core.FileSystem;

/// <summary>The operations a behaviour rule can be limited to.</summary>
[Flags]
public enum PolicyOperations
{
    /// <summary>No operation; a rule with this value never matches.</summary>
    None = 0,

    /// <summary>Resolving a name without opening it (existence and attribute probes).</summary>
    Lookup = 1 << 0,

    /// <summary>Opening an existing item.</summary>
    Open = 1 << 1,

    /// <summary>Creating an item.</summary>
    Create = 1 << 2,

    /// <summary>Reading content.</summary>
    Read = 1 << 3,

    /// <summary>Writing content, resizing, overwriting.</summary>
    Write = 1 << 4,

    /// <summary>Deleting an item.</summary>
    Delete = 1 << 5,

    /// <summary>Renaming or moving an item; evaluated for the old and for the new name.</summary>
    Rename = 1 << 6,

    /// <summary>Listing a folder; the rule is evaluated for each entry's name.</summary>
    List = 1 << 7,

    /// <summary>Changing attributes or time stamps.</summary>
    SetInfo = 1 << 8,

    /// <summary>Uploading the item's content (evaluated when an upload is scheduled, for the process that made the changes).</summary>
    Upload = 1 << 9,

    /// <summary>Every operation.</summary>
    All = Lookup | Open | Create | Read | Write | Delete | Rename | List | SetInfo | Upload,
}

/// <summary>The kinds of item a behaviour rule applies to.</summary>
[Flags]
public enum PolicyItemKinds
{
    /// <summary>Neither; a rule with this value never matches.</summary>
    None = 0,

    /// <summary>Files.</summary>
    Files = 1 << 0,

    /// <summary>Folders.</summary>
    Directories = 1 << 1,

    /// <summary>Files and folders.</summary>
    All = Files | Directories,
}

/// <summary>
/// What a behaviour rule changes. Flags combine freely within one rule; contradictory combinations are
/// resolved as stated on the members.
/// </summary>
[Flags]
public enum FilePolicyEffects
{
    /// <summary>
    /// No special behaviour. A rule with this value is an explicit exception: because the first matching
    /// rule decides, it shields what it matches from the rules after it.
    /// </summary>
    None = 0,

    /// <summary>The operation is refused with <see cref="VfsStatus.AccessDenied"/>. Overrides every other flag.</summary>
    DenyAccess = 1 << 0,

    /// <summary>
    /// Metadata stays visible, but reading content is refused with <see cref="VfsStatus.AccessDenied"/>:
    /// the item can be seen and listed, not downloaded. For scanners and indexers that would otherwise pull
    /// every file.
    /// </summary>
    DenyContentRead = 1 << 1,

    /// <summary>Creating, changing, renaming and deleting are refused with <see cref="VfsStatus.AccessDenied"/>.</summary>
    DenyWrite = 1 << 2,

    /// <summary>
    /// Content is served only from the local cache; a read of something that is not cached fails with
    /// <see cref="VfsStatus.FileNotAvailable"/> and starts no download. Weaker than
    /// <see cref="DenyContentRead"/>, which wins when both are set.
    /// </summary>
    CachedContentOnly = 1 << 3,

    /// <summary>
    /// The name is reported as not existing (<see cref="VfsStatus.ObjectNameNotFound"/>) and left out of
    /// listings, without asking the storage - even if such an item exists remotely. For names that only
    /// cause useless requests.
    /// </summary>
    ReportNotFound = 1 << 4,

    /// <summary>
    /// The name is resolved from metadata already in memory only: it exists if the cached listing of its
    /// folder contains it, and is reported as not existing otherwise, without asking the storage. For
    /// names that the shell probes in every folder it shows.
    /// </summary>
    CachedMetadataOnly = 1 << 5,

    /// <summary>
    /// A file created under this name is kept only in the drive's local store and never uploaded
    /// (<see cref="NodeFlags.LocalOnly"/>). When it is later renamed to a name the rule does not match, it
    /// becomes an ordinary file and is uploaded. An item of that name that already exists in the storage is
    /// not affected. For lock files and scratch files of editors.
    /// </summary>
    KeepLocal = 1 << 6,

    /// <summary>The item can be opened by name but is left out of listings (<see cref="NodeFlags.HiddenFromListing"/>).</summary>
    HideFromListing = 1 << 7,

    /// <summary>Reads through the handle never trigger read-ahead: exactly the requested ranges are fetched.</summary>
    NoReadAhead = 1 << 8,

    /// <summary>Operations are not reported to the process monitor and do not light the read / write indicators.</summary>
    SuppressActivity = 1 << 9,

    /// <summary>
    /// "Save by rename": when a file matched by the rule is renamed onto an existing file, or an existing
    /// file is renamed to a matching name and a new file then takes its place, the storage's original item
    /// is kept and only its content is replaced, so that its identity, sharing and version history survive
    /// an editor's save sequence. Without the flag the same happens whenever the volume recognises the
    /// sequence on its own; the flag forces it for the names concerned.
    /// </summary>
    SafeSaveReplace = 1 << 10,

    /// <summary>The upload of a matching file is always deferred, whatever <see cref="VolumeWriteOptions.Mode"/> says.</summary>
    DeferUpload = 1 << 11,

    /// <summary>The upload of a matching file is always synchronous, whatever <see cref="VolumeWriteOptions.Mode"/> says. Wins over <see cref="DeferUpload"/>.</summary>
    SynchronousUpload = 1 << 12,

    /// <summary>No collaboration lock is taken for a matching file even when <see cref="FileLockOptions.Enabled"/> is on.</summary>
    SkipFileLock = 1 << 13,

    /// <summary>
    /// Files are presented to the matching program with <see cref="NodeAttributes.Offline"/>, whatever
    /// <see cref="PresentationOptions.AllowPreviews"/> says, so that it refrains from opening them on its own.
    /// </summary>
    ReportOffline = 1 << 14,
}

/// <summary>
/// One behaviour rule: "when this program does these operations on items with this name, behave like that".
/// Plain data; evaluated by <see cref="FilePolicyMatcher"/>.
/// </summary>
/// <remarks>
/// <para><b>Patterns.</b> A pattern is one or more wildcard expressions separated by semicolons; it matches
/// when any expression matches. An expression uses <c>*</c> (any run of characters, including none) and
/// <c>?</c> (exactly one character); every other character stands for itself. Matching ignores letter case
/// and always covers the whole text. Spaces around an expression are not trimmed. An empty expression never
/// matches.</para>
/// <para><b>Process pattern.</b> Matched against the image file name of the calling process
/// (<c>winword.exe</c>), or against its full path when the expression contains a backslash. A rule with a
/// process pattern does not match when the calling process is unknown.</para>
/// <para><b>Name pattern.</b> Matched against the Windows name of the item (the last path component), never
/// against the path.</para>
/// </remarks>
public sealed record FilePolicyRule
{
    /// <summary>
    /// A stable identifier, unique within a rule set: dot-separated lower-case words. Built-in rules start
    /// with <c>builtin.</c>. Reported in <see cref="FileActivity.PolicyRuleId"/>.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>When false the rule is skipped. Default true.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Which programs the rule applies to; <see langword="null"/> (the default) means every caller, known or not.</summary>
    public string? ProcessPattern { get; init; }

    /// <summary>Which item names the rule applies to; <see langword="null"/> (the default) means every name.</summary>
    public string? NamePattern { get; init; }

    /// <summary>Files, folders or both. Default both.</summary>
    public PolicyItemKinds AppliesTo { get; init; } = PolicyItemKinds.All;

    /// <summary>The operations the rule applies to. Default all.</summary>
    public PolicyOperations Operations { get; init; } = PolicyOperations.All;

    /// <summary>
    /// Which callers the rule applies to by origin. Default: only programs calling through the driver
    /// (<see cref="OperationOrigin.Kernel"/>); the engine's own calls and the Explorer integration are not
    /// subject to behaviour rules unless a rule says so.
    /// </summary>
    public bool AppliesToInternalCallers { get; init; }

    /// <summary>What changes when the rule matches.</summary>
    public FilePolicyEffects Effects { get; init; }

    /// <summary>
    /// Resource key of a one-line description for the settings UI (dot-separated lower-case, for example
    /// <c>policy.builtin.shell.probes</c>); <see langword="null"/> for none.
    /// </summary>
    public string? DescriptionKey { get; init; }
}

/// <summary>An ordered list of behaviour rules. The order is significant: the first matching rule decides.</summary>
public sealed record FilePolicySet
{
    /// <summary>The rules in evaluation order. Never <see langword="null"/>.</summary>
    public IReadOnlyList<FilePolicyRule> Rules { get; init; } = [];

    /// <summary>A set without rules: every caller gets the standard behaviour.</summary>
    public static FilePolicySet Empty { get; } = new();

    /// <summary>
    /// This product's built-in rules: a starting point chosen by this project, which can be replaced per
    /// drive.
    /// </summary>
    /// <remarks>
    /// In order:
    /// <list type="number">
    /// <item><description><c>builtin.shell.metadata</c> - files named <c>desktop.ini</c>, <c>Thumbs.db</c>,
    /// <c>ehthumbs.db</c> or <c>.DS_Store</c>, for any program: <see cref="FilePolicyEffects.CachedMetadataOnly"/>,
    /// <see cref="FilePolicyEffects.KeepLocal"/> and <see cref="FilePolicyEffects.SuppressActivity"/>. File
    /// managers ask for these in every folder they show and sometimes create them; lookups are answered from
    /// the listing already in memory and newly created ones stay on this machine.</description></item>
    /// <item><description><c>builtin.editor.lock.files</c> - files named <c>~$*</c>, <c>.~lock.*#</c>, <c>*.dwl</c> or
    /// <c>*.dwl2</c> (the "in use" markers of office suites and drawing programs):
    /// <see cref="FilePolicyEffects.KeepLocal"/> and <see cref="FilePolicyEffects.SkipFileLock"/>.</description></item>
    /// <item><description><c>builtin.editor.temp.files</c> - files named <c>*.tmp</c> created by the known editors (the
    /// word processor, spreadsheet and presentation programs of Microsoft Office, LibreOffice / OpenOffice
    /// and Hancom Office, Adobe InDesign, AutoCAD - matched by image file name): the scratch files of a
    /// save sequence. <see cref="FilePolicyEffects.KeepLocal"/>, <see cref="FilePolicyEffects.SafeSaveReplace"/>
    /// and <see cref="FilePolicyEffects.SkipFileLock"/>.</description></item>
    /// <item><description><c>builtin.background.scanners</c> - the Windows search indexer hosts
    /// (<c>SearchIndexer.exe</c>, <c>SearchProtocolHost.exe</c>, <c>SearchFilterHost.exe</c>) and the built-in
    /// anti-malware service (<c>MsMpEng.exe</c>), for reads:
    /// <see cref="FilePolicyEffects.CachedContentOnly"/>, <see cref="FilePolicyEffects.NoReadAhead"/> and
    /// <see cref="FilePolicyEffects.SuppressActivity"/>. They may look at what is already local but do not
    /// cause downloads.</description></item>
    /// </list>
    /// </remarks>
    public static FilePolicySet Default { get; } = new()
    {
        Rules =
        [
            new FilePolicyRule
            {
                Id = "builtin.shell.metadata",
                NamePattern = "desktop.ini;Thumbs.db;ehthumbs.db;.DS_Store",
                AppliesTo = PolicyItemKinds.Files,
                Effects = FilePolicyEffects.CachedMetadataOnly | FilePolicyEffects.KeepLocal | FilePolicyEffects.SuppressActivity,
                DescriptionKey = FileSystemStringKeys.Policies.ShellMetadata,
            },
            new FilePolicyRule
            {
                Id = "builtin.editor.lock.files",
                NamePattern = "~$*;.~lock.*#;*.dwl;*.dwl2",
                AppliesTo = PolicyItemKinds.Files,
                Effects = FilePolicyEffects.KeepLocal | FilePolicyEffects.SkipFileLock,
                DescriptionKey = FileSystemStringKeys.Policies.EditorLockFiles,
            },
            new FilePolicyRule
            {
                Id = "builtin.editor.temp.files",
                ProcessPattern = "winword.exe;excel.exe;powerpnt.exe;soffice.bin;soffice.exe;hwp.exe;hword.exe;hcell.exe;hshow.exe;indesign.exe;acad.exe;acadlt.exe",
                NamePattern = "*.tmp",
                AppliesTo = PolicyItemKinds.Files,
                Effects = FilePolicyEffects.KeepLocal | FilePolicyEffects.SafeSaveReplace | FilePolicyEffects.SkipFileLock,
                DescriptionKey = FileSystemStringKeys.Policies.EditorTempFiles,
            },
            new FilePolicyRule
            {
                Id = "builtin.background.scanners",
                ProcessPattern = "SearchIndexer.exe;SearchProtocolHost.exe;SearchFilterHost.exe;MsMpEng.exe",
                AppliesTo = PolicyItemKinds.Files,
                Operations = PolicyOperations.Open | PolicyOperations.Read,
                Effects = FilePolicyEffects.CachedContentOnly | FilePolicyEffects.NoReadAhead | FilePolicyEffects.SuppressActivity,
                DescriptionKey = FileSystemStringKeys.Policies.BackgroundScanners,
            },
        ],
    };
}

/// <summary>The question put to a rule set: who does what to which name.</summary>
public readonly record struct FilePolicyQuery
{
    /// <summary>
    /// The full image path of the calling process when known, else its image file name, else
    /// <see langword="null"/> (unknown caller).
    /// </summary>
    public string? ProcessImage { get; init; }

    /// <summary>The Windows name of the item: one path component, not a path. An empty name (the volume root) matches only rules without a name pattern.</summary>
    public required string Name { get; init; }

    /// <summary>Whether the item is, or is to be created as, a folder.</summary>
    public bool IsDirectory { get; init; }

    /// <summary>The operation being performed. Exactly one flag.</summary>
    public required PolicyOperations Operation { get; init; }

    /// <summary>Who is calling. Default <see cref="OperationOrigin.Kernel"/>.</summary>
    public OperationOrigin Origin { get; init; }
}

/// <summary>The answer of a rule set to a <see cref="FilePolicyQuery"/>.</summary>
/// <param name="Effects">The effects of the deciding rule; <see cref="FilePolicyEffects.None"/> when no rule matched or the deciding rule has none.</param>
/// <param name="RuleId">The <see cref="FilePolicyRule.Id"/> of the deciding rule; <see langword="null"/> when no rule matched.</param>
public readonly record struct FilePolicyDecision(FilePolicyEffects Effects, string? RuleId)
{
    /// <summary>The decision when no rule matches: standard behaviour.</summary>
    public static FilePolicyDecision Standard => default;

    /// <summary>Tests one effect.</summary>
    /// <param name="effect">One or more flags.</param>
    /// <returns><see langword="true"/> when all given flags are set.</returns>
    public bool Has(FilePolicyEffects effect) => (Effects & effect) == effect && effect != FilePolicyEffects.None;
}

/// <summary>
/// Evaluates behaviour rules. Pure: no state, no I/O, safe from any thread; the same inputs always give the
/// same answer.
/// </summary>
public static class FilePolicyMatcher
{
    /// <summary>
    /// Finds the rule that decides a query: the first rule, in list order, that is enabled and matches.
    /// </summary>
    /// <param name="policies">The rule set; must not be <see langword="null"/>.</param>
    /// <param name="query">The question.</param>
    /// <returns>The deciding rule's effects and id, or <see cref="FilePolicyDecision.Standard"/> when none matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policies"/> is <see langword="null"/>.</exception>
    public static FilePolicyDecision Evaluate(FilePolicySet policies, in FilePolicyQuery query)
    {
        ArgumentNullException.ThrowIfNull(policies);

        IReadOnlyList<FilePolicyRule> rules = policies.Rules;
        for (int i = 0; i < rules.Count; i++)
        {
            FilePolicyRule rule = rules[i];
            if (IsMatch(rule, query))
                return new FilePolicyDecision(rule.Effects, rule.Id);
        }

        return FilePolicyDecision.Standard;
    }

    /// <summary>Tells whether one rule matches a query.</summary>
    /// <remarks>
    /// A rule matches when all of the following hold: it is enabled; the query's origin is
    /// <see cref="OperationOrigin.Kernel"/> or the rule has <see cref="FilePolicyRule.AppliesToInternalCallers"/>;
    /// the query's operation is among <see cref="FilePolicyRule.Operations"/>; the item kind is among
    /// <see cref="FilePolicyRule.AppliesTo"/>; the process pattern is absent or matches the caller; the name
    /// pattern is absent or matches the name.
    /// </remarks>
    /// <param name="rule">The rule; must not be <see langword="null"/>.</param>
    /// <param name="query">The question.</param>
    /// <returns><see langword="true"/> when the rule matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="rule"/> is <see langword="null"/>.</exception>
    public static bool IsMatch(FilePolicyRule rule, in FilePolicyQuery query)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (!rule.Enabled)
            return false;
        if (query.Origin != OperationOrigin.Kernel && !rule.AppliesToInternalCallers)
            return false;
        if ((rule.Operations & query.Operation) == 0)
            return false;

        PolicyItemKinds kind = query.IsDirectory ? PolicyItemKinds.Directories : PolicyItemKinds.Files;
        if ((rule.AppliesTo & kind) == 0)
            return false;

        if (rule.ProcessPattern is not null && !MatchesProcess(rule.ProcessPattern, query.ProcessImage))
            return false;
        if (rule.NamePattern is not null && !MatchesPattern(rule.NamePattern, query.Name))
            return false;

        return true;
    }

    /// <summary>
    /// Matches a text against a pattern as defined in the remarks of <see cref="FilePolicyRule"/>:
    /// semicolon-separated wildcard expressions, case ignored, whole text.
    /// </summary>
    /// <param name="pattern">The pattern; must not be <see langword="null"/>.</param>
    /// <param name="text">The text; <see langword="null"/> or empty never matches.</param>
    /// <returns><see langword="true"/> when any expression of the pattern matches the whole text.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static bool MatchesPattern(string pattern, string? text)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (string.IsNullOrEmpty(text))
            return false;

        ReadOnlySpan<char> remaining = pattern;
        while (true)
        {
            int separator = remaining.IndexOf(';');
            ReadOnlySpan<char> expression = separator < 0 ? remaining : remaining[..separator];

            if (expression.Length > 0 && MatchesWildcard(expression, text))
                return true;
            if (separator < 0)
                return false;

            remaining = remaining[(separator + 1)..];
        }
    }

    /// <summary>
    /// Matches a calling process against a process pattern: expressions that contain a backslash are
    /// compared with the full image path, the others with the image file name.
    /// </summary>
    /// <param name="pattern">The process pattern; must not be <see langword="null"/>.</param>
    /// <param name="processImage">Full image path or image file name of the caller; <see langword="null"/> or empty (unknown caller) never matches.</param>
    /// <returns><see langword="true"/> when any expression matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static bool MatchesProcess(string pattern, string? processImage)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (string.IsNullOrEmpty(processImage))
            return false;

        int lastSeparator = processImage.LastIndexOf('\\');
        ReadOnlySpan<char> imageName = processImage.AsSpan(lastSeparator + 1);

        ReadOnlySpan<char> remaining = pattern;
        while (true)
        {
            int separator = remaining.IndexOf(';');
            ReadOnlySpan<char> expression = separator < 0 ? remaining : remaining[..separator];

            if (expression.Length > 0)
            {
                ReadOnlySpan<char> subject = expression.Contains('\\') ? processImage : imageName;
                if (subject.Length > 0 && MatchesWildcard(expression, subject))
                    return true;
            }

            if (separator < 0)
                return false;

            remaining = remaining[(separator + 1)..];
        }
    }

    /// <summary>
    /// Matches a whole text against one wildcard expression: <c>*</c> stands for any run of characters
    /// (including none), <c>?</c> for exactly one UTF-16 unit, every other character for itself, compared
    /// ordinally ignoring case. There is no escape character; a backslash is an ordinary character.
    /// </summary>
    /// <param name="expression">One wildcard expression (no semicolon handling).</param>
    /// <param name="text">The text to test.</param>
    /// <returns><see langword="true"/> when the expression matches all of <paramref name="text"/>. An empty expression matches only an empty text.</returns>
    public static bool MatchesWildcard(ReadOnlySpan<char> expression, ReadOnlySpan<char> text)
    {
        int e = 0;
        int t = 0;
        int starExpression = -1;
        int starText = 0;

        while (t < text.Length)
        {
            if (e < expression.Length && expression[e] == '*')
            {
                starExpression = e++;
                starText = t;
            }
            else if (e < expression.Length
                && (expression[e] == '?' || char.ToUpperInvariant(expression[e]) == char.ToUpperInvariant(text[t])))
            {
                e++;
                t++;
            }
            else if (starExpression >= 0)
            {
                e = starExpression + 1;
                t = ++starText;
            }
            else
            {
                return false;
            }
        }

        while (e < expression.Length && expression[e] == '*')
            e++;

        return e == expression.Length;
    }
}
