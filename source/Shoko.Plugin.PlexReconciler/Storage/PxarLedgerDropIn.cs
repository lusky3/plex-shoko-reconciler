using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// Moving over from the PXAR container: a copy of its <c>ledger.sqlite</c> placed in the plugin's data directory as
/// <see cref="FileName"/> is imported into the plugin's ledger when Shoko starts (<see cref="LedgerStore.ImportPxar"/>)
/// and then renamed to <c>pxar-ledger.sqlite.imported</c>, so it is read once. Without it, items PXAR marked played
/// (R1) look like real Plex watches dated by PXAR's own scrobble.
/// </summary>
public sealed class PxarLedgerDropIn(string directory, LedgerStore ledger, ILogger? logger)
{
    public const string FileName = "pxar-ledger.sqlite";

    private const string ImportedSuffix = ".imported";

    /// <summary>Imports the dropped-in file, if there is one. Never throws: Setup must not stop Shoko from starting.</summary>
    public void Run()
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
            return;
        try
        {
            var result = ledger.ImportPxar(path);
            logger?.LogInformation(
                "Imported the PXAR ledger {File}: {Marks} Plex item(s) PXAR marked played and {Watches} watch(es) it applied. "
                + "{AlreadyImported} row(s) were imported before, and {Skipped} were left out (failed, unfinished or unreadable writes)",
                FileName,
                result.Marks,
                result.Watches,
                result.AlreadyImported,
                result.Skipped);
            File.Move(path, ImportedPath(path));
        }
        catch (Exception ex)
        {
            logger?.LogError(
                ex,
                "The PXAR ledger {File} could not be imported; it is left in place and tried again at the next start",
                FileName);
        }
    }

    /// <summary>Where the imported file goes; an earlier imported file is kept and the new one gets a timestamp.</summary>
    private static string ImportedPath(string path)
    {
        var target = path + ImportedSuffix;
        return File.Exists(target)
            ? target + "." + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)
            : target;
    }
}
