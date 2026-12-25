using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The JSON <c>/pxar/*</c> HTTP surface of SPEC sections 6 and 7: Plex link flow, Plex Pass webhook, Tautulli trigger,
/// read-only run API and health. Every error response is <c>{ error, code }</c>: <c>error</c> is text for people,
/// <c>code</c> is stable for scripts.
/// </summary>
public static class PxarEndpoints
{
    public const string AdminPolicy = "Admin";
    public const int MaxRatingKeyDigits = 20;

    /// <summary>Seconds a caller should wait after a 429 before sending the request again.</summary>
    public const int QueueFullRetrySeconds = 60;

    private const int MaxBodyBytes = 1024 * 1024;
    private const long MaxWebhookBytes = 2 * 1024 * 1024;
    private const int MaxWebhookPayloadChars = 256 * 1024;
    private const string LogCategory = "Shoko.Plugin.PlexReconciler.Web";

    /// <summary>The report columns as JSON field names (<c>rating_key</c> becomes <c>ratingKey</c>).</summary>
    private static readonly string[] RowFields = [.. ReportWriter.Columns.Select(CamelCase)];

    public static IEndpointRouteBuilder MapPxarEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        // The admin's browser session authorizes these, so another site must not be able to drive them. The GETs
        // only read, and are covered as well so another site cannot probe them.
        var auth = routes.MapGroup("/pxar/auth/plex")
            .RequireAuthorization(PxarAdminSession.PolicyName)
            .AddEndpointFilter(NoStoreAsync)
            .RequireSameOrigin(CrossOrigin);
        auth.MapPost("/start", StartAsync);
        auth.MapPost("/poll", PollAsync);
        auth.MapGet("/poll", PollState);
        auth.MapGet("/resources", ResourcesAsync);
        auth.MapPost("/unlink", UnlinkAsync);

        var api = routes.MapGroup("/pxar/api").RequireAuthorization(PxarAdminSession.PolicyName).AddEndpointFilter(NoStoreAsync);
        api.MapGet("/runs", ApiRuns);
        api.MapGet("/runs/{runId}", ApiRun);

        routes.MapPost("/pxar/webhook/plex", WebhookAsync).AllowAnonymous();
        routes.MapPost("/pxar/trigger", TriggerAsync).AllowAnonymous();
        routes.MapGet("/pxar/healthz", Healthz).AllowAnonymous();
        return routes;
    }

    private static ValueTask<object?> NoStoreAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        ctx.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(ctx);
    }

    // ---- Plex link flow ------------------------------------------------------------------------------------

    private static async Task<IResult> StartAsync(
        [FromServices] PlexLinkService link, [FromServices] ILoggerFactory loggers, CancellationToken ct)
    {
        try
        {
            var pin = await link.StartAsync(ct);
            return Results.Json(new { pinId = pin.PinId, code = pin.Code, authUrl = pin.AuthUrl });
        }
        catch (PlexException ex)
        {
            return PlexFailure(loggers, ex);
        }
    }

    /// <summary>Asks plex.tv about the pending PIN and stores its token once approved. A POST: it changes state.</summary>
    private static async Task<IResult> PollAsync(
        long? pinId, [FromServices] PlexLinkService link, [FromServices] ILoggerFactory loggers, CancellationToken ct)
    {
        if (pinId is not { } id || id <= 0)
            return BadRequest("pin_id_required", "pinId is required");
        try
        {
            return LinkStateJson(await link.CompleteAsync(id, ct));
        }
        catch (PlexException ex)
        {
            return PlexFailure(loggers, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Past plex.tv, completing a link only saves the token. The PIN stays pending, so the poll can be repeated.
            return SettingsNotSaved(loggers, ex);
        }
    }

    /// <summary>
    /// The GET form of the poll: what the server already knows about the PIN. It does not ask plex.tv and stores
    /// nothing, so an approved PIN reads as not linked until the POST completes it.
    /// </summary>
    private static IResult PollState(long? pinId, [FromServices] PlexLinkService link) =>
        pinId is not { } id || id <= 0
            ? BadRequest("pin_id_required", "pinId is required")
            : LinkStateJson(link.Peek(id));

    private static IResult LinkStateJson(PlexLinkState state) => state switch
    {
        PlexLinkState.Linked => Results.Json(new { linked = true }),
        PlexLinkState.Pending => Results.Json(new { linked = false }),
        PlexLinkState.Expired => Results.Json(
            new { linked = false, expired = true, code = "pin_expired", error = "the link request expired; start the link again" },
            statusCode: StatusCodes.Status410Gone),
        _ => Error(StatusCodes.Status409Conflict, "unknown_pin", "pinId is not the pending link request; start the link again"),
    };

    private static async Task<IResult> ResourcesAsync(
        IReconcileSettings settings, IPlexOAuthClient oauth, [FromServices] ILoggerFactory loggers, CancellationToken ct)
    {
        var config = settings.Current;
        if (string.IsNullOrEmpty(config.PlexToken))
            return Error(StatusCodes.Status409Conflict, "not_linked", "not linked to Plex");
        try
        {
            var servers = await oauth.GetResourcesAsync(config.PlexToken, config.PlexClientIdentifier, ct);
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
            return PlexFailure(loggers, ex);
        }
    }

    /// <summary>
    /// Removes the link. <c>signedOut</c> is true when the removed token was also signed out at plex.tv; when it is
    /// false, either no token was stored or plex.tv could not be asked and the device has to be removed by hand.
    /// </summary>
    private static async Task<IResult> UnlinkAsync([FromServices] PlexLinkService link, [FromServices] ILoggerFactory loggers)
    {
        PlexSignOut signOut;
        try
        {
            signOut = await link.UnlinkAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SettingsNotSaved(loggers, ex);
        }
        return Results.Json(new { linked = false, signedOut = signOut == PlexSignOut.SignedOut });
    }

    // ---- Plex Pass webhook ---------------------------------------------------------------------------------

    private static async Task<IResult> WebhookAsync(
        HttpContext ctx,
        IReconcileSettings settings,
        ReconcileWorker worker,
        [FromServices] PositionLoop positions,
        [FromServices] ILoggerFactory loggers)
    {
        if (Load(() => settings.Current, loggers) is not { } config)
            return SettingsUnavailable();
        // No token configured means the webhook is switched off, not open.
        if (!TokenGuard.Matches(config.WebhookToken, ctx.Request))
            return Unauthorized();

        var (payload, error) = await ReadWebhookPayloadAsync(ctx);
        if (error is not null)
            return error;
        if (Load(() => settings.Rules, loggers) is not { } rules)
            return SettingsUnavailable();
        switch (ParseWebhookPayload(payload!, config.SyncResumePositions))
        {
            case WebhookEvent.Invalid invalid:
                return BadRequest(invalid.Code, invalid.Message);
            case WebhookEvent.Scrobble when rules.PlexSections is not { Count: > 0 }:
                // The worker would skip the run as not configured, so answering "queued" would be untrue.
                return Ignored("not_configured");
            case WebhookEvent.Scrobble scrobble when !InConfiguredSections(rules, scrobble.Section):
                return Ignored("other_library");
            case WebhookEvent.Scrobble scrobble:
                var outcome = worker.TryEnqueue(new TriggerRequest(
                    [scrobble.RatingKey], true, RunSources.PlexWebhook, MappedAccount(rules, scrobble.AccountId)));
                return outcome == EnqueueOutcome.Rejected
                    ? QueueFull(ctx)
                    : Results.Json(
                        new { queued = outcome == EnqueueOutcome.Queued, coalesced = outcome == EnqueueOutcome.Coalesced },
                        statusCode: StatusCodes.Status202Accepted);
            case WebhookEvent.Position when ReconcileWorker.MissingSettings(config, rules).Count > 0:
                return Ignored("not_configured");
            case WebhookEvent.Position position when !InConfiguredSections(rules, position.Section):
                return Ignored("other_library");
            case WebhookEvent.Position position:
                var user = PairOf(rules, position.AccountId)?.ToUser();
                // The owner's position is read from Plex later. A paired user's is known only here.
                if (user is not null && position.ViewOffsetMs is null)
                    return Ignored("no_position");
                return positions.Enqueue(position.RatingKey, config.PlexUrl, user, user is null ? null : position.ViewOffsetMs)
                    ? Results.Json(new { queued = true }, statusCode: StatusCodes.Status202Accepted)
                    : QueueFull(ctx);
            default:
                return Ignored("not_a_scrobble");
        }
    }

    /// <summary>202 for an event that was understood and queues nothing. Plex does not read the answer; people do.</summary>
    private static IResult Ignored(string reason) =>
        Results.Json(new { queued = false, ignored = true, reason }, statusCode: StatusCodes.Status202Accepted);

    /// <summary>The multipart <c>payload</c> field of a Plex webhook, or the error response for a body that has none.</summary>
    private static async Task<(string? Payload, IResult? Error)> ReadWebhookPayloadAsync(HttpContext ctx)
    {
        var request = ctx.Request;
        if (!IsMultipart(request.ContentType))
            return (null, BadRequest("multipart_required", "multipart payload required"));
        if (request.ContentLength > MaxWebhookBytes)
            return (null, TooLarge());
        LimitBody(ctx, MaxWebhookBytes);
        // The wrapper is what bounds the body; the form limits below only stop the parser from applying smaller ones
        // of its own, whose failures cannot be told apart from a malformed form.
        request.Body = new LimitedReadStream(request.Body, MaxWebhookBytes);
        string payload;
        try
        {
            ctx.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions
            {
                MultipartBodyLengthLimit = long.MaxValue,
                ValueLengthLimit = int.MaxValue,
                MultipartHeadersLengthLimit = 16 * 1024,
                MultipartBoundaryLengthLimit = 128,
            }));
            var form = await request.ReadFormAsync(ctx.RequestAborted);
            payload = form["payload"].ToString();
        }
        catch (BodyTooLargeException)
        {
            return (null, TooLarge());
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, TooLarge());
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException
                                       or BadHttpRequestException)
        {
            return (null, BadRequest("malformed_form", "malformed form"));
        }
        if (payload.Length > MaxWebhookPayloadChars)
            return (null, TooLarge());
        return string.IsNullOrWhiteSpace(payload)
            ? (null, BadRequest("payload_missing", "payload is missing"))
            : (payload, null);
    }

    /// <summary>What a webhook payload asks for.</summary>
    internal abstract record WebhookEvent
    {
        /// <summary>Not a payload Plex sends.</summary>
        internal sealed record Invalid(string Code, string Message) : WebhookEvent;

        /// <summary>Any other Plex event, also a pause or stop while positions are not synced: accepted and ignored.</summary>
        internal sealed record Other : WebhookEvent;

        /// <param name="Section">The library section id as a plain decimal id; <c>null</c> when absent or not one.</param>
        /// <param name="AccountId">The payload's <c>Account.id</c>; <c>null</c> when absent or not a plain decimal id.</param>
        internal sealed record Scrobble(string RatingKey, string? Section, long? AccountId) : WebhookEvent;

        /// <summary><c>media.pause</c> or <c>media.stop</c>.</summary>
        /// <param name="Section">As for a scrobble.</param>
        /// <param name="AccountId">As for a scrobble.</param>
        /// <param name="ViewOffsetMs">Where it was paused or stopped; <c>null</c> when absent or not a position.</param>
        internal sealed record Position(string RatingKey, string? Section, long? AccountId, long? ViewOffsetMs) : WebhookEvent;
    }

    /// <param name="syncPositions">Whether a pause or stop is of interest.</param>
    internal static WebhookEvent ParseWebhookPayload(string payload, bool syncPositions)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new WebhookEvent.Invalid("payload_invalid", "payload must be an object");
            var ev = root.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var stopped = syncPositions && ev is "media.pause" or "media.stop";
            if (ev != "media.scrobble" && !stopped)
                return new WebhookEvent.Other();
            if (!root.TryGetProperty("Metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                return new WebhookEvent.Invalid("metadata_missing", "Metadata is missing");
            if (ScalarKey(meta, "ratingKey") is not { } ratingKey)
                return new WebhookEvent.Invalid("rating_key_missing", "Metadata.ratingKey is missing");
            var section = ScalarKey(meta, "librarySectionID");
            return stopped
                ? new WebhookEvent.Position(ratingKey, section, WebhookAccountId(root), WebhookViewOffset(meta))
                : new WebhookEvent.Scrobble(ratingKey, section, WebhookAccountId(root));
        }
        catch (Exception ex) when (IsBadJson(ex))
        {
            return new WebhookEvent.Invalid("payload_invalid", "payload is not valid JSON");
        }
    }

    /// <summary>Never an error: a scrobble counts whatever its <c>Account</c> looks like.</summary>
    private static long? WebhookAccountId(JsonElement root)
    {
        try
        {
            return root.TryGetProperty("Account", out var account) && account.ValueKind == JsonValueKind.Object
                && account.TryGetProperty("id", out var id)
                    ? PlainNumber(ScalarText(id))
                    : null;
        }
        catch (InvalidOperationException) // text that is not valid; see IsBadJson
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>viewOffset</c>; <c>null</c> when it is missing, not a plain number of milliseconds or longer than any video,
    /// the limit <see cref="PlexClient"/> has too.
    /// </summary>
    private static long? WebhookViewOffset(JsonElement meta)
    {
        try
        {
            return meta.TryGetProperty("viewOffset", out var offset) && PlainNumber(ScalarText(offset)) is { } ms and <= int.MaxValue
                ? ms
                : null;
        }
        catch (InvalidOperationException) // text that is not valid; see IsBadJson
        {
            return null;
        }
    }

    /// <summary>Only an event that names one of the selected libraries counts.</summary>
    private static bool InConfiguredSections(ReconcileRules rules, string? section) =>
        section is not null
        && int.TryParse(section, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        && rules.PlexSections.Contains(id);

    // ---- trigger -------------------------------------------------------------------------------------------

    private static async Task<IResult> TriggerAsync(
        HttpContext ctx,
        IReconcileSettings settings,
        ReconcileWorker worker,
        [FromServices] ILoggerFactory loggers,
        [FromServices] IAuthorizationService? authorization = null)
    {
        if (Load(() => settings.Current, loggers) is not { } config)
            return SettingsUnavailable();
        string source;
        if (TokenGuard.Matches(config.WebhookToken, ctx.Request))
            source = RunSources.TriggerToken;
        else
        {
            switch (await AdminApiKeyAsync(ctx, authorization))
            {
                case ApiKeyCaller.Admin:
                    // Shoko's credential may be one a browser sends by itself, so this branch needs the same
                    // check as the admin pages. The token branch does not: the secret is the authorisation.
                    if (!SameOrigin.IsSameOrigin(ctx.Request))
                        return CrossOrigin();
                    source = RunSources.TriggerApiKey;
                    break;
                case ApiKeyCaller.NotAdmin:
                    return Error(StatusCodes.Status403Forbidden, "forbidden", "an admin API key is required");
                default:
                    return Unauthorized();
            }
        }

        var applyValues = ctx.Request.Query["apply"];
        var apply = true;
        if (applyValues.Count > 1 || (applyValues.Count == 1 && !bool.TryParse(applyValues[0], out apply)))
            return BadRequest("invalid_apply", "apply must be true or false");

        var collected = new RatingKeys();
        foreach (var raw in ctx.Request.Query["rating_key"])
        {
            if (collected.Add(raw) is { } keyError)
                return keyError;
        }
        var named = new NamedAccount();
        foreach (var raw in ctx.Request.Query["account_id"])
        {
            if (named.Add(raw) is { } accountError)
                return accountError;
        }
        if (await AddBodyAsync(ctx.Request, collected, named) is { } bodyError)
            return bodyError;

        var keys = collected.InOrder;
        var scoped = keys.Count > 0;
        long? account = null;
        // A full run is about no account in particular, and a request that names none needs no rules.
        if (scoped && named.Id is not null)
        {
            if (Load(() => settings.Rules, loggers) is not { } rules)
                return SettingsUnavailable();
            account = MappedAccount(rules, named.Id);
        }
        var outcome = worker.TryEnqueue(new TriggerRequest(scoped ? keys : null, apply, source, account));
        if (outcome == EnqueueOutcome.Rejected)
            return QueueFull(ctx);
        return Results.Json(
            new
            {
                queued = outcome == EnqueueOutcome.Queued,
                coalesced = outcome == EnqueueOutcome.Coalesced,
                scope = scoped ? "scoped" : "full",
                apply,
                ratingKeys = keys,
            },
            statusCode: StatusCodes.Status202Accepted);
    }

    internal enum ApiKeyCaller
    {
        Anonymous,
        NotAdmin,
        Admin,
    }

    /// <summary>
    /// Who Shoko's own authentication (its <c>apikey</c> header/query scheme) says the caller is. The trigger starts
    /// apply runs, so it asks for the same <see cref="AdminPolicy"/> as the admin pages. No default scheme, or no such
    /// policy, means nobody qualifies.
    /// </summary>
    internal static async Task<ApiKeyCaller> AdminApiKeyAsync(HttpContext ctx, IAuthorizationService? authorization)
    {
        ClaimsPrincipal? user = ctx.User;
        try
        {
            if (user.Identity?.IsAuthenticated != true)
            {
                var result = await ctx.AuthenticateAsync();
                user = result.Succeeded ? result.Principal : null;
            }
            if (user?.Identity?.IsAuthenticated != true)
                return ApiKeyCaller.Anonymous;
            return authorization is not null && (await authorization.AuthorizeAsync(user, AdminPolicy)).Succeeded
                ? ApiKeyCaller.Admin
                : ApiKeyCaller.NotAdmin;
        }
        catch (InvalidOperationException)
        {
            return user?.Identity?.IsAuthenticated == true ? ApiKeyCaller.NotAdmin : ApiKeyCaller.Anonymous;
        }
    }

    /// <summary>
    /// The distinct rating keys of one trigger request in first-seen order. Reading stops at the first key past
    /// <see cref="ReconcileWorker.MaxRatingKeysPerRequest"/>, so a body of many keys costs no more than the limit.
    /// </summary>
    private sealed class RatingKeys
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        public List<string> InOrder { get; } = [];

        /// <summary>
        /// Adds a key once and returns <c>null</c>, or returns the error response. A missing or blank value adds
        /// nothing and is fine (Tautulli sends an empty <c>rating_key</c> for events without an item).
        /// </summary>
        public IResult? Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            if (Normalize(raw) is not { } key)
                return InvalidRatingKey();
            if (!_seen.Add(key))
                return null;
            if (InOrder.Count >= ReconcileWorker.MaxRatingKeysPerRequest)
                return BadRequest(
                    "too_many_rating_keys",
                    $"at most {ReconcileWorker.MaxRatingKeysPerRequest} rating keys per request");
            InOrder.Add(key);
            return null;
        }

        public IResult? Add(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => Add(value.GetString()),
            _ => ScalarText(value) is { } text ? Add(text) : InvalidRatingKey(),
        };
    }

    /// <summary>The one Plex account a trigger request names in <c>account_id</c>, if it names one.</summary>
    private sealed class NamedAccount
    {
        public long? Id { get; private set; }

        /// <summary>
        /// Takes a value and returns <c>null</c>, or returns the error response. A missing or blank value names nobody
        /// (Tautulli sends empty values). Anything but one plain decimal id is refused.
        /// </summary>
        public IResult? Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            if (PlainNumber(raw) is not { } id || (Id is { } other && other != id))
                return InvalidAccountId();
            Id = id;
            return null;
        }

        public IResult? Add(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            _ => AccountText(value) is { } text ? Add(text) : InvalidAccountId(),
        };
    }

    /// <summary>
    /// Adds the rating keys of a Tautulli JSON body (<c>rating_key</c> string/number, <c>rating_keys</c> array) to
    /// <paramref name="keys"/>, and its <c>account_id</c> (string/number) to <paramref name="account"/>, and returns
    /// <c>null</c>, or returns the error response. The body is read as a stream
    /// bounded to <see cref="MaxBodyBytes"/> (413 beyond that). No body means no keys. A body that is not a JSON
    /// object, or that names a key that is not a plain decimal id, is a 400: guessing "full run" from a broken
    /// request would start an unrequested apply run.
    /// </summary>
    private static async Task<IResult?> AddBodyAsync(HttpRequest request, RatingKeys keys, NamedAccount account)
    {
        if (request.ContentLength > MaxBodyBytes)
            return TooLarge();
        LimitBody(request.HttpContext, MaxBodyBytes);
        byte[] body;
        try
        {
            using var buffer = new MemoryStream();
            await new LimitedReadStream(request.Body, MaxBodyBytes).CopyToAsync(buffer, request.HttpContext.RequestAborted);
            body = buffer.ToArray();
        }
        catch (BodyTooLargeException)
        {
            return TooLarge();
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge();
        }
        catch (Exception ex) when (ex is IOException or BadHttpRequestException)
        {
            return BadRequest("unreadable_body", "could not read request body");
        }
        if (body.Length == 0)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return BadRequest("invalid_body", "body must be a JSON object");
            if (doc.RootElement.TryGetProperty("rating_key", out var one) && keys.Add(one) is { } oneError)
                return oneError;
            if (doc.RootElement.TryGetProperty("rating_keys", out var many) && many.ValueKind != JsonValueKind.Null)
            {
                if (many.ValueKind != JsonValueKind.Array)
                    return InvalidRatingKey();
                foreach (var item in many.EnumerateArray())
                {
                    if (keys.Add(item) is { } itemError)
                        return itemError;
                }
            }
            if (doc.RootElement.TryGetProperty("account_id", out var named) && account.Add(named) is { } accountError)
                return accountError;
            return null;
        }
        catch (Exception ex) when (IsBadJson(ex))
        {
            return BadRequest("invalid_json", "body is not valid JSON");
        }
    }

    // ---- read-only run API ---------------------------------------------------------------------------------

    private static IResult ApiRuns([FromServices] ReportReader reports) =>
        Results.Json(new { runs = reports.Runs().Select(RunJson) });

    private static IResult ApiRun(string runId, [FromServices] ReportReader reports)
    {
        if (reports.Summary(runId) is not { } run || reports.Rows(runId) is not { } rows)
            return Error(StatusCodes.Status404NotFound, "run_not_found", "run not found");
        return Results.Json(new { run = RunJson(run), rows = rows.Select(RowJson) });
    }

    private static object RunJson(RunSummary run) => new
    {
        runId = run.RunId,
        mode = run.Meta.Mode,
        full = run.Meta.Full,
        snapshot = run.Meta.Snapshot,
        source = run.Meta.Source,
        rules = run.Meta.Rules is { } rules ? rules.ToArray() : null,
        fileId = run.Meta.FileId,
        rows = run.Rows,
        counts = run.Counts,
    };

    private static Dictionary<string, string> RowJson(ReportRow row)
    {
        var json = new Dictionary<string, string>(RowFields.Length, StringComparer.Ordinal);
        for (var i = 0; i < RowFields.Length; i++)
            json[RowFields[i]] = row.Value(i);
        return json;
    }

    private static string CamelCase(string snakeCase)
    {
        var parts = snakeCase.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Select((p, i) => i == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    // ---- health --------------------------------------------------------------------------------------------

    private static IResult Healthz(ReconcileWorker worker, [FromServices] TimeProvider? clock = null)
    {
        // The interval the loop runs with, not the setting: a change to the setting only applies after a restart.
        var status = worker.Status;
        var report = PxarHealth.Evaluate(status, status.EffectivePollMinutes ?? 0, (clock ?? TimeProvider.System).GetUtcNow());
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

    // ---- shared --------------------------------------------------------------------------------------------

    private static bool IsMultipart(string? contentType) =>
        contentType is not null && contentType.TrimStart().StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lowers the server's own request body ceiling for this request where the server allows it.</summary>
    private static void LimitBody(HttpContext ctx, long max)
    {
        var feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
            feature.MaxRequestBodySize = max;
    }

    /// <summary>
    /// What reading a caller's JSON throws when it is not usable: it does not parse, or a string or property name in
    /// it is not valid text (an unpaired surrogate). The second is only found when that text is read, and looking up
    /// one property can read the names of others.
    /// </summary>
    private static bool IsBadJson(Exception ex) => ex is JsonException or InvalidOperationException;

    private static string? ScalarText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number when e.TryGetInt64(out var n) && n >= 0 => n.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>
    /// <see cref="ScalarText"/> for an account id. A JSON string that is not valid text (an unpaired surrogate) is
    /// <c>null</c> instead of a throw.
    /// </summary>
    private static string? AccountText(JsonElement e)
    {
        try
        {
            return ScalarText(e);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A number written in plain decimal digits, such as a Plex account id, else <c>null</c>.</summary>
    private static long? PlainNumber(string? value) =>
        long.TryParse(Normalize(value), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>
    /// <paramref name="id"/> when a pair names it, else <c>null</c>, which is the owner. Only a paired id may reach
    /// <see cref="TriggerRequest.PlexAccountId"/>: the worker keeps a schedule for every account it is asked about.
    /// </summary>
    private static long? MappedAccount(ReconcileRules rules, long? id) => PairOf(rules, id)?.PlexAccountId;

    /// <summary>The pair that names the account, else <c>null</c>.</summary>
    private static UserMapping? PairOf(ReconcileRules rules, long? id) =>
        // A file edited by hand can hold no list at all, or null entries.
        id is { } asked ? rules.UserMappings?.Find(pair => pair is not null && pair.PlexAccountId == asked) : null;

    private static string? ScalarKey(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) ? Normalize(ScalarText(v)) : null;

    /// <summary>A plain decimal id of at most <see cref="MaxRatingKeyDigits"/> digits, else <c>null</c>.</summary>
    internal static string? Normalize(string? value)
    {
        value = value?.Trim();
        return value is { Length: > 0 and <= MaxRatingKeyDigits } && value.All(char.IsAsciiDigit) ? value : null;
    }

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = message, code }, statusCode: status);

    private static IResult BadRequest(string code, string message) => Error(StatusCodes.Status400BadRequest, code, message);

    private static IResult InvalidRatingKey() =>
        BadRequest("invalid_rating_key", $"rating keys must be plain decimal ids of at most {MaxRatingKeyDigits} digits");

    private static IResult InvalidAccountId() =>
        BadRequest("invalid_account_id", "account_id must be one plain decimal Plex account id");

    private static IResult CrossOrigin() =>
        Error(StatusCodes.Status403Forbidden, "cross_origin", "cross-origin request refused");

    private static IResult Unauthorized() => Error(StatusCodes.Status401Unauthorized, "unauthorized", "unauthorized");

    private static IResult TooLarge() => Error(StatusCodes.Status413PayloadTooLarge, "body_too_large", "body too large");

    private static IResult QueueFull(HttpContext ctx)
    {
        ctx.Response.Headers.RetryAfter = QueueFullRetrySeconds.ToString(CultureInfo.InvariantCulture);
        return Error(StatusCodes.Status429TooManyRequests, "queue_full", "too many requests are waiting; try again later");
    }

    /// <summary>
    /// The settings <paramref name="read"/> returns, or <c>null</c> when they cannot be loaded (the stored file is
    /// invalid, say). The failure is logged by its type alone: its text may quote stored values.
    /// </summary>
    private static T? Load<T>(Func<T> read, ILoggerFactory loggers)
        where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger(LogCategory).LogWarning("The plugin settings could not be loaded ({Type})", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The answer when <see cref="Load{T}"/> found nothing. It says nothing about why.</summary>
    private static IResult SettingsUnavailable() =>
        Error(StatusCodes.Status503ServiceUnavailable, "settings_unavailable", "the plugin settings could not be loaded");

    /// <summary>The answer to a settings save that threw. The reason goes to the log by its type alone, never to the caller.</summary>
    private static IResult SettingsNotSaved(ILoggerFactory loggers, Exception ex)
    {
        loggers.CreateLogger(LogCategory).LogWarning("The plugin settings could not be saved ({Type})", ex.GetType().Name);
        return Error(StatusCodes.Status500InternalServerError, "settings_not_saved", "the plugin settings could not be saved");
    }

    private static IResult PlexFailure(ILoggerFactory loggers, PlexException ex)
    {
        loggers.CreateLogger(LogCategory).LogWarning("plex.tv request failed: {Message}", ex.Message);
        return Error(StatusCodes.Status502BadGateway, "plex_unavailable", "plex.tv request failed");
    }
}
