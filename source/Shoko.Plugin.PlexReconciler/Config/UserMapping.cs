using System.ComponentModel.DataAnnotations;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Config;

/// <summary>A stored pair of a Plex account and a Shoko user (<see cref="ReconcileRules.UserMappings"/>).</summary>
/// <param name="PlexAccountId">The server's Plex account id (at least 2; 1 is the owner).</param>
/// <param name="PlexAccountName">Display only: the Plex account name (untrusted text, personal data, never logged).</param>
/// <param name="ShokoUserId">The Shoko user this account's plays are saved for.</param>
public sealed record UserMapping([property: Key] long PlexAccountId, string PlexAccountName, int ShokoUserId)
{
    /// <summary>The user this pair syncs. A file edited by hand can leave the name out.</summary>
    public SyncUser ToUser() => new(PlexAccountId, PlexAccountName ?? "", ShokoUserId);
}
