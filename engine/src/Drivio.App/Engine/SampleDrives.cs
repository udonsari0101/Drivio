using Drivio.Core.Drives;
using Drivio.Core.Providers;

namespace Drivio.App.Engine;

/// <summary>The drives the development fake engine starts with, so that the window shows a populated list.</summary>
internal static class SampleDrives
{
    /// <summary>Creates the sample drives: two WebDAV drives and an SFTP drive of the catalogue, with the values their forms require.</summary>
    /// <param name="now">The creation time.</param>
    /// <returns>The definitions.</returns>
    public static IReadOnlyList<DriveDefinition> Create(DateTimeOffset now)
    {
        (string Name, string Key, char Letter, Dictionary<string, string> Settings)[] samples =
        [
            ("Team share", "webdav", 'R', new() { [FieldKeys.Host] = "dav.example.test", [FieldKeys.Anonymous] = "true" }),
            ("Build server", "sftp", 'S', new() { [FieldKeys.Host] = "sftp.example.test", [FieldKeys.UserName] = "builder" }),
            ("Archive", "webdav", 'T', new() { [FieldKeys.Host] = "archive.example.test", [FieldKeys.Anonymous] = "true" }),
        ];

        var drives = new List<DriveDefinition>();
        int order = 0;
        foreach ((string name, string key, char letter, Dictionary<string, string> settings) in samples)
        {
            string storageKey = StorageCatalog.Find(key)?.Key ?? StorageCatalog.All[order % StorageCatalog.All.Count].Key;
            drives.Add(new DriveDefinition
            {
                Id = Guid.NewGuid(),
                Name = name,
                StorageKey = storageKey,
                Mount = new DriveMountOptions { Letter = letter },
                Settings = settings,
                Order = order++,
                CreatedUtc = now,
                ModifiedUtc = now,
            });
        }

        return drives.AsReadOnly();
    }
}
