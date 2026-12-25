namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>One position of a paired user that went to Shoko, or that Shoko did not save.</summary>
/// <param name="Server">The address of the Plex server the item is on.</param>
/// <param name="PlexMs">The position the user stopped at.</param>
/// <param name="ShokoMs">What Shoko had before.</param>
/// <param name="Applied">False when the save failed.</param>
public sealed record PairedCopy(
    string Server, string RatingKey, long PlexAccountId, long PlexMs, long ShokoMs, DateTimeOffset At, bool Applied);

/// <summary>
/// The latest copies for paired users, for the Status page: nothing is stored for them (<c>specs/resume-position.md</c>,
/// B-1). Held in memory only and without the account's name. Safe to use from any thread.
/// </summary>
public sealed class PairedCopies
{
    /// <summary>How many copies are kept.</summary>
    public const int Kept = 10;

    private readonly Lock _gate = new();
    private readonly List<PairedCopy> _newestFirst = [];

    public void Add(PairedCopy copy)
    {
        lock (_gate)
        {
            _newestFirst.Insert(0, copy);
            if (_newestFirst.Count > Kept)
                _newestFirst.RemoveAt(Kept);
        }
    }

    /// <summary>The kept copies of one Plex server, newest first.</summary>
    public IReadOnlyList<PairedCopy> Latest(string server)
    {
        lock (_gate)
            return [.. _newestFirst.Where(copy => copy.Server == server)];
    }
}
