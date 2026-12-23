using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Config;

/// <summary>A stored pair of a Plex account and a Shoko user (<see cref="ReconcileRules.UserMappings"/>).</summary>
/// <param name="PlexAccountId">The server's Plex account id (at least 2; 1 is the owner).</param>
/// <param name="PlexAccountName">Display only: the Plex account name (untrusted text, personal data, never logged).</param>
/// <param name="ShokoUserId">The Shoko user this account's plays are saved for.</param>
public sealed record UserMapping([property: Key] long PlexAccountId, string PlexAccountName, int ShokoUserId)
{
    /// <summary>The ids only: a record that ends up in a log must not name the person.</summary>
    public override string ToString() => $"UserMapping {{ PlexAccountId = {PlexAccountId}, ShokoUserId = {ShokoUserId} }}";

    /// <summary>The user this pair syncs. A file edited by hand can leave the name out.</summary>
    public SyncUser ToUser() => new(PlexAccountId, PlexAccountName ?? "", ShokoUserId);

    /// <summary>
    /// The users the pairs sync, in the same order, each under the name that reports and pages show. That is the account
    /// name, and with it the account id when another account of the list has the same name or when it reads like the
    /// owner's: <c>sam (id 20)</c>. An account without a name is called by its id alone.
    /// </summary>
    public static IReadOnlyList<SyncUser> ToUsers(IReadOnlyCollection<UserMapping> pairs)
    {
        // A page shows no space around a name, so names that differ in nothing else look the same.
        var shared = pairs.GroupBy(pair => pair.PlexAccountName?.Trim() ?? "", StringComparer.Ordinal)
            .Where(same => same.DistinctBy(pair => pair.PlexAccountId).Count() > 1)
            .Select(same => same.Key)
            .ToHashSet(StringComparer.Ordinal);
        return [.. pairs.Select(pair => pair.ToUser()).Select(user => user with { Name = Shown(user) })];

        string Shown(SyncUser user)
        {
            var name = user.Name.Trim();
            var plain = name.Length == 0 || !shared.Contains(name) && !name.Equals(SyncUser.OwnerName, StringComparison.OrdinalIgnoreCase);
            return plain
                ? SyncUser.Label(user.PlexAccountId, user.Name)
                : $"{name} (id {user.PlexAccountId.ToString(CultureInfo.InvariantCulture)})";
        }
    }
}
