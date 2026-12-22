using Shoko.Plugin.PlexReconciler.Config;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>A Shoko user, with what decides whether it can be paired with a Plex account.</summary>
public sealed record ShokoUserInfo(int Id, string Name, bool IsAnidbUser);

/// <summary>Shoko's users, and the one the Plex owner syncs with (<c>null</c> when there is none).</summary>
public sealed record ShokoUserList(IReadOnlyList<ShokoUserInfo> Users, int? OwnerId);

/// <summary>
/// Why pairs of Plex accounts and Shoko users cannot be used; <c>null</c> means they can. The texts are shown to the
/// admin and used as report detail, so none of them names an account.
/// </summary>
internal static class UserMappingCheck
{
    /// <summary>The smallest id that can be paired: 1 is the server's owner, who is synced without a pair.</summary>
    public const long MinPlexAccountId = 2;

    /// <summary>
    /// The check against Shoko's users. It runs when the admin saves and again in each run, not in
    /// <see cref="ReconcileRules.Validate"/>, which Shoko also runs when it loads the file.
    /// </summary>
    public static string? ProblemWithShokoUser(UserMapping pair, ShokoUserList users)
    {
        if (users.Users.FirstOrDefault(u => u.Id == pair.ShokoUserId) is not { } user)
            return "The Shoko user no longer exists.";
        if (user.Id == users.OwnerId)
            return "The Shoko user is the one the Plex owner syncs with.";
        return user.IsAnidbUser ? "The Shoko user is Shoko's AniDB user." : null;
    }

    /// <summary>What the pairs show on their own. A file edited by hand can hold null entries, which are ignored.</summary>
    public static string? ProblemWithList(IReadOnlyList<UserMapping> pairs)
    {
        var accounts = new HashSet<long>();
        var shokoUsers = new HashSet<int>();
        foreach (var pair in pairs.Where(p => p is not null))
        {
            if (pair.PlexAccountId < MinPlexAccountId)
                return $"Every paired Plex account id must be at least {MinPlexAccountId} (id 1 is the Plex owner).";
            if (!accounts.Add(pair.PlexAccountId))
                return "A Plex account can be paired only once.";
            if (!shokoUsers.Add(pair.ShokoUserId))
                return "A Shoko user can be paired only once.";
        }

        return null;
    }
}
