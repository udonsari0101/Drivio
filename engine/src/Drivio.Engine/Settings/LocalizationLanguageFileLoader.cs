using Drivio.Core.Engine;
using Drivio.Localization;

namespace Drivio.Engine.Settings;

/// <summary>
/// Reads and checks a custom language file with the reader of <c>Drivio.Localization</c>
/// (<see cref="LanguageFileReader"/>), so that the engine judges a file exactly as the user interface that
/// shows it: the same format, the same known keys, the same counts (CR-055).
/// </summary>
internal sealed class LocalizationLanguageFileLoader : ILanguageFileLoader
{
    /// <inheritdoc />
    public async ValueTask<LanguageFileResult> LoadAsync(string filePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        LanguageFileReadResult read = await LanguageFileReader.ReadFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        return read.ToEngineResult();
    }
}
