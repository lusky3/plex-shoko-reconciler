namespace Shoko.Plugin.PlexReconciler.Plex;

internal static class PlexHeaders
{
    /// <summary>
    /// Whether <paramref name="value"/> holds a line break. Header values are added without validation, so one that
    /// does could add a header of its own to the request.
    /// </summary>
    public static bool HasNewline(string value) => value.Contains('\r') || value.Contains('\n');
}
