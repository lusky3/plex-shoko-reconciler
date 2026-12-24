using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Plex;

public sealed record PlexSection(int Key, string Title, string Type);

/// <summary>The values of <see cref="PlexSection.Type"/> for the libraries a run can read.</summary>
public static class PlexSectionTypes
{
    public const string Show = "show";
    public const string Movie = "movie";

    /// <summary>Whether a run can read a library of this type: only TV and movie libraries are synced.</summary>
    public static bool CanBeSynced(string type) => type is Show or Movie;
}

/// <summary>An account of the Plex server. <see cref="Name"/> is untrusted text and may be empty.</summary>
public sealed record PlexAccount(long Id, string Name);

/// <summary>What went wrong with a Plex request, for callers that explain it to an admin.</summary>
public enum PlexFailureKind
{
    /// <summary>Anything without a case of its own: an HTTP error, an unexpected body, a missing setting.</summary>
    Other,

    /// <summary>HTTP 401: the token was not accepted.</summary>
    TokenRejected,

    /// <summary>No HTTP answer arrived: a timeout or a connection failure.</summary>
    NoAnswer,

    /// <summary>A 3xx answer. Redirects are not followed, because the token would go to the address they name.</summary>
    Redirect,

    /// <summary>No request failed: the Plex address or token in the settings changed while a run was reading.</summary>
    ServerChanged,
}

/// <summary>A failed request to a Plex server or plex.tv, or a run stopped because the Plex server changed. The message never holds a token or a redirect target.</summary>
/// <param name="statusCode">The HTTP status of the answer, when there was one.</param>
public class PlexException(
    string message, Exception? inner = null, PlexFailureKind kind = PlexFailureKind.Other, int? statusCode = null)
    : Exception(message, inner)
{
    public PlexFailureKind Kind { get; } = kind;

    public int? StatusCode { get; } = statusCode;

    /// <summary>The kind an HTTP error status stands for.</summary>
    public static PlexFailureKind KindOf(int statusCode) => statusCode switch
    {
        401 => PlexFailureKind.TokenRejected,
        >= 300 and < 400 => PlexFailureKind.Redirect,
        _ => PlexFailureKind.Other,
    };
}

public interface IPlexClient
{
    Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct = default);

    /// <summary>The films of a movie library, each with <see cref="PlexItem.IsFilm"/> set.</summary>
    Task<IReadOnlyList<PlexItem>> ListFilmsAsync(int section, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct = default);

    Task<IReadOnlyList<PlexAccount>> GetAccountsAsync(CancellationToken ct = default);

    /// <summary>Whether the server holds at least one play of the account, asked with a request for one history row.</summary>
    Task<bool> HasPlaysAsync(long accountId, CancellationToken ct = default);

    /// <summary>
    /// The plays of one account in one library, grouped by rating key and sorted. A row that names another account, or no
    /// readable one, fails the read, so that nobody's plays are taken for another person's.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetAccountHistoryAsync(
        int section, long accountId, CancellationToken ct = default);

    /// <summary>
    /// The view count of the named items, read without listing a library. An item Plex does not return is absent
    /// from the result. Every key must be 1 to 20 digits.
    /// </summary>
    Task<IReadOnlyDictionary<string, int>> GetViewCountsAsync(IReadOnlyCollection<string> ratingKeys, CancellationToken ct = default);

    Task MarkPlayedAsync(string ratingKey, CancellationToken ct = default);
}
