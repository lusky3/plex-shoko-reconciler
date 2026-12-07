namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>Shoko hands out <see cref="DateTime"/>s; the reconciler works in UTC <see cref="DateTimeOffset"/>s.</summary>
internal static class ShokoTime
{
    /// <summary>A Shoko timestamp as UTC. One without a kind is already UTC; a local one is converted.</summary>
    public static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());
}
