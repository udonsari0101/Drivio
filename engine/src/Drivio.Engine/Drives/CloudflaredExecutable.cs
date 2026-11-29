using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Drivio.Core.Drives;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>Installs and verifies the pinned client in Drivio's user data directory.</summary>
internal sealed class CloudflaredExecutable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<string> GetAsync(string directory, CancellationToken cancellationToken)
    {
        using Stream manifestStream = typeof(CloudflaredExecutable).Assembly.GetManifestResourceStream("Drivio.Engine.cloudflared-release.json")!;
        using JsonDocument manifest = JsonDocument.Parse(manifestStream);
        JsonElement root = manifest.RootElement;
        string platform = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "unsupported";
        string platformKey = platform + "-" + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        if (!root.GetProperty("assets").TryGetProperty(platformKey, out JsonElement entry))
        {
            throw StorageException.NotSupported("Cloudflare Access on this operating system and architecture");
        }

        string version = root.GetProperty("version").GetString()!;
        var asset = Asset.Read(entry);
        string targetDirectory = Path.Combine(directory, "cloudflared", version, platformKey);
        string executable = Path.Combine(targetDirectory, OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await MatchesAsync(executable, asset.ExecutableSize, asset.ExecutableHash, cancellationToken).ConfigureAwait(false))
            {
                return executable;
            }

            Directory.CreateDirectory(targetDirectory);
            string temporary = Path.Combine(targetDirectory, Guid.NewGuid().ToString("N"));
            string downloaded = temporary + ".download";
            try
            {
                await DownloadAsync(asset, downloaded, cancellationToken).ConfigureAwait(false);
                string candidate = downloaded;
                if (asset.Archive)
                {
                    await ExtractAsync(asset, downloaded, temporary, cancellationToken).ConfigureAwait(false);
                    candidate = temporary;
                }

                if (!await MatchesAsync(candidate, asset.ExecutableSize, asset.ExecutableHash, cancellationToken).ConfigureAwait(false))
                {
                    throw Invalid("the client failed its SHA-256 verification");
                }

                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(candidate, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                File.Move(candidate, executable, overwrite: true);
                return executable;
            }
            finally
            {
                File.Delete(temporary);
                File.Delete(downloaded);
            }
        }
        catch (HttpRequestException)
        {
            throw StorageException.Offline("The pinned Cloudflare Access client could not be downloaded from GitHub.");
        }
        catch (IOException)
        {
            throw Invalid("the client download could not be verified or saved");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task DownloadAsync(Asset asset, string path, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await DownloadCheckedAsync(asset, path, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Timeout("downloading the Cloudflare Access client");
        }
    }

    private static async Task DownloadCheckedAsync(Asset asset, string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            long remaining = asset.Size;
            byte[] buffer = new byte[65536];
            int count;
            while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                remaining -= count;
                if (remaining < 0)
                {
                    throw Invalid("the download is larger than its pinned size");
                }
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }
        }

        if (!await MatchesAsync(path, asset.Size, asset.Hash, cancellationToken).ConfigureAwait(false))
        {
            throw Invalid("the download failed its SHA-256 verification");
        }
    }

    private static async Task ExtractAsync(Asset asset, string archive, string path, CancellationToken cancellationToken)
    {
        await using FileStream file = File.OpenRead(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);
        TarEntry? entry;
        while ((entry = await tar.GetNextEntryAsync(cancellationToken: cancellationToken).ConfigureAwait(false)) is not null)
        {
            if (entry.Name == asset.Entry && entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && entry.Length == asset.ExecutableSize && entry.DataStream is { } data)
            {
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                await data.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        throw Invalid("the verified archive does not contain the expected executable");
    }

    private static async Task<bool> MatchesAsync(string path, long size, string hash, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        await using FileStream stream = File.OpenRead(path);
        return stream.Length == size && string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)
            .ConfigureAwait(false)), hash, StringComparison.OrdinalIgnoreCase);
    }

    private static StorageException Invalid(string message) => StorageException.InvalidConfiguration(DriveOptionKeys.UseProxy, message);

    private sealed record Asset(Uri Url, long Size, string Hash, bool Archive, string Entry, long ExecutableSize, string ExecutableHash)
    {
        public static Asset Read(JsonElement item)
        {
            bool archive = item.GetProperty("format").GetString() == "tgz";
            long size = item.GetProperty("size").GetInt64();
            string hash = item.GetProperty("sha256").GetString()!;
            return new Asset(new Uri(item.GetProperty("url").GetString()!), size, hash, archive,
                item.GetProperty("entry").GetString()!, archive ? item.GetProperty("executableSize").GetInt64() : size,
                archive ? item.GetProperty("executableSha256").GetString()! : hash);
        }
    }
}
