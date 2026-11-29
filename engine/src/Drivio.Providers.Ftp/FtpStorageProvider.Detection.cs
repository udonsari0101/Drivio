using FluentFTP;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

internal sealed partial class FtpStorageProvider
{
    /// <summary>
    /// Learns what the server can do, on the first connection of a connect: <c>FEAT</c>, <c>SYST</c>,
    /// <c>PWD</c>, a <c>REST 0</c> probe where <c>REST STREAM</c> is not announced, the configured root, and
    /// the case rule of names. The result is cached for every connection of this connect.
    /// </summary>
    private async Task<FtpServerFeatures> DetectFeaturesAsync(AsyncFtpClient client, FtpSettings settings, CancellationToken cancellationToken)
    {
        FtpReply feat = await client.Execute("FEAT", cancellationToken).ConfigureAwait(false);
        IEnumerable<string> featLines = feat.Success && feat.InfoMessages is { } info
            ? info.Split('\n')
            : [];
        (List<string> lines, HashSet<string> facts) = FtpServerFeatures.ParseFeatures(featLines);
        bool Announced(string name) => lines.Any(line => line.Equals(name, StringComparison.Ordinal) || line.StartsWith(name + " ", StringComparison.Ordinal));

        bool mlst = Announced("MLST") || Announced("MLSD") || client.HasFeature(FtpCapability.MLST);
        bool restart = Announced("REST STREAM") || client.HasFeature(FtpCapability.REST);
        if (!restart)
        {
            FtpReply rest = await client.Execute("REST 0", cancellationToken).ConfigureAwait(false);
            restart = rest.Code == "350";
        }

        string? home = null;
        FtpReply pwd = await client.Execute("PWD", cancellationToken).ConfigureAwait(false);
        if (pwd.Success)
        {
            home = ParseQuotedPath(pwd.Message);
        }

        FtpReply cwd = await client.Execute("CWD " + Command(settings.RootPath), cancellationToken).ConfigureAwait(false);
        if (!cwd.Success)
        {
            throw FtpErrors.FromReply(cwd, "Opening the configured folder", FtpErrors.SaysDenied(cwd.Message) ? StorageErrorKind.AccessDenied : StorageErrorKind.NotFound);
        }

        FtpOperatingSystem os = client.ServerOS;
        bool caseSensitive = os != FtpOperatingSystem.Windows
            && await ProbeCaseSensitivityAsync(client, settings.RootPath, home, cancellationToken).ConfigureAwait(false);
        bool mdtm = Announced("MDTM") || client.HasFeature(FtpCapability.MDTM);
        return new FtpServerFeatures
        {
            FeatureLines = lines,
            MachineFacts = facts,
            SystemType = client.SystemType,
            ServerType = client.ServerType,
            ServerOs = os,
            ListingMode = mlst && !_options.ForceClassicListing ? FtpListingMode.Machine : FtpListingMode.Classic,
            Mlst = mlst,
            Size = Announced("SIZE") || client.HasFeature(FtpCapability.SIZE),
            Mdtm = mdtm,
            Restart = restart,
            Mfmt = Announced("MFMT") || client.HasFeature(FtpCapability.MFMT),
            Mfct = Announced("MFCT") || client.HasFeature(FtpCapability.MFCT),
            SiteUtime = Announced("SITE UTIME") || client.HasFeature(FtpCapability.SITE_UTIME),
            MdtmWrite = mdtm && client.ServerType == FtpServer.VsFTPd,
            Available = Announced("AVBL") || client.HasFeature(FtpCapability.AVBL),
            ModeZ = Announced("MODE Z") || client.HasFeature(FtpCapability.MODE_Z),
            Utf8 = Announced("UTF8") || client.HasFeature(FtpCapability.UTF8),
            CaseSensitive = caseSensitive,
            HomePath = home,
        };
    }

    /// <summary>
    /// Finds out whether the server matches names by case: changes into the configured folder (or the start
    /// folder) spelled with the letter case swapped. Without a folder name that has letters there is nothing
    /// to compare, and the server is taken to be case-sensitive, as Unix servers are.
    /// </summary>
    private static async Task<bool> ProbeCaseSensitivityAsync(AsyncFtpClient client, StoragePath root, string? home, CancellationToken cancellationToken)
    {
        string? probe = null;
        foreach (string candidate in new[] { root.Value, home ?? string.Empty })
        {
            if (candidate.Any(char.IsLetter) && !candidate.Contains('\r', StringComparison.Ordinal) && !candidate.Contains('\n', StringComparison.Ordinal))
            {
                probe = candidate;
                break;
            }
        }

        if (probe is null)
        {
            return true;
        }

        string swapped = SwapCase(probe);
        if (string.Equals(swapped, probe, StringComparison.Ordinal))
        {
            return true;
        }

        FtpReply reply = await client.Execute("CWD " + swapped, cancellationToken).ConfigureAwait(false);
        return !reply.Success;
    }

    /// <summary>
    /// In active mode the server connects back to this computer for every transfer, which firewalls and
    /// address translation often prevent. A listing of the root proves at connect that it works; when it does
    /// not, the drive's passive-mode option is named as the setting to change.
    /// </summary>
    private async Task VerifyActiveModeAsync(AsyncFtpClient client, FtpSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            await client.GetNameListing(settings.RootPath.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new StorageException(
                StorageErrorKind.InvalidConfiguration,
                "Data connections in active mode failed; switch the drive to passive mode.",
                exception)
            {
                SettingKey = FieldKeys.FtpPassive,
                ProviderCode = FtpErrors.CodeOf(exception) is int code and > 0 ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            };
        }
    }

    /// <summary>The path in a <c>257 "path"</c> reply, with doubled quotes undone.</summary>
    internal static string? ParseQuotedPath(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        int start = message.IndexOf('"', StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var builder = new System.Text.StringBuilder();
        for (int i = start + 1; i < message.Length; i++)
        {
            if (message[i] == '"')
            {
                if (i + 1 < message.Length && message[i + 1] == '"')
                {
                    builder.Append('"');
                    i++;
                    continue;
                }

                return builder.ToString();
            }

            builder.Append(message[i]);
        }

        return null;
    }

    private static string SwapCase(string text)
    {
        char[] characters = text.ToCharArray();
        for (int i = 0; i < characters.Length; i++)
        {
            char c = characters[i];
            characters[i] = char.IsUpper(c) ? char.ToLowerInvariant(c) : char.IsLower(c) ? char.ToUpperInvariant(c) : c;
        }

        return new string(characters);
    }
}
