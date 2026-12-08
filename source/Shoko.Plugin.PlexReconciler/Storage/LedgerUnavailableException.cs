using Microsoft.Data.Sqlite;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// The ledger database cannot be opened or used right now. Nothing was changed: the store never recreates or
/// replaces the file, because the rating keys and file ids in it are what keeps a write from being repeated or a
/// scrobble time from being taken for a watch. The message names the cause and the error type, never the path.
/// </summary>
public sealed class LedgerUnavailableException : Exception
{
    public const string Corrupt = "corrupt";
    public const string Locked = "locked";
    public const string ReadOnly = "read-only";
    public const string Inaccessible = "inaccessible";
    public const string Unknown = "unknown";

    // SQLite primary result codes (https://www.sqlite.org/rescode.html).
    private const int SqlitePerm = 3;
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteReadOnly = 8;
    private const int SqliteIoErr = 10;
    private const int SqliteCorrupt = 11;
    private const int SqliteFull = 13;
    private const int SqliteCantOpen = 14;
    private const int SqliteAuth = 23;
    private const int SqliteNotADb = 26;

    private LedgerUnavailableException(string cause, string error)
        : base($"the ledger is unavailable: {cause} ({error})") =>
        Cause = cause;

    /// <summary>
    /// <see cref="Corrupt"/>, <see cref="Locked"/>, <see cref="ReadOnly"/>, <see cref="Inaccessible"/> or
    /// <see cref="Unknown"/>.
    /// </summary>
    public string Cause { get; }

    /// <summary>
    /// The exception for a failure that means the ledger file cannot be used, or null for any other failure. The
    /// original is not attached: an I/O exception's message holds the path.
    /// </summary>
    /// <param name="opening">While opening, every SQLite error counts; later, only the ones about the file itself.</param>
    internal static LedgerUnavailableException? For(Exception failure, bool opening) => failure switch
    {
        SqliteException sqlite when CauseOf(sqlite.SqliteErrorCode) is { } cause => new(cause, $"SQLite error {sqlite.SqliteErrorCode}"),
        SqliteException sqlite when opening => new(Unknown, $"SQLite error {sqlite.SqliteErrorCode}"),
        IOException or UnauthorizedAccessException => new(Inaccessible, failure.GetType().Name),
        _ => null,
    };

    private static string? CauseOf(int sqliteErrorCode) => sqliteErrorCode switch
    {
        SqliteNotADb or SqliteCorrupt => Corrupt,
        SqliteBusy or SqliteLocked => Locked,
        SqliteReadOnly => ReadOnly,
        SqliteCantOpen or SqlitePerm or SqliteAuth or SqliteIoErr or SqliteFull => Inaccessible,
        _ => null,
    };
}
