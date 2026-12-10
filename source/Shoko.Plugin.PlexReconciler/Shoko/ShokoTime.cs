namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>Shoko hands out <see cref="DateTime"/>s; the reconciler works in UTC <see cref="DateTimeOffset"/>s.</summary>
internal static class ShokoTime
{
    /// <summary>
    /// A Shoko timestamp that is UTC by contract (a file's import date, a MyList date) as UTC. One without a kind is
    /// already UTC; a local one is converted.
    /// </summary>
    public static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());

    /// <summary>
    /// A file's last-played date as UTC. Shoko 6.0.1 hands it out as UTC. Shoko 6.0.0 hands out the database value,
    /// which is the server's local time and has no kind once it has been read back, so a value without a kind is
    /// local time here. The plugin runs inside the server, so its zone is the server's.
    /// </summary>
    public static DateTimeOffset FromServerLocal(DateTime value) => FromServerLocal(value, TimeZoneInfo.Local);

    /// <param name="value">The date Shoko handed out.</param>
    /// <param name="serverZone">The zone a value without a kind is in.</param>
    internal static DateTimeOffset FromServerLocal(DateTime value, TimeZoneInfo serverZone)
    {
        if (value.Kind != DateTimeKind.Unspecified)
            return new DateTimeOffset(value.ToUniversalTime());
        // A wall-clock time the zone skipped when its clocks went forward cannot be converted, and a throw here
        // would fail the same write on every run. Such a value can only come from a server whose zone was changed
        // after it was stored, so read it with the zone's standard offset.
        return serverZone.IsInvalidTime(value)
            ? new DateTimeOffset(DateTime.SpecifyKind(value - serverZone.BaseUtcOffset, DateTimeKind.Utc))
            : new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(value, serverZone));
    }
}
