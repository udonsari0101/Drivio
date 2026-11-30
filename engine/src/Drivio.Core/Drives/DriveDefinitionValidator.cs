using System.Globalization;
using System.Text.Json.Serialization;
using Drivio.Core.Capabilities;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.Core.Drives;

/// <summary>The rule a drive definition violated.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveValidationCode>))]
public enum DriveValidationCode
{
    /// <summary>A value that must be present is missing or blank.</summary>
    Required = 0,

    /// <summary>A text is longer than allowed. Argument: the limit.</summary>
    TooLong = 1,

    /// <summary>A text contains characters that are not allowed in it.</summary>
    InvalidCharacters = 2,

    /// <summary>The value is already used by another drive (name, mount folder, letter). Argument: the other drive's name.</summary>
    Duplicate = 3,

    /// <summary>A number is outside its range. Arguments: minimum, maximum.</summary>
    OutOfRange = 4,

    /// <summary>A value does not have the required form or is not a defined choice.</summary>
    InvalidValue = 5,

    /// <summary>A path is not an absolute path on a lettered local disk.</summary>
    InvalidPath = 6,

    /// <summary>Two options of the definition contradict each other.</summary>
    Conflict = 7,

    /// <summary>The storage key names nothing in this build's catalogue. Argument: the key.</summary>
    UnknownStorage = 8,

    /// <summary>The sub-kind is not one of the storage kind's parts.</summary>
    UnknownSubKind = 9,

    /// <summary>A secret value was found in the definition.</summary>
    SecretNotAllowed = 10,

    /// <summary>The definition was written by a newer build than this one.</summary>
    SchemaTooNew = 11,

    /// <summary>A list has more entries than allowed. Argument: the limit.</summary>
    TooMany = 12,

    /// <summary>A provider setting violates a rule of the connection form; see <see cref="DriveValidationError.FieldError"/>.</summary>
    ProviderField = 13,

    /// <summary>A server address is outside the administrator policy's allow-list for the storage kind. Argument: the offending host.</summary>
    AddressNotAllowed = 14,

    /// <summary>The administrator disabled this storage kind.</summary>
    DisabledByPolicy = 15,
}

/// <summary>How serious a finding is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveValidationSeverity>))]
public enum DriveValidationSeverity
{
    /// <summary>The definition cannot be stored or connected like this.</summary>
    Error = 0,

    /// <summary>The definition is valid, but an option will not have the effect the user probably expects.</summary>
    Warning = 1,
}

/// <summary>One finding about a drive definition, addressed to one option.</summary>
public sealed record DriveValidationError
{
    /// <summary>
    /// The option at fault: a constant of <see cref="DriveOptionKeys"/>, or
    /// <see cref="DriveOptionKeys.Setting"/> of a provider field key for a finding in the connection form.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>The rule that was violated.</summary>
    public required DriveValidationCode Code { get; init; }

    /// <summary>Error or warning. Default <see cref="DriveValidationSeverity.Error"/>.</summary>
    public DriveValidationSeverity Severity { get; init; } = DriveValidationSeverity.Error;

    /// <summary>
    /// String key of the message: a key of <see cref="DriveStringKeys.Validation"/>, a capability reason for
    /// <see cref="DriveValidationCode.DisabledByPolicy"/>, or for
    /// <see cref="DriveValidationCode.ProviderField"/> the key the form validation supplied.
    /// </summary>
    public required string MessageKey { get; init; }

    /// <summary>Values to insert into the message, in the order the message expects them. Invariant text; never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The original finding of the connection-form validation for <see cref="DriveValidationCode.ProviderField"/>; otherwise <see langword="null"/>.</summary>
    public FieldValidationError? FieldError { get; init; }
}

/// <summary>The outcome of validating a drive definition.</summary>
/// <param name="Issues">All findings, errors and warnings, in the order of the rules; at most one finding per option. Empty when nothing was found.</param>
public sealed record DriveValidationResult(IReadOnlyList<DriveValidationError> Issues)
{
    /// <summary>The result of a definition without findings.</summary>
    public static DriveValidationResult Valid { get; } = new([]);

    /// <summary><see langword="true"/> when no finding is an error (warnings do not make a definition invalid).</summary>
    [JsonIgnore]
    public bool IsValid
    {
        get
        {
            foreach (DriveValidationError issue in Issues)
            {
                if (issue.Severity == DriveValidationSeverity.Error)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>The findings of severity error, in order.</summary>
    [JsonIgnore]
    public IEnumerable<DriveValidationError> Errors => Issues.Where(issue => issue.Severity == DriveValidationSeverity.Error);

    /// <summary>The findings of severity warning, in order.</summary>
    [JsonIgnore]
    public IEnumerable<DriveValidationError> Warnings => Issues.Where(issue => issue.Severity == DriveValidationSeverity.Warning);

    /// <summary>The finding for one option, or <see langword="null"/> when there is none.</summary>
    /// <param name="key">The option's identifier.</param>
    /// <returns>The finding or <see langword="null"/>.</returns>
    public DriveValidationError? GetIssue(string key)
    {
        foreach (DriveValidationError issue in Issues)
        {
            if (string.Equals(issue.Key, key, StringComparison.Ordinal))
            {
                return issue;
            }
        }

        return null;
    }
}

/// <summary>What the validator needs to know beyond the definition itself.</summary>
public sealed record DriveValidationContext
{
    /// <summary>A context without other drives, for checking a definition on its own.</summary>
    public static DriveValidationContext Default { get; } = new();

    /// <summary>
    /// The stored drives, for the uniqueness rules. The definition under test may be among them: an entry
    /// with the same <see cref="DriveDefinition.Id"/> is ignored. Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<DriveDefinition> Drives { get; init; } = [];

    /// <summary>The descriptor of the drive's storage kind; <see langword="null"/> (the default) looks it up in the catalogue.</summary>
    public ProviderDescriptor? Descriptor { get; init; }

    /// <summary>When true (the default), the provider settings are validated against the connection form of the storage kind.</summary>
    public bool ValidateProviderSettings { get; init; } = true;

    /// <summary>
    /// The keys of the drive's secrets that already have a stored value, so that an empty secret box counts
    /// as "keep the stored value". <see langword="null"/> (the default) for none.
    /// </summary>
    public IReadOnlySet<string>? StoredSecrets { get; init; }

    /// <summary>
    /// Secret values typed into the form and not stored yet, keyed by field key. They are validated together
    /// with the settings and never become part of the definition. <see langword="null"/> (the default) for
    /// none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? NewSecrets { get; init; }

    /// <summary>
    /// When true, a storage key this build does not know is a warning instead of an error and the provider
    /// settings are not checked - for listing and importing drives of a newer version. Default false.
    /// </summary>
    public bool AllowUnknownStorage { get; init; }

    /// <summary>
    /// The machine policy an administrator set (<see cref="MachinePolicy"/>); <see langword="null"/> (the
    /// default) for none. Per-kind <see cref="StorageKindPolicy.Disabled"/> and
    /// <see cref="StorageKindPolicy.AddressAllowList"/> are validation rules here; the forced axes are coerced
    /// by <see cref="DriveDefinitionNormalizer"/> and are not validated as errors.
    /// </summary>
    public MachinePolicy? Policy { get; init; }
}

/// <summary>
/// The rules of a <see cref="DriveDefinition"/> that can be checked without touching the system. Pure and
/// thread-safe; used by the drive form while the user types, by the engine before a definition is stored or
/// connected, and by the import.
/// </summary>
/// <remarks>
/// What is <b>not</b> checked here, because it needs the machine: whether the letter is free, whether the
/// folder exists, is empty and lies on a suitable volume, whether the mount kind is possible
/// (<see cref="IVolumeMounter.PreflightAsync"/> and the capability profile answer those), and whether the
/// credentials work.
/// </remarks>
public static class DriveDefinitionValidator
{
    /// <summary>Checks a definition.</summary>
    /// <remarks>
    /// Rules, in order; an option gets at most one finding. Errors unless marked as warning.
    /// <list type="number">
    /// <item><description>Identity: <see cref="DriveDefinition.Id"/> is not empty; <see cref="DriveDefinition.SchemaVersion"/>
    /// is between <see cref="DriveSchema.OldestSupportedVersion"/> and <see cref="DriveSchema.CurrentVersion"/>; an
    /// <see cref="DriveDefinition.OwnerSid"/>, when given, has the form of a security identifier.</description></item>
    /// <item><description>Name: the rules of <see cref="DriveNaming.Check"/>; unique among the other drives ignoring case.</description></item>
    /// <item><description>Storage: the key is present and known (<see cref="DriveValidationContext.AllowUnknownStorage"/> turns
    /// "unknown" into a warning); a <see cref="DriveDefinition.SubKind"/>, when given, is a part of that kind.</description></item>
    /// <item><description>Mount: defined enumeration values; a letter, when given, is A to Z; a folder target has an absolute
    /// path on a lettered disk within <see cref="DriveLimits.MaxFolderPathLength"/>, not a drive root, not used by
    /// another drive; UNC parts, when given, are valid name components; a network share needs a public
    /// local-disk drive, a valid share name and, when limited, a positive connection limit. A letter that
    /// another drive also names is a warning (the two cannot be connected at the same time).</description></item>
    /// <item><description>Behaviour: "connect at boot" on a private drive is a warning, and so is "connect at boot" together
    /// with "sign in on each connection" (nobody is there to sign in).</description></item>
    /// <item><description>Network: defined enumeration values; with the drive's own proxy selected the proxy has a kind, a
    /// host and a port; the endpoint's texts respect their limits in every mode.</description></item>
    /// <item><description>Advanced: capacity, speed caps (their range applies while the switch is on), refresh interval and
    /// the tuning values are within their ranges; enumeration values are defined; a custom icon has an
    /// absolute path; process access entries name a program, are not bound to a process id and are at most
    /// <see cref="DriveLimits.MaxProcessEntries"/> per list.</description></item>
    /// <item><description>Settings: at most <see cref="DriveLimits.MaxSettings"/> entries, values within
    /// <see cref="DriveLimits.MaxSettingValueLength"/>; no value for a secret field of the form, for a key of
    /// <see cref="ProviderSecretKeys"/>, or for a key that starts with <c>proxy.</c> (those belong in the
    /// secret store).</description></item>
    /// <item><description>Connection form (when <see cref="DriveValidationContext.ValidateProviderSettings"/> is on and the
    /// storage kind is known): <see cref="ProviderForm.Validate"/> over the effective settings plus
    /// <see cref="DriveValidationContext.NewSecrets"/>. With "sign in on each connection" a missing value of a
    /// field in the sign-in group is not an error.</description></item>
    /// <item><description>Policy: a disabled storage kind cannot be added or edited. When
    /// <see cref="DriveValidationContext.Policy"/> has a non-empty <see cref="StorageKindPolicy.AddressAllowList"/>
    /// for the storage kind, every candidate host of the
    /// definition must match the allow-list, otherwise an <see cref="DriveValidationCode.AddressNotAllowed"/>
    /// error is attached to the host (or endpoint) field. The forced axes of the policy are not validated here;
    /// they are coerced by <see cref="DriveDefinitionNormalizer"/> and the live form locks the control.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="definition">The definition; must not be <see langword="null"/>.</param>
    /// <param name="context">The context; <see langword="null"/> means <see cref="DriveValidationContext.Default"/>.</param>
    /// <returns>The findings; never <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    /// <exception cref="FormatException">A condition in the catalogue's form metadata is malformed (a defect of the catalogue).</exception>
    public static DriveValidationResult Validate(DriveDefinition definition, DriveValidationContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        context ??= DriveValidationContext.Default;

        var issues = new List<DriveValidationError>();

        ValidateIdentity(definition, issues);
        ValidateName(definition, context, issues);
        ProviderDescriptor? descriptor = ValidateStorage(definition, context, issues);
        ValidateMount(definition, context, issues);
        ValidateBehavior(definition, issues);
        ValidateNetwork(definition.Network ?? new DriveNetworkOptions(), issues);
        if (definition.Network?.ProxyMode is { } route && DriveNetworkRoutes.IsAuthenticatedTunnel(route))
        {
            if (definition.Mount?.Scope == MountScope.Public || descriptor is null
                || !DriveNetworkRoutes.SupportsAuthenticatedTunnel(route, descriptor))
            {
                Add(issues, DriveOptionKeys.UseProxy, DriveValidationCode.Conflict, DriveStringKeys.Validation.InvalidValue);
            }
            if (route == DriveProxyMode.CloudflareAccess && (!DriveNetworkRoutes.IsCloudflareHost(definition.GetSetting(FieldKeys.Host))
                    || definition.GetAlternateAddresses().Count != 0))
            {
                Add(issues, FieldKeys.Host, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.InvalidValue);
            }
            if (route == DriveProxyMode.CloudflareAccess && descriptor?.Family == ProviderFamilies.WebDav
                && bool.TryParse(definition.GetSetting(FieldKeys.Secure), out bool secure) && !secure)
            {
                Add(issues, FieldKeys.Secure, DriveValidationCode.Conflict, DriveStringKeys.Validation.InvalidValue);
            }
        }
        if (definition.Network?.ProxyMode is DriveProxyMode.WireGuard or DriveProxyMode.VpnGateway
            && definition.Behavior?.SignInOnEachConnection == true)
        {
            Add(issues, DriveOptionKeys.SignInEachTime, DriveValidationCode.Conflict, DriveStringKeys.Validation.InvalidValue);
        }
        ValidateAdvanced(definition.Advanced ?? new DriveAdvancedOptions(), issues);
        ValidateSettings(definition, descriptor, context, issues);
        ValidatePolicy(definition, descriptor, context, issues);

        return issues.Count == 0 ? DriveValidationResult.Valid : new DriveValidationResult(issues);
    }

    private static void ValidateIdentity(DriveDefinition definition, List<DriveValidationError> issues)
    {
        if (definition.Id == Guid.Empty)
        {
            Add(issues, DriveOptionKeys.Id, DriveValidationCode.Required, DriveStringKeys.Validation.Required);
        }

        if (definition.SchemaVersion > DriveSchema.CurrentVersion)
        {
            Add(issues, DriveOptionKeys.SchemaVersion, DriveValidationCode.SchemaTooNew, DriveStringKeys.Validation.SchemaTooNew,
                Text(definition.SchemaVersion), Text(DriveSchema.CurrentVersion));
        }
        else if (definition.SchemaVersion < DriveSchema.OldestSupportedVersion)
        {
            Add(issues, DriveOptionKeys.SchemaVersion, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.InvalidValue);
        }

        if (definition.OwnerSid is { } sid && !(sid.StartsWith("S-1-", StringComparison.Ordinal) && sid.Length <= 184))
        {
            Add(issues, DriveOptionKeys.OwnerSid, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.OwnerInvalid);
        }
    }

    private static void ValidateName(DriveDefinition definition, DriveValidationContext context, List<DriveValidationError> issues)
    {
        switch (DriveNaming.Check(definition.Name))
        {
            case DriveNameProblem.Empty:
                Add(issues, DriveOptionKeys.Name, DriveValidationCode.Required, DriveStringKeys.Validation.Required);
                return;
            case DriveNameProblem.TooLong:
                Add(issues, DriveOptionKeys.Name, DriveValidationCode.TooLong, DriveStringKeys.Validation.TooLong,
                    Text(DriveLimits.MaxNameLength));
                return;
            case DriveNameProblem.InvalidCharacters:
                Add(issues, DriveOptionKeys.Name, DriveValidationCode.InvalidCharacters,
                    DriveStringKeys.Validation.NameInvalidCharacters, DriveLimits.ForbiddenNameCharacters);
                return;
        }

        string name = definition.Name.Trim();
        foreach (DriveDefinition other in context.Drives)
        {
            if (other.Id != definition.Id && string.Equals((other.Name ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                Add(issues, DriveOptionKeys.Name, DriveValidationCode.Duplicate, DriveStringKeys.Validation.NameDuplicate, name);
                return;
            }
        }
    }

    private static ProviderDescriptor? ValidateStorage(
        DriveDefinition definition, DriveValidationContext context, List<DriveValidationError> issues)
    {
        if (string.IsNullOrWhiteSpace(definition.StorageKey))
        {
            Add(issues, DriveOptionKeys.Storage, DriveValidationCode.Required, DriveStringKeys.Validation.Required);
            return null;
        }

        ProviderDescriptor? descriptor = context.Descriptor ?? StorageCatalog.Find(definition.StorageKey);
        if (descriptor is null || !string.Equals(descriptor.Key, definition.StorageKey, StringComparison.Ordinal))
        {
            issues.Add(new DriveValidationError
            {
                Key = DriveOptionKeys.Storage,
                Code = DriveValidationCode.UnknownStorage,
                Severity = context.AllowUnknownStorage ? DriveValidationSeverity.Warning : DriveValidationSeverity.Error,
                MessageKey = DriveStringKeys.Validation.StorageUnknown,
                Arguments = [definition.StorageKey],
            });
            return null;
        }

        if (definition.SubKind is { } subKind && descriptor.GetSubKind(subKind) is null)
        {
            Add(issues, DriveOptionKeys.SubKind, DriveValidationCode.UnknownSubKind, DriveStringKeys.Validation.SubKindUnknown, subKind);
        }

        return descriptor;
    }

    private static void ValidateMount(DriveDefinition definition, DriveValidationContext context, List<DriveValidationError> issues)
    {
        DriveMountOptions mount = definition.Mount ?? new DriveMountOptions();

        CheckEnum(issues, DriveOptionKeys.MountUseLetter, mount.Target);
        CheckEnum(issues, DriveOptionKeys.LocalDisk, mount.Appearance);
        CheckEnum(issues, DriveOptionKeys.Scope, mount.Scope);
        CheckEnum(issues, DriveOptionKeys.LocalDiskVariant, mount.LocalDiskVariant);

        if (mount.Letter is { } letter && letter is < 'A' or > 'Z')
        {
            Add(issues, DriveOptionKeys.MountLetter, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.LetterInvalid);
        }
        else if (mount.Target == MountTargetKind.DriveLetter && mount.Letter is { } wanted)
        {
            foreach (DriveDefinition other in context.Drives)
            {
                if (other.Id != definition.Id && other.Mount is { Target: MountTargetKind.DriveLetter } otherMount
                    && otherMount.Letter == wanted)
                {
                    issues.Add(new DriveValidationError
                    {
                        Key = DriveOptionKeys.MountLetter,
                        Code = DriveValidationCode.Duplicate,
                        Severity = DriveValidationSeverity.Warning,
                        MessageKey = DriveStringKeys.Validation.LetterShared,
                        Arguments = [other.Name ?? string.Empty],
                    });
                    break;
                }
            }
        }

        if (mount.Target == MountTargetKind.Folder)
        {
            string? folder = mount.FolderPath;
            if (string.IsNullOrWhiteSpace(folder))
            {
                Add(issues, DriveOptionKeys.MountFolder, DriveValidationCode.Required, DriveStringKeys.Validation.Required);
            }
            else if (folder.Length > DriveLimits.MaxFolderPathLength)
            {
                Add(issues, DriveOptionKeys.MountFolder, DriveValidationCode.TooLong, DriveStringKeys.Validation.TooLong,
                    Text(DriveLimits.MaxFolderPathLength));
            }
            else if (!AppSettingsValidator.IsLocalAbsolutePath(folder))
            {
                Add(issues, DriveOptionKeys.MountFolder, DriveValidationCode.InvalidPath, DriveStringKeys.Validation.FolderInvalid);
            }
            else
            {
                foreach (DriveDefinition other in context.Drives)
                {
                    if (other.Id != definition.Id && other.Mount is { Target: MountTargetKind.Folder, FolderPath: { } otherFolder }
                        && IsSameMountFolder(folder, otherFolder))
                    {
                        Add(issues, DriveOptionKeys.MountFolder, DriveValidationCode.Duplicate,
                            DriveStringKeys.Validation.FolderDuplicate, other.Name ?? string.Empty);
                        break;
                    }
                }
            }
        }

        if (mount.UncServerName is { } server && !UncPrefix.TryCreate(server, "x", out _))
        {
            Add(issues, DriveOptionKeys.UncServer, DriveValidationCode.InvalidCharacters, DriveStringKeys.Validation.UncNameInvalid);
        }

        if (mount.UncShareName is { } share && !UncPrefix.TryCreate(mount.UncServerName is { Length: > 0 } ? mount.UncServerName : "x", share, out _))
        {
            Add(issues, DriveOptionKeys.UncShare, DriveValidationCode.InvalidCharacters, DriveStringKeys.Validation.UncNameInvalid);
        }

        if (mount.LanShare is { } lanShare)
        {
            if (mount.Scope != MountScope.Public || mount.Appearance != MountAppearance.LocalDisk)
            {
                Add(issues, DriveOptionKeys.LanShare, DriveValidationCode.Conflict,
                    DriveStringKeys.Validation.LanShareRequiresPublicLocalDisk);
            }
            else if (string.IsNullOrWhiteSpace(lanShare.ShareName) || lanShare.ShareName.Length > 80
                     || UncPrefix.SanitizeComponent(lanShare.ShareName) != lanShare.ShareName
                     || lanShare.MaxConnections is <= 0)
            {
                Add(issues, DriveOptionKeys.LanShare, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.LanShareInvalid);
            }
        }
    }

    private static bool IsSameMountFolder(string left, string right)
    {
        if (!OperatingSystem.IsWindows() && PosixMountPath.TryCanonical(left.Trim(), out string first))
        {
            return PosixMountPath.TryCanonical(right.Trim(), out string second) && first.Equals(second, StringComparison.Ordinal);
        }

        return left.Trim().TrimEnd('\\').Equals(right.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateBehavior(DriveDefinition definition, List<DriveValidationError> issues)
    {
        DriveBehaviorOptions behavior = definition.Behavior ?? new DriveBehaviorOptions();
        if (!behavior.ConnectAtBoot)
        {
            return;
        }

        string? messageKey = (definition.Mount?.Scope ?? MountScope.Private) != MountScope.Public
            ? DriveStringKeys.Validation.BootRequiresPublic
            : behavior.SignInOnEachConnection ? DriveStringKeys.Validation.BootNeedsStoredCredentials : null;

        if (messageKey is not null)
        {
            issues.Add(new DriveValidationError
            {
                Key = DriveOptionKeys.ConnectAtBoot,
                Code = DriveValidationCode.Conflict,
                Severity = DriveValidationSeverity.Warning,
                MessageKey = messageKey,
            });
        }
    }

    private static void ValidateNetwork(DriveNetworkOptions network, List<DriveValidationError> issues)
    {
        CheckEnum(issues, DriveOptionKeys.UseProxy, network.ProxyMode);
        CheckEnum(issues, DriveOptionKeys.AddressFailover, network.AddressFailover);

        ProxyEndpoint proxy = network.CustomProxy ?? new ProxyEndpoint();
        CheckEnum(issues, DriveOptionKeys.ProxyType, proxy.Kind);
        if (network.ProxyMode == DriveProxyMode.Custom && proxy.Kind == ProxyKind.None)
        {
            Add(issues, DriveOptionKeys.ProxyType, DriveValidationCode.Required, DriveStringKeys.Validation.Required);
        }
        else if (network.ProxyMode == DriveProxyMode.VpnGateway && proxy.Kind != ProxyKind.Socks5)
        {
            Add(issues, DriveOptionKeys.ProxyType, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.InvalidValue);
        }

        foreach (SettingValidationError error in AppSettingsValidator.ValidateEndpoint(
                     proxy, DriveOptionKeys.ProxyHost, DriveOptionKeys.ProxyPort, DriveOptionKeys.ProxyUser, DriveOptionKeys.ProxyKeyFile))
        {
            Add(issues, error.Key, Map(error.Code), error.MessageKey, [.. error.Arguments]);
        }
    }

    private static void ValidateAdvanced(DriveAdvancedOptions advanced, List<DriveValidationError> issues)
    {
        if (advanced.CapacityGigabytes is { } capacity)
        {
            CheckRange(issues, DriveOptionKeys.Capacity, capacity,
                EngineLimits.MinCapacityOverrideGigabytes, EngineLimits.MaxCapacityOverrideGigabytes);
        }

        DriveBandwidthOptions bandwidth = advanced.Bandwidth ?? new DriveBandwidthOptions();
        CheckRange(issues, DriveOptionKeys.DownloadLimit, bandwidth.DownloadMegabytesPerSecond,
            bandwidth.LimitDownload ? EngineLimits.MinBandwidthLimitMegabytesPerSecond : 0,
            EngineLimits.MaxBandwidthLimitMegabytesPerSecond);
        CheckRange(issues, DriveOptionKeys.UploadLimit, bandwidth.UploadMegabytesPerSecond,
            bandwidth.LimitUpload ? EngineLimits.MinBandwidthLimitMegabytesPerSecond : 0,
            EngineLimits.MaxBandwidthLimitMegabytesPerSecond);

        if (advanced.RefreshIntervalSeconds is { } interval)
        {
            CheckRange(issues, DriveOptionKeys.RefreshInterval, interval,
                DriveLimits.MinRefreshIntervalSeconds, DriveLimits.MaxRefreshIntervalSeconds);
        }

        CheckEnum(issues, DriveOptionKeys.QuickOpsConflict, advanced.QuickOperationConflict);
        CheckEnum(issues, DriveOptionKeys.DeletePolicy, advanced.DeletePolicy);
        CheckEnum(issues, DriveOptionKeys.UploadMode, advanced.UploadMode);

        DriveIconOptions icon = advanced.Icon ?? new DriveIconOptions();
        CheckEnum(issues, DriveOptionKeys.Icon, icon.Mode);
        if (icon.Mode == DriveIconMode.StorageIcon && icon.StorageIconKey is { } key && !StorageIconCatalog.IsBuiltInKey(key))
        {
            Add(issues, DriveOptionKeys.Icon, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.InvalidValue);
        }
        if (icon.Mode == DriveIconMode.Custom)
        {
            if (string.IsNullOrWhiteSpace(icon.IconPath) && string.IsNullOrWhiteSpace(icon.DarkIconPath))
            {
                Add(issues, DriveOptionKeys.Icon, DriveValidationCode.Required, DriveStringKeys.Validation.Required);
            }
            else if ((!string.IsNullOrWhiteSpace(icon.IconPath) && !DriveIconFile.IsIconPath(icon.IconPath, allowLegacyResource: true))
                || (!string.IsNullOrWhiteSpace(icon.DarkIconPath) && !DriveIconFile.IsIconPath(icon.DarkIconPath)))
            {
                Add(issues, DriveOptionKeys.Icon, DriveValidationCode.InvalidPath, DriveStringKeys.Validation.InvalidPath);
            }
        }

        ValidateProcessAccess(advanced.ProcessAccess ?? ProcessAccessPolicy.Unrestricted, issues);
        ValidateTuning(advanced.Tuning ?? DriveEngineTuning.Default, issues);
    }

    private static void ValidateProcessAccess(ProcessAccessPolicy policy, List<DriveValidationError> issues)
    {
        CheckEnum(issues, DriveOptionKeys.ProcessAccess, policy.Default);

        foreach (IReadOnlyList<ProcessAccessEntry> entries in new[] { policy.Granted ?? [], policy.Denied ?? [] })
        {
            if (entries.Count > DriveLimits.MaxProcessEntries)
            {
                Add(issues, DriveOptionKeys.ProcessAccess, DriveValidationCode.TooMany, DriveStringKeys.Validation.TooMany,
                    Text(DriveLimits.MaxProcessEntries));
                return;
            }

            foreach (ProcessAccessEntry entry in entries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.ProcessName) || (!entry.Read && !entry.Write))
                {
                    Add(issues, DriveOptionKeys.ProcessAccess, DriveValidationCode.InvalidValue,
                        DriveStringKeys.Validation.ProcessEntryInvalid);
                    return;
                }

                if (entry.ProcessId is not null)
                {
                    Add(issues, DriveOptionKeys.ProcessAccess, DriveValidationCode.InvalidValue,
                        DriveStringKeys.Validation.ProcessEntryTransient, entry.ProcessName);
                    return;
                }
            }
        }
    }

    private static void ValidateTuning(DriveEngineTuning tuning, List<DriveValidationError> issues)
    {
        CheckEnum(issues, DriveOptionKeys.Tuning, tuning.UploadConflicts);
        CheckRange(issues, DriveOptionKeys.TuningDeferredUploadDelay, tuning.DeferredUploadDelayMilliseconds,
            0, DriveLimits.MaxDeferredUploadDelayMilliseconds);
        CheckRange(issues, DriveOptionKeys.TuningIdleListingThreshold, tuning.IdleListingThresholdSeconds, 0, int.MaxValue);
        CheckRange(issues, DriveOptionKeys.TuningInstantPropertiesInterval, tuning.InstantPropertiesMinIntervalMilliseconds, 0, int.MaxValue);

        if (tuning.MaxCacheBytes is { } maxCacheBytes)
        {
            CheckRange(issues, DriveOptionKeys.TuningMaxCacheBytes, maxCacheBytes, 1, long.MaxValue);
        }

        if (tuning.RetainedCacheLifetimeSeconds is { } retained)
        {
            CheckRange(issues, DriveOptionKeys.TuningRetainedCacheLifetime, retained, 0, int.MaxValue);
        }

        if (tuning.RefreshQueueLimit is { } queueLimit)
        {
            CheckRange(issues, DriveOptionKeys.TuningRefreshQueueLimit, queueLimit, 0, int.MaxValue);
        }

        if (tuning.ListingLifetimeSeconds is { } listingLifetime)
        {
            CheckRange(issues, DriveOptionKeys.TuningListingLifetime, listingLifetime, 0, DriveLimits.MaxRefreshIntervalSeconds);
        }

        int minPoll = tuning.MinChangePollIntervalSeconds ?? 1;
        CheckRange(issues, DriveOptionKeys.TuningChangePollInterval, minPoll, 1, DriveLimits.MaxRefreshIntervalSeconds);
        if (tuning.MaxChangePollIntervalSeconds is { } maxPoll)
        {
            CheckRange(issues, DriveOptionKeys.TuningChangePollInterval, maxPoll, minPoll, DriveLimits.MaxRefreshIntervalSeconds);
        }
    }

    private static void ValidateSettings(
        DriveDefinition definition, ProviderDescriptor? descriptor, DriveValidationContext context, List<DriveValidationError> issues)
    {
        IReadOnlyDictionary<string, string> settings = definition.Settings;
        if (settings is null)
        {
            Add(issues, DriveOptionKeys.Settings, DriveValidationCode.Required, DriveStringKeys.Validation.Required);
            return;
        }

        if (settings.Count > DriveLimits.MaxSettings)
        {
            Add(issues, DriveOptionKeys.Settings, DriveValidationCode.TooMany, DriveStringKeys.Validation.TooMany,
                Text(DriveLimits.MaxSettings));
            return;
        }

        foreach (KeyValuePair<string, string> pair in settings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string key = DriveOptionKeys.Setting(pair.Key);
            if (pair.Value is null)
            {
                Add(issues, key, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.InvalidValue);
            }
            else if (pair.Value.Length > DriveLimits.MaxSettingValueLength)
            {
                Add(issues, key, DriveValidationCode.TooLong, DriveStringKeys.Validation.TooLong,
                    Text(DriveLimits.MaxSettingValueLength));
            }
            else if (pair.Value.Length > 0 && IsSecretKey(pair.Key, descriptor))
            {
                Add(issues, key, DriveValidationCode.SecretNotAllowed, DriveStringKeys.Validation.SecretNotAllowed);
            }
        }

        if (descriptor is null || !context.ValidateProviderSettings)
        {
            return;
        }

        Dictionary<string, string> values = ProviderForm.ApplyDefaults(descriptor.Fields, settings);
        if (context.NewSecrets is { } newSecrets)
        {
            foreach (KeyValuePair<string, string> secret in newSecrets)
            {
                values[secret.Key] = secret.Value;
            }
        }

        bool signInEachTime = definition.Behavior?.SignInOnEachConnection == true;
        foreach (FieldValidationError error in ProviderForm.Validate(descriptor.Fields, values, context.StoredSecrets).Errors)
        {
            if (signInEachTime && error.Code == FieldValidationCode.Required
                && descriptor.GetField(error.FieldKey) is { Group: ProviderFieldGroup.SignIn })
            {
                continue;
            }

            string key = DriveOptionKeys.Setting(error.FieldKey);
            if (HasIssue(issues, key))
            {
                continue;
            }

            issues.Add(new DriveValidationError
            {
                Key = key,
                Code = DriveValidationCode.ProviderField,
                MessageKey = error.MessageKey,
                Arguments = error.Arguments,
                FieldError = error,
            });
        }
    }

    private static void ValidatePolicy(
        DriveDefinition definition, ProviderDescriptor? descriptor, DriveValidationContext context, List<DriveValidationError> issues)
    {
        if (context.Policy?.ForStorage(definition.StorageKey)?.Disabled == true)
        {
            Add(issues, DriveOptionKeys.Storage, DriveValidationCode.DisabledByPolicy,
                CapabilityStringKeys.Reasons.DisabledByPolicy);
        }

        if (FindDisallowedAddress(definition, descriptor, context.Policy) is { } hit)
        {
            Add(issues, hit.OptionKey, DriveValidationCode.AddressNotAllowed, DriveStringKeys.Validation.AddressNotAllowed, hit.Host);
        }
    }

    /// <summary>
    /// Finds the first server address of <paramref name="definition"/> that <paramref name="policy"/> does not
    /// allow for its storage kind. <see cref="Validate"/> and the engine's connect path both use it, so a stored
    /// or hand-edited definition that points at a disallowed host is refused at connect even though it was never
    /// re-validated after it was added (the forced axes survive the same edit because
    /// <see cref="DriveDefinitionNormalizer"/> re-coerces them on load; an address cannot be coerced).
    /// </summary>
    /// <param name="definition">The definition; must not be <see langword="null"/>.</param>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> when unknown (the allow-list is then ignored).</param>
    /// <param name="policy">The administrator policy; <see langword="null"/>, or a kind without a non-empty allow-list, allows every address.</param>
    /// <returns>The option key to anchor an error on and the offending host, or <see langword="null"/> when every address is allowed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static (string OptionKey, string Host)? FindDisallowedAddress(
        DriveDefinition definition, ProviderDescriptor? descriptor, MachinePolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (descriptor is null || policy?.ForStorage(definition.StorageKey) is not { AddressAllowList.Count: > 0 } kindPolicy)
        {
            return null;
        }

        foreach ((string optionKey, string host) in EnumerateAddresses(definition, descriptor))
        {
            if (!kindPolicy.IsAddressAllowed(host))
            {
                return (optionKey, host);
            }
        }

        return null;
    }

    /// <summary>
    /// Yields every concrete server host a definition would reach, each with the option key to anchor an error
    /// on: for an address-based kind the primary host and every alternate host (anchored on the host field); for
    /// an object store the host of the resolved endpoint, whether a free endpoint field, a fixed endpoint
    /// template, or the endpoint of the chosen region (anchored on that field). A kind with no address field
    /// yields nothing, so its allow-list is ignored.
    /// </summary>
    private static IEnumerable<(string OptionKey, string Host)> EnumerateAddresses(
        DriveDefinition definition, ProviderDescriptor descriptor)
    {
        if (descriptor.GetField(FieldKeys.Host) is not null)
        {
            string anchor = DriveOptionKeys.Setting(FieldKeys.Host);
            if (definition.GetSetting(FieldKeys.Host) is { } primary)
            {
                yield return (anchor, primary);
            }

            foreach (AddressEntry entry in definition.GetAlternateAddresses())
            {
                yield return (anchor, entry.Host);
            }

            yield break;
        }

        if (descriptor.GetField(FieldKeys.Endpoint) is not null
            && ExtractHost(definition.GetSetting(FieldKeys.Endpoint) ?? ResolveFixedEndpoint(descriptor)) is { } endpointHost)
        {
            yield return (DriveOptionKeys.Setting(FieldKeys.Endpoint), endpointHost);
        }
        else if (descriptor.GetField(FieldKeys.EndpointChoice) is not null
            && ExtractHost(ResolveChosenEndpoint(definition, descriptor)) is { } choiceHost)
        {
            yield return (DriveOptionKeys.Setting(FieldKeys.EndpointChoice), choiceHost);
        }
    }

    private static string? ResolveFixedEndpoint(ProviderDescriptor descriptor)
    {
        string? template = descriptor.Preset.EndpointTemplate;
        return template is { Length: > 0 } && !template.Contains('{', StringComparison.Ordinal) ? template : null;
    }

    /// <summary>
    /// Resolves the endpoint of a kind whose address is picked from a region list
    /// (<see cref="FieldKeys.EndpointChoice"/>): the <see cref="EndpointRegion.Endpoint"/> of the chosen (or
    /// default) region. <see langword="null"/> when the chosen region carries no fixed endpoint URL (its endpoint
    /// is then built from a template with the region, which this pure check cannot resolve; such a kind's
    /// allow-list is best-effort).
    /// </summary>
    private static string? ResolveChosenEndpoint(DriveDefinition definition, ProviderDescriptor descriptor)
    {
        if ((definition.GetSetting(FieldKeys.EndpointChoice) ?? descriptor.Preset.DefaultRegion) is not { } code)
        {
            return null;
        }

        foreach (EndpointRegion region in descriptor.Preset.Regions)
        {
            if (string.Equals(region.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                return region.Endpoint;
            }
        }

        return null;
    }

    private static string? ExtractHost(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        string text = endpoint.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Host : null;
    }

    /// <summary>
    /// Tells whether a settings key names something that belongs in the secret store: a secret field of the
    /// storage kind's form, the content key of a key-file field, a key of <see cref="ProviderSecretKeys"/>,
    /// or a key that starts with <c>proxy.</c>.
    /// </summary>
    /// <param name="settingKey">The key of the provider setting; must not be <see langword="null"/>.</param>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> when unknown (only the well-known keys are then recognised).</param>
    /// <returns><see langword="true"/> when a value under that key must not be part of a definition.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settingKey"/> is <see langword="null"/>.</exception>
    public static bool IsSecretKey(string settingKey, ProviderDescriptor? descriptor)
    {
        ArgumentNullException.ThrowIfNull(settingKey);

        if (settingKey.StartsWith("oauth.", StringComparison.Ordinal)
            || settingKey.StartsWith("proxy.", StringComparison.Ordinal)
            || settingKey is ProviderSecretKeys.Session or ProviderSecretKeys.Cookies or ProviderSecretKeys.PrivateKey
                or DriveSecretKeys.WireGuardConfiguration)
        {
            return true;
        }

        if (descriptor is null)
        {
            return false;
        }

        foreach (ProviderField field in descriptor.Fields)
        {
            if ((field.IsSecret && string.Equals(field.Key, settingKey, StringComparison.Ordinal))
                || string.Equals(field.ContentSecretKey, settingKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static DriveValidationCode Map(SettingValidationCode code) => code switch
    {
        SettingValidationCode.Required => DriveValidationCode.Required,
        SettingValidationCode.OutOfRange => DriveValidationCode.OutOfRange,
        SettingValidationCode.TooLong => DriveValidationCode.TooLong,
        SettingValidationCode.InvalidPath => DriveValidationCode.InvalidPath,
        SettingValidationCode.TooMany => DriveValidationCode.TooMany,
        SettingValidationCode.SecretNotAllowed => DriveValidationCode.SecretNotAllowed,
        SettingValidationCode.SchemaTooNew => DriveValidationCode.SchemaTooNew,
        _ => DriveValidationCode.InvalidValue,
    };

    private static void CheckRange(List<DriveValidationError> issues, string key, long value, long minimum, long maximum)
    {
        if (value < minimum || value > maximum)
        {
            Add(issues, key, DriveValidationCode.OutOfRange, DriveStringKeys.Validation.OutOfRange, Text(minimum), Text(maximum));
        }
    }

    private static void CheckEnum<TEnum>(List<DriveValidationError> issues, string key, TEnum value)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            Add(issues, key, DriveValidationCode.InvalidValue, DriveStringKeys.Validation.InvalidValue);
        }
    }

    private static bool HasIssue(List<DriveValidationError> issues, string key)
    {
        foreach (DriveValidationError issue in issues)
        {
            if (string.Equals(issue.Key, key, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void Add(
        List<DriveValidationError> issues, string key, DriveValidationCode code, string messageKey, params string[] arguments)
    {
        if (!HasIssue(issues, key))
        {
            issues.Add(new DriveValidationError { Key = key, Code = code, MessageKey = messageKey, Arguments = arguments });
        }
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>What is wrong with a candidate drive name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveNameProblem>))]
public enum DriveNameProblem
{
    /// <summary>The name is acceptable.</summary>
    None = 0,

    /// <summary>The name is <see langword="null"/>, empty or only white space.</summary>
    Empty = 1,

    /// <summary>The trimmed name is longer than <see cref="DriveLimits.MaxNameLength"/>.</summary>
    TooLong = 2,

    /// <summary>The name contains one of <see cref="DriveLimits.ForbiddenNameCharacters"/> or a control character.</summary>
    InvalidCharacters = 3,
}

/// <summary>Pure helpers for drive names (which are volume labels).</summary>
public static class DriveNaming
{
    /// <summary>Checks a candidate name.</summary>
    /// <param name="name">The candidate; surrounding white space is ignored.</param>
    /// <returns><see cref="DriveNameProblem.None"/> when acceptable, otherwise the first problem in the order empty, too long, invalid characters.</returns>
    public static DriveNameProblem Check(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return DriveNameProblem.Empty;
        }

        string trimmed = name.Trim();
        if (trimmed.Length > DriveLimits.MaxNameLength)
        {
            return DriveNameProblem.TooLong;
        }

        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || DriveLimits.ForbiddenNameCharacters.Contains(c))
            {
                return DriveNameProblem.InvalidCharacters;
            }
        }

        return DriveNameProblem.None;
    }

    /// <summary>
    /// Turns free text into an acceptable name: forbidden and control characters become underscores, the
    /// text is trimmed and cut to <see cref="DriveLimits.MaxNameLength"/> (a surrogate pair is not split).
    /// </summary>
    /// <param name="text">Any text; <see langword="null"/> counts as empty.</param>
    /// <param name="fallback">The name to return when nothing usable is left; must itself be acceptable.</param>
    /// <returns>A name for which <see cref="Check"/> returns <see cref="DriveNameProblem.None"/>, provided <paramref name="fallback"/> is acceptable.</returns>
    public static string Sanitize(string? text, string fallback = "Drive")
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        char[] buffer = text.Trim().ToCharArray();
        for (int i = 0; i < buffer.Length; i++)
        {
            if (char.IsControl(buffer[i]) || DriveLimits.ForbiddenNameCharacters.Contains(buffer[i]))
            {
                buffer[i] = '_';
            }
        }

        string result = Truncate(new string(buffer), DriveLimits.MaxNameLength).Trim();
        return result.Length == 0 ? fallback : result;
    }

    /// <summary>
    /// Makes a name unique among existing names by appending a counter: the base name itself when it is
    /// free, otherwise the first free of <c>"Name (1)"</c>, <c>"Name (2)"</c> and so on. Comparison ignores
    /// case and surrounding white space.
    /// </summary>
    /// <param name="baseName">The wanted name (the storage kind's suggested drive name); must not be <see langword="null"/>.</param>
    /// <param name="existingNames">The names in use; must not be <see langword="null"/>. <see langword="null"/> entries are ignored.</param>
    /// <returns>A free name of at most <see cref="DriveLimits.MaxNameLength"/> characters; the base name is shortened when the counter would not fit.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static string GetUniqueName(string baseName, IEnumerable<string> existingNames)
    {
        ArgumentNullException.ThrowIfNull(baseName);
        ArgumentNullException.ThrowIfNull(existingNames);

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? existing in existingNames)
        {
            if (existing is not null)
            {
                taken.Add(existing.Trim());
            }
        }

        string name = Truncate(baseName.Trim(), DriveLimits.MaxNameLength).Trim();
        if (!taken.Contains(name))
        {
            return name;
        }

        for (int counter = 1; ; counter++)
        {
            string suffix = string.Create(CultureInfo.InvariantCulture, $" ({counter})");
            string candidate = Truncate(name, DriveLimits.MaxNameLength - suffix.Length).TrimEnd() + suffix;
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        int length = Math.Max(0, maxLength);
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }
}

/// <summary>Pure helpers for choosing drive letters.</summary>
public static class DriveLetters
{
    /// <summary>The letters the drive form offers, in display order: Z down to D (23 entries). The list is immutable.</summary>
    public static IReadOnlyList<char> Offered { get; } = Array.AsReadOnly(BuildOffered());

    /// <summary>
    /// Chooses the letter a new drive is given by default: the highest offered letter that is free on the
    /// machine and not reserved.
    /// </summary>
    /// <param name="letters">The state of the machine's letters (<see cref="IVolumeMounter.GetDriveLettersAsync"/>); <see langword="null"/> or empty means "nothing is known", and every offered letter then counts as free.</param>
    /// <param name="reserved">Letters to skip although they are free - for example the letters other drives name; <see langword="null"/> for none. Compared ignoring case.</param>
    /// <returns>The letter (upper case), or <see langword="null"/> when no offered letter is left.</returns>
    public static char? ChooseDefault(IReadOnlyList<DriveLetterInfo>? letters, IEnumerable<char>? reserved = null)
    {
        var unavailable = new HashSet<char>();
        if (reserved is not null)
        {
            foreach (char letter in reserved)
            {
                unavailable.Add(char.ToUpperInvariant(letter));
            }
        }

        if (letters is not null)
        {
            foreach (DriveLetterInfo info in letters)
            {
                if (!info.IsAvailable)
                {
                    unavailable.Add(char.ToUpperInvariant(info.Letter));
                }
            }
        }

        foreach (char candidate in Offered)
        {
            if (!unavailable.Contains(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>The letters that drive definitions name explicitly for a letter mount.</summary>
    /// <param name="drives">The definitions; must not be <see langword="null"/>.</param>
    /// <param name="except">A drive to leave out (the one being edited); <see langword="null"/> for none.</param>
    /// <returns>The distinct letters, upper case, in ascending order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="drives"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<char> GetNamedLetters(IEnumerable<DriveDefinition> drives, Guid? except = null)
    {
        ArgumentNullException.ThrowIfNull(drives);

        var letters = new SortedSet<char>();
        foreach (DriveDefinition drive in drives)
        {
            if (drive.Id != except && drive.Mount is { Target: MountTargetKind.DriveLetter, Letter: { } letter })
            {
                letters.Add(char.ToUpperInvariant(letter));
            }
        }

        return [.. letters];
    }

    private static char[] BuildOffered()
    {
        var letters = new char[DriveLimits.LastOfferedLetter - DriveLimits.FirstOfferedLetter + 1];
        for (int i = 0; i < letters.Length; i++)
        {
            letters[i] = (char)(DriveLimits.LastOfferedLetter - i);
        }

        return letters;
    }
}
