using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>Something a run reports about one selected Plex library.</summary>
/// <param name="Title">The library's title (untrusted text from Plex); <c>null</c> when Plex does not list it.</param>
/// <param name="Reason">One of the <c>library_</c> values of <see cref="Reasons"/>.</param>
internal sealed record LibraryNote(int Section, string? Title, string Reason);

/// <summary>What a run read from the selected Plex libraries.</summary>
/// <param name="Items">The episodes and films of every library in <paramref name="Read"/>.</param>
/// <param name="History">The owner's plays in those libraries, by rating key.</param>
/// <param name="Read">The libraries that were read, in the order of the settings.</param>
/// <param name="Notes">The libraries that were left out, and the movie libraries that are not confirmed.</param>
/// <param name="HeldKeys">
/// The rating keys of the films in a movie library that <see cref="ReconcileRules.Confirms"/> says no to: they are
/// planned and listed, and nothing is written for them.
/// </param>
internal sealed record LibraryReading(
    IReadOnlyList<PlexItem> Items,
    IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> History,
    IReadOnlyList<PlexSection> Read,
    IReadOnlyList<LibraryNote> Notes,
    IReadOnlySet<string> HeldKeys)
{
    /// <summary>
    /// A note for each movie library that has films while Shoko knows no path of any of them. That is either a library
    /// without anime or a wrong path map, and its rows alone would not tell. A film Plex lists without a path says
    /// nothing about either, so it does not count.
    /// </summary>
    public static IEnumerable<LibraryNote> WithoutMatch(
        IReadOnlyList<PlexSection> read, IReadOnlyList<PlexItem> items, PathMatcher matcher)
    {
        foreach (var section in read.Where(s => s.Type == PlexSectionTypes.Movie))
        {
            var films = items.Where(i => i.Section == section.Key && i.Paths.Any()).ToList();
            if (films.Count > 0 && films.All(film => film.Paths.All(path => matcher.Lookup(path) is NoMatch)))
                yield return new LibraryNote(section.Key, section.Title, Reasons.LibraryWithoutMatch);
        }
    }

    /// <summary>The report row of a note. It names no Plex item, so it is listed whatever items the run's scope names.</summary>
    public static Outcome Row(LibraryNote note) => new(
        new ReconcileAction(
            ActionKind.Report,
            Rule.R4,
            RatingKey: null,
            FileId: null,
            Fid: null,
            EquatableArray<int>.Empty,
            When: null,
            note.Reason,
            Title: note.Title),
        Status.Reported,
        FormattableString.Invariant($"id {note.Section}"));
}
