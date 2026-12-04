using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>The <c>/pxar/*</c> HTTP surface of SPEC sections 6 and 7: Plex link flow, Plex Pass webhook, Tautulli trigger, health.</summary>
public static class PxarEndpoints
{
    public const string AdminPolicy = "Admin";
    public const int MaxRatingKeyDigits = 20;
    private const int MaxBodyBytes = 64 * 1024;
    private const string LogCategory = "Shoko.Plugin.PlexReconciler.Web";

    public static IEndpointRouteBuilder MapPxarEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var auth = routes.MapGroup("/pxar/auth/plex").RequireAuthorization(AdminPolicy);
        auth.MapPost("/start", StartAsync);
        auth.MapGet("/poll", PollAsync);
        auth.MapGet("/resources", ResourcesAsync);
        auth.MapPost("/unlink", Unlink);

        routes.MapPost("/pxar/webhook/plex", WebhookAsync).AllowAnonymous();
        routes.MapPost("/pxar/trigger", TriggerAsync).AllowAnonymous();
        routes.MapGet("/pxar/healthz", Healthz).AllowAnonymous();
        return routes;
    }

    private static async Task<IResult> StartAsync(
        IReconcileSettings settings, IPlexOAuthClient oauth, HttpContext ctx)
    {
        if (string.IsNullOrWhiteSpace(settings.Current.PlexClientIdentifier))
            settings.Update(c =>
            {
                if (string.IsNullOrWhiteSpace(c.PlexClientIdentifier))
                    c.PlexClientIdentifier = Guid.NewGuid().ToString("D");
            });
        try
        {
            var pin = await oauth.StartPinAsync(settings.Current.PlexClientIdentifier, ctx.RequestAborted);
            return Results.Json(new { pinId = pin.PinId, code = pin.Code, authUrl = pin.AuthUrl });
        }
        catch (PlexException ex)
        {
            return PlexFailure(ctx, ex);
        }
    }

    private static async Task<IResult> PollAsync(
        long? pinId, IReconcileSettings settings, IPlexOAuthClient oauth, HttpContext ctx)
    {
        if (pinId is not { } id)
            return Results.Json(new { error = "pinId is required" }, statusCode: StatusCodes.Status400BadRequest);
        try
        {
            var token = await oauth.PollPinAsync(id, settings.Current.PlexClientIdentifier, ctx.RequestAborted);
            if (token is null)
                return Results.Json(new { linked = false });
            settings.Update(c => c.PlexToken = token);
            return Results.Json(new { linked = true });
        }
        catch (PlexException ex)
        {
            return PlexFailure(ctx, ex);
        }
    }

    private static async Task<IResult> ResourcesAsync(
        IReconcileSettings settings, IPlexOAuthClient oauth, HttpContext ctx)
    {
        var config = settings.Current;
        if (string.IsNullOrEmpty(config.PlexToken))
            return Results.Json(new { error = "not linked to Plex" }, statusCode: StatusCodes.Status409Conflict);
        try
        {
            var servers = await oauth.GetResourcesAsync(config.PlexToken, config.PlexClientIdentifier, ctx.RequestAborted);
            return Results.Json(new
            {
                servers = servers.Select(s => new
                {
                    name = s.Name,
                    connections = s.Connections.Select(c => new { name = s.Name, uri = c.Uri, local = c.Local }),
                }),
            });
        }
        catch (PlexException ex)
        {
            return PlexFailure(ctx, ex);
        }
    }

    private static IResult Unlink(IReconcileSettings settings)
    {
        settings.Update(c => c.PlexToken = "");
        return Results.Json(new { linked = false });
    }

    private static async Task<IResult> WebhookAsync(
        HttpContext ctx, IReconcileSettings settings, ReconcileWorker worker)
    {
        var config = settings.Current;
        if (!string.IsNullOrEmpty(config.WebhookToken) && !TokenGuard.Matches(config.WebhookToken, ctx.Request.Query["token"]))
            return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

        string? payload;
        try
        {
            if (!ctx.Request.HasFormContentType)
                return BadRequest("multipart payload required");
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            payload = form["payload"].ToString();
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException
                                       or BadHttpRequestException)
        {
            return BadRequest("malformed form");
        }
        if (string.IsNullOrWhiteSpace(payload))
            return BadRequest("payload is missing");

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return BadRequest("payload must be an object");
            var ev = root.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (ev != "media.scrobble")
                return Ignored();
            if (!root.TryGetProperty("Metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                return BadRequest("Metadata is missing");
            var ratingKey = ScalarKey(meta, "ratingKey");
            if (ratingKey is null)
                return BadRequest("Metadata.ratingKey is missing");
            if (config.PlexSections.Count > 0)
            {
                var section = ScalarKey(meta, "librarySectionID");
                if (section is null || !int.TryParse(section, out var sectionId) || !config.PlexSections.Contains(sectionId))
                    return Ignored();
            }
            worker.Enqueue(new TriggerRequest([ratingKey], true, "plex_webhook"));
            return Results.Json(new { queued = true }, statusCode: StatusCodes.Status202Accepted);
        }
        catch (JsonException)
        {
            return BadRequest("payload is not valid JSON");
        }
    }

    private static async Task<IResult> TriggerAsync(
        HttpContext ctx, IReconcileSettings settings, ReconcileWorker worker)
    {
        var token = settings.Current.WebhookToken;
        var allowed = (!string.IsNullOrEmpty(token) && TokenGuard.Matches(token, ctx.Request.Query["token"]))
            || await IsApiKeyAuthenticatedAsync(ctx);
        if (!allowed)
            return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

        var keys = new List<string>();
        foreach (var raw in ctx.Request.Query["rating_key"])
            AddKey(keys, raw);
        foreach (var key in await BodyKeysAsync(ctx.Request))
            AddKey(keys, key);

        var scoped = keys.Count > 0;
        worker.Enqueue(new TriggerRequest(scoped ? keys : null, true, "tautulli"));
        return Results.Json(
            new { queued = true, scope = scoped ? "scoped" : "full", ratingKeys = keys },
            statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult Healthz(HttpContext ctx, IReconcileSettings settings, ReconcileWorker worker)
    {
        var clock = ctx.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var report = PxarHealth.Evaluate(worker.Status, settings.Current.PollMinutes, clock.GetUtcNow());
        return Results.Json(
            new
            {
                status = report.Status,
                loop = report.Loop,
                snapshot = report.Snapshot,
                lastRun = report.LastRun is { } l ? new { id = l.Id, finished = l.Finished } : null,
                failedRuns = report.FailedRuns,
                unhealthy = report.Unhealthy,
            },
            statusCode: report.Ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// True when Shoko's own authentication (its <c>apikey</c> header/query scheme) identified the caller. No default
    /// scheme configured means nobody is authenticated.
    /// </summary>
    private static async Task<bool> IsApiKeyAuthenticatedAsync(HttpContext ctx)
    {
        if (ctx.User.Identity?.IsAuthenticated == true)
            return true;
        try
        {
            var result = await ctx.AuthenticateAsync();
            return result.Succeeded && result.Principal?.Identity?.IsAuthenticated == true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Rating keys from a Tautulli JSON body (<c>rating_key</c> string/number, <c>rating_keys</c> array). Empty,
    /// oversized or unparsable bodies yield none (a full run), as in PXAR; invalid entries are dropped.
    /// </summary>
    private static async Task<IReadOnlyList<string>> BodyKeysAsync(HttpRequest request)
    {
        if (request.ContentLength is null or 0 or > MaxBodyBytes)
            return [];
        try
        {
            using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [];
            var keys = new List<string>();
            if (doc.RootElement.TryGetProperty("rating_key", out var one))
                AddKey(keys, ScalarText(one));
            if (doc.RootElement.TryGetProperty("rating_keys", out var many) && many.ValueKind == JsonValueKind.Array)
                foreach (var item in many.EnumerateArray())
                    AddKey(keys, ScalarText(item));
            return keys;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? ScalarText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number when e.TryGetInt64(out var n) && n >= 0 => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    private static string? ScalarKey(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) ? Normalize(ScalarText(v)) : null;

    /// <summary>A plain decimal id of at most <see cref="MaxRatingKeyDigits"/> digits, else <c>null</c>.</summary>
    internal static string? Normalize(string? value)
    {
        value = value?.Trim();
        return value is { Length: > 0 and <= MaxRatingKeyDigits } && value.All(char.IsAsciiDigit) ? value : null;
    }

    private static void AddKey(List<string> keys, string? raw)
    {
        if (Normalize(raw) is { } key && !keys.Contains(key))
            keys.Add(key);
    }

    private static IResult BadRequest(string message) =>
        Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Ignored() =>
        Results.Json(new { queued = false, ignored = true }, statusCode: StatusCodes.Status202Accepted);

    private static IResult PlexFailure(HttpContext ctx, PlexException ex)
    {
        ctx.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LogCategory)
            .LogWarning("plex.tv request failed: {Message}", ex.Message);
        return Results.Json(new { error = "plex.tv request failed" }, statusCode: StatusCodes.Status502BadGateway);
    }
}
