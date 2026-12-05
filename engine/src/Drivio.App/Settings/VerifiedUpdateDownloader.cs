using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Drivio.Core.Settings;

namespace Drivio.App.Settings;

/// <summary>Downloads only a matching official GitHub release asset into a private, disposable staging directory.</summary>
internal sealed class VerifiedUpdateDownloader(HttpMessageHandler? handler = null)
{
    private const long MaximumSize = 512L * 1024 * 1024;
    private const int MaximumRedirects = 5;
    private const string ReleasePrefix = "/udonsari0101/Drivio/releases/download/";
    private readonly HttpMessageHandler? _handler = handler;

    /// <summary>Checks metadata before exposing the install action or making any request.</summary>
    internal static bool IsTrustedAsset(UpdateInstallerAsset? asset)
    {
        if (asset is null || asset.FileName is null || asset.DownloadUri is null || asset.Sha256 is null
            || asset.Size is <= 0 or > MaximumSize || asset.Sha256.Length != 64
            || !asset.Sha256.All(char.IsAsciiHexDigit) || !IsExpectedName(asset.FileName))
        {
            return false;
        }

        Uri uri = asset.DownloadUri;
        if (!IsHttpsHost(uri, "github.com") || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || !uri.AbsolutePath.StartsWith(ReleasePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = uri.AbsolutePath[ReleasePrefix.Length..];
        string[] segments = rest.Split('/');
        string tag = segments.Length == 2 ? Uri.UnescapeDataString(segments[0]) : string.Empty;
        return segments.Length == 2 && tag.Length is > 0 and <= 128
            && !tag.Contains("..", StringComparison.Ordinal)
            && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+')
            && string.Equals(segments[0], Uri.EscapeDataString(tag), StringComparison.Ordinal)
            && string.Equals(segments[1], Uri.EscapeDataString(asset.FileName), StringComparison.Ordinal)
            && asset.FileName.StartsWith($"Drivio-Setup-{(tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag)}-",
                StringComparison.Ordinal);
    }

    /// <summary>Streams the asset with an exact byte count and SHA-256 check. A failed or cancelled operation removes its stage.</summary>
    internal async Task<StagedUpdateInstaller> DownloadAsync(
        UpdateInstallerAsset asset, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        if (!IsTrustedAsset(asset))
        {
            throw new InvalidDataException("Update asset metadata was rejected.");
        }

        string stage = Directory.CreateTempSubdirectory("Drivio-update-").FullName;
        string destination = Path.Combine(stage, asset.FileName);
        try
        {
            using HttpMessageHandler transport = _handler ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None,
            };
            using var client = new HttpClient(transport, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            Uri address = asset.DownloadUri;
            HttpResponseMessage? response = null;
            try
            {
                for (int redirect = 0; redirect <= MaximumRedirects; redirect++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, address);
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                        or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                    {
                        break;
                    }

                    Uri? location = response.Headers.Location;
                    Uri next = location is null ? throw new InvalidDataException("Update redirect has no location.")
                        : location.IsAbsoluteUri ? location : new Uri(address, location);
                    if (!IsTrustedRedirect(next, asset.DownloadUri))
                    {
                        throw new InvalidDataException("Update redirect was rejected.");
                    }

                    response.Dispose();
                    response = null;
                    address = next;
                }

                if (response is null || (int)response.StatusCode is >= 300 and < 400)
                {
                    throw new InvalidDataException("Update redirect limit was reached.");
                }

                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } length && length != asset.Size)
                {
                    throw new InvalidDataException("Update size did not match the release metadata.");
                }

                await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[128 * 1024];
                long total = 0;
                long lastPercent = -1;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    if (total > asset.Size - read)
                    {
                        throw new InvalidDataException("Update exceeded the declared size.");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    total += read;
                    long percent = total * 100 / asset.Size;
                    if (percent != lastPercent)
                    {
                        progress?.Report(total);
                        lastPercent = percent;
                    }
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (total != asset.Size || !CryptographicOperations.FixedTimeEquals(
                    hasher.GetHashAndReset(), Convert.FromHexString(asset.Sha256)))
                {
                    throw new InvalidDataException("Update integrity check failed.");
                }

                return new StagedUpdateInstaller(stage, destination, asset.Sha256);
            }
            finally
            {
                response?.Dispose();
            }
        }
        catch
        {
            DeleteStage(stage, destination);
            throw;
        }
    }

    private static bool IsExpectedName(string fileName)
    {
        string architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => string.Empty,
        };
        string prefix = "Drivio-Setup-";
        string suffix = $"-{architecture}.exe";
        return architecture.Length != 0 && fileName.StartsWith(prefix, StringComparison.Ordinal)
            && fileName.EndsWith(suffix, StringComparison.Ordinal) && fileName.Length is > 20 and <= 180
            && fileName[prefix.Length..^suffix.Length].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+')
            && !fileName.Contains("..", StringComparison.Ordinal);
    }

    private static bool IsTrustedRedirect(Uri uri, Uri original) =>
        IsHttpsHost(uri, "release-assets.githubusercontent.com")
        || IsHttpsHost(uri, "objects.githubusercontent.com")
        || (IsHttpsHost(uri, "github.com") && uri == original);

    private static bool IsHttpsHost(Uri uri, string host) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo) && string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase);

    internal static void DeleteStage(string directory, string file)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
                File.Delete(file);
                Directory.Delete(directory, recursive: false);
            }
        }
        catch (IOException)
        {
            // Best effort after a failed or cancelled download.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort after a failed or cancelled download.
        }
    }
}

/// <summary>A verified download that can be rechecked just before it is launched.</summary>
internal sealed record StagedUpdateInstaller(string DirectoryPath, string FilePath, string Sha256)
{
    internal bool LaunchVerified()
    {
        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), Convert.FromHexString(Sha256)))
            {
                return false;
            }

            // Keep the read handle open through process creation so another process cannot replace or write the file.
            using System.Diagnostics.Process? process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(FilePath)
            {
                UseShellExecute = true,
                WorkingDirectory = DirectoryPath,
            });
            return process is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    internal void Delete() => VerifiedUpdateDownloader.DeleteStage(DirectoryPath, FilePath);
}
