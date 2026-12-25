using System.Globalization;
using System.Text.Json;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Plex;

/// <summary>The requests of <see cref="IPlexPositions"/>.</summary>
public sealed partial class PlexClient : IPlexPositions
{
    private const string SessionsPath = "/status/sessions";
    private const string PrefsPath = "/:/prefs";
    private const string TimelinePath = "/:/timeline";
    private const string PlayedThresholdSetting = "LibraryVideoPlayedThreshold";

    public async Task<PlexItem?> GetItemAsync(string ratingKey, CancellationToken ct = default)
    {
        RequireRatingKey(ratingKey);
        var path = $"/library/metadata/{ratingKey}";
        JsonDocument doc;
        try
        {
            doc = await SendAsync(HttpMethod.Get, path, "includeMarkers=1", extraHeaders: null, _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
        }
        catch (PlexException ex) when (ex.StatusCode == 404)
        {
            return null;
        }

        using (doc)
        {
            var (items, _) = ParsePage(path, doc);
            try
            {
                var found = items.Find(item => KeyOf(item) == ratingKey);
                if (found.ValueKind == JsonValueKind.Undefined)
                    return null;
                // Plex names the section on the item, on the container around it, or on both.
                if (!found.TryGetProperty("librarySectionID", out var section)
                    && !GetMediaContainer(doc.RootElement).TryGetProperty("librarySectionID", out section))
                {
                    throw new InvalidDataException("Missing librarySectionID");
                }

                var parse = OptionalText(found, "type") == "movie" ? ParseFilm : (Func<JsonElement, int, PlexItem>)ParseEpisode;
                return parse(found, ParseInt32(section)) with { FirstCreditsMs = ParseFirstCredits(found) };
            }
            catch (Exception ex) when (IsMalformedBody(ex))
            {
                throw BadBody(path, ex);
            }
        }
    }

    public async Task<bool> HasPlayOfAsync(string ratingKey, long accountId, CancellationToken ct = default)
    {
        RequireRatingKey(ratingKey);
        var query = $"accountID={accountId.ToString(CultureInfo.InvariantCulture)}&metadataItemID={ratingKey}";
        using var doc = await SendAsync(HttpMethod.Get, HistoryPath, query, PagingHeaders(0, 1), _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
        var plays = ParsePage(HistoryPath, doc).Items;
        try
        {
            // Any other row means the server did not apply the filter, so the answer says nothing about this item.
            if (!plays.TrueForAll(play => AccountOf(play) == accountId && KeyOf(play) == ratingKey))
                throw new PlexException($"Plex GET {HistoryPath} returned a play of another item or account");
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(HistoryPath, ex);
        }

        return plays.Count > 0;
    }

    public async Task<bool> IsPlayingAsync(string ratingKey, CancellationToken ct = default)
    {
        RequireRatingKey(ratingKey);
        using var doc = await SendAsync(HttpMethod.Get, SessionsPath, query: null, extraHeaders: null, _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
        var sessions = ParsePage(SessionsPath, doc).Items;
        try
        {
            return sessions.Exists(session => KeyOf(session) == ratingKey);
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(SessionsPath, ex);
        }
    }

    public async Task<int?> GetPlayedThresholdAsync(CancellationToken ct = default)
    {
        using var doc = await SendAsync(HttpMethod.Get, PrefsPath, query: null, extraHeaders: null, _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
        try
        {
            if (!GetMediaContainer(doc.RootElement).TryGetProperty("Setting", out var settings))
                return null;
            if (settings.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Setting is not an array");

            foreach (var setting in settings.EnumerateArray())
            {
                if (setting.ValueKind == JsonValueKind.Object && OptionalText(setting, "id") == PlayedThresholdSetting)
                    return OptionalIndex(setting, "value") is { } percent and >= 1 and <= 100 ? percent : null;
            }

            return null;
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(PrefsPath, ex);
        }
    }

    public async Task SavePositionAsync(string ratingKey, long positionMs, long durationMs, CancellationToken ct = default)
    {
        RequireRatingKey(ratingKey);
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"ratingKey={ratingKey}&key={Uri.EscapeDataString($"/library/metadata/{ratingKey}")}&identifier=com.plexapp.plugins.library&state=stopped&time={positionMs}&duration={durationMs}");
        await SendAsync(HttpMethod.Post, TimelinePath, query, extraHeaders: null, _writeTimeout, IgnoreBodyAsync, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Where the first credits marker starts; <c>null</c> without one. Nothing in the markers fails the item: when one
    /// can't be read and may be of the credits, the start is not known and 0 stands for it.
    /// </summary>
    private static long? ParseFirstCredits(JsonElement item)
    {
        if (!item.TryGetProperty("Marker", out var markers) || markers.ValueKind == JsonValueKind.Null)
            return null;
        try
        {
            long? first = null;
            foreach (var marker in markers.EnumerateArray())
            {
                var type = marker.GetProperty("type").GetString() ?? throw new InvalidDataException("Marker without a type");
                if (type == "credits")
                    first = Math.Min(first ?? long.MaxValue, Math.Max(0, ParseInt64(marker.GetProperty("startTimeOffset"))));
            }

            return first;
        }
        catch (Exception ex) when (ex is KeyNotFoundException || IsMalformedBody(ex))
        {
            return 0;
        }
    }

    /// <summary>The key becomes part of the request, so nothing but digits may reach it.</summary>
    private static void RequireRatingKey(string ratingKey)
    {
        if (!IsRatingKey(ratingKey))
            throw new ArgumentException("A rating key must be 1 to 20 digits.", nameof(ratingKey));
    }

    /// <summary>The item an entry names; <c>null</c> when it names none.</summary>
    private static string? KeyOf(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Metadata entry is not an object");
        return entry.TryGetProperty("ratingKey", out var key) && key.ValueKind != JsonValueKind.Null ? ParseScalarString(key) : null;
    }
}
