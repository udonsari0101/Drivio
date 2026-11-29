using System.Text.Json.Nodes;
using Drivio.Core.Drives;
using Drivio.Core.Settings;

namespace Drivio.Engine.Stores;

/// <summary>
/// One forward migration of a stored JSON object: it turns an object of schema version
/// <see cref="FromVersion"/> into one of version <see cref="FromVersion"/> + 1. The store sets the version
/// member itself after the step.
/// </summary>
/// <param name="FromVersion">The version the step starts from.</param>
/// <param name="Migrate">The transformation; it may change the object in place and return it, or return a new one. It must not throw for objects of its version.</param>
public sealed record StoreMigrationStep(int FromVersion, Func<JsonObject, JsonObject> Migrate);

/// <summary>
/// The schema facts a store works with: the version it writes, the oldest it migrates, and the migration
/// steps in between. The public stores use the versions of the contracts and the steps of this build;
/// tests pass other values to prove migration and preservation.
/// </summary>
public sealed record StoreSchema
{
    /// <summary>The schema of the drive definitions of this build (<see cref="DriveSchema"/>); no migration exists yet.</summary>
    public static StoreSchema Drives { get; } = new()
    {
        CurrentVersion = DriveSchema.CurrentVersion,
        OldestSupportedVersion = DriveSchema.OldestSupportedVersion,
    };

    /// <summary>The schema of the settings document of this build (<see cref="SettingsSchema"/>); no migration exists yet.</summary>
    public static StoreSchema Settings { get; } = new()
    {
        CurrentVersion = SettingsSchema.CurrentVersion,
        OldestSupportedVersion = SettingsSchema.OldestSupportedVersion,
    };

    /// <summary>The version this build writes.</summary>
    public required int CurrentVersion { get; init; }

    /// <summary>The oldest version this build can migrate; older objects are unreadable.</summary>
    public required int OldestSupportedVersion { get; init; }

    /// <summary>The steps for one stored object (a drive definition, or the settings document), by <see cref="StoreMigrationStep.FromVersion"/>. Never <see langword="null"/>.</summary>
    public IReadOnlyList<StoreMigrationStep> Steps { get; init; } = [];

    /// <summary>The steps for the shape of the drive document itself (its root object). Never <see langword="null"/>.</summary>
    public IReadOnlyList<StoreMigrationStep> DocumentSteps { get; init; } = [];

    /// <summary>Migrates an object from its version to <see cref="CurrentVersion"/>.</summary>
    /// <param name="node">The object; changed in place or replaced.</param>
    /// <param name="fromVersion">Its version, between <see cref="OldestSupportedVersion"/> and <see cref="CurrentVersion"/>.</param>
    /// <param name="steps">The steps to use.</param>
    /// <returns>The object in the current version.</returns>
    /// <exception cref="InvalidOperationException">A step between the two versions is missing.</exception>
    internal JsonObject MigrateForward(JsonObject node, int fromVersion, IReadOnlyList<StoreMigrationStep> steps)
    {
        JsonObject current = node;
        for (int version = fromVersion; version < CurrentVersion; version++)
        {
            StoreMigrationStep step = steps.FirstOrDefault(candidate => candidate.FromVersion == version)
                ?? throw new InvalidOperationException($"No migration from schema version {version} exists.");
            current = step.Migrate(current) ?? throw new InvalidOperationException($"The migration from schema version {version} returned nothing.");
            StoreJson.SetSchemaVersion(current, version + 1);
        }

        StoreJson.SetSchemaVersion(current, CurrentVersion);
        return current;
    }
}
