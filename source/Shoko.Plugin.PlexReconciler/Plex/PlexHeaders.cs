namespace Shoko.Plugin.PlexReconciler.Plex;

internal static class PlexHeaders
{
    /// <summary>
    /// Whether every character of <paramref name="value"/> is printable ASCII (0x21 to 0x7E). Header values are added
    /// without validation, so a line break could add a header of its own to the request, and a space, a control
    /// character or a character outside ASCII is nothing a Plex token or client identifier holds.
    /// </summary>
    public static bool IsPrintableAscii(string value)
    {
        foreach (var c in value)
        {
            if (c is < '!' or > '~')
                return false;
        }
        return true;
    }
}
