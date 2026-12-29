using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>One Plex account other than the owner's.</summary>
/// <param name="Name">The account name (untrusted text, may be empty).</param>
/// <param name="ShokoUserId">The Shoko user it is paired with; <c>null</c>: not synced.</param>
public sealed record UserRow(long PlexAccountId, string Name, int? ShokoUserId);

/// <summary>What the Users page shows; plain data so the rendering does no I/O.</summary>
public sealed record UsersView
{
    /// <summary>The owner's Plex account name; empty when it is not known.</summary>
    public string OwnerName { get; init; } = "";

    public required IReadOnlyList<UserRow> Others { get; init; }

    /// <summary><c>null</c>: they could not be read.</summary>
    public required ShokoUserList? ShokoUsers { get; init; }

    /// <summary>How many accounts were left out because they have no name.</summary>
    public int Unnamed { get; init; }

    /// <summary>A fixed sentence about why the pairs cannot be changed now; <c>null</c> when they can.</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// The page that pairs other Plex accounts with Shoko users. Account names and Shoko user names are untrusted and
/// personal: they are always shown encoded and never logged.
/// </summary>
public static class UsersPage
{
    public const string PagePath = "/pxar/users";

    /// <summary><c>user_20</c> holds the Shoko user id chosen for Plex account 20, or nothing for "not synced".</summary>
    private const string UserField = "user_";

    /// <summary><c>shown_20</c> repeats what <c>user_20</c> was when the page was made, so that a page that is out of date is noticed.</summary>
    private const string ShownField = "shown_";

    private const string What = "the user pairs";
    private const string OwnerLabel = "Plex owner";

    private static readonly Markup Back = PxarHtmlRenderer.Link(PagePath, "Back to users");

    // ---- handlers --------------------------------------------------------------------------------------------

    internal static async Task<IResult> ShowAsync(
        [FromServices] IReconcileSettings settings, [FromServices] IPlexClient plex, [FromServices] IShokoUserReader users,
        [FromServices] ILogger<ReconcileWorker> logger, CancellationToken ct)
    {
        if (NotReady(settings.Current) is { } next)
            return PxarUiEndpoints.Page(next);
        var pairs = Stored(settings.Rules);
        ShokoUserList shoko;
        try
        {
            shoko = users.ListUsers();
        }
        catch (ShokoException ex)
        {
            logger.LogWarning("The Users page cannot list Shoko's users ({Error})", ex.InnerException?.GetType().Name ?? ex.GetType().Name);
            return PxarUiEndpoints.Page(Render(SavedOnly(pairs, null, "Shoko's users could not be read, so the saved pairs cannot be changed now.")));
        }

        try
        {
            return PxarUiEndpoints.Page(Render(await ReadAsync(plex, pairs, shoko, ct)));
        }
        catch (PlexException)
        {
            return PxarUiEndpoints.Page(Render(SavedOnly(pairs, shoko, "Plex could not be reached, so the saved pairs cannot be changed now.")));
        }
    }

    /// <summary>
    /// The page for someone who opens Users from the sidebar before Plex is set up, or <c>null</c> when it can be
    /// shown. It says what to do first: the sidebar leads here at any time, so a redirect would hide the reason.
    /// </summary>
    private static string? NotReady(PlexReconcilerConfig config)
    {
        if (string.IsNullOrEmpty(config.PlexToken))
            return PxarHtmlRenderer.Message(
                "Users", "Plex is not linked yet. Link with Plex on the Status page, then come back here to pair users.", NavPage.Users);
        if (string.IsNullOrEmpty(config.PlexUrl))
            return PxarHtmlRenderer.Message(
                "Users", "No Plex server is chosen yet. Choose one on the Status page, then come back here to pair users.", NavPage.Users);
        return null;
    }

    internal static async Task<IResult> SaveAsync(
        HttpRequest request, [FromServices] IReconcileSettings settings, [FromServices] IPlexClient plex,
        [FromServices] IShokoUserReader users, [FromServices] ILogger<ReconcileWorker> logger, CancellationToken ct)
    {
        var config = settings.Current;
        if (!PxarUiEndpoints.CanAskPlexServer(config))
            return PxarUiEndpoints.SeeOther("/pxar");
        if (await PxarUiEndpoints.TryReadFormAsync(request, ct) is not { } form)
            return PxarUiEndpoints.BadRequest("Form body required.", NavPage.Status, Back);
        Dictionary<long, string> names;
        try
        {
            var choices = Parse(form);
            names = (await plex.GetAccountsAsync(ct)).DistinctBy(a => a.Id).ToDictionary(a => a.Id, a => a.Name);
            // Both checks and the change are one step, on the rules and the users as they are now: the page may have
            // been open for a while, and another admin may have saved since. A refusal leaves the step by exception,
            // so nothing is written.
            settings.UpdateRules(r => r.UserMappings = Apply(Stored(r), form, choices, names, users.ListUsers()));
        }
        catch (RefusedException ex)
        {
            return PxarUiEndpoints.BadRequest(ex.Message, NavPage.Status, Back);
        }
        catch (PlexException ex)
        {
            return PxarUiEndpoints.PlexServerFailure(ex, config.PlexUrl, Back);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PxarUiEndpoints.SaveFailed(ex, What, logger, Back);
        }

        return PxarUiEndpoints.SeeOther("/pxar?saved=users");
    }

    // ---- the saved pairs and the form --------------------------------------------------------------------------

    /// <summary>The form cannot be saved. The message is for the admin and may name an account, so it is never logged.</summary>
    private sealed class RefusedException(string message) : Exception(message);

    private sealed record Choice(long PlexAccountId, int? ShokoUserId);

    /// <summary>The stored pairs. A file edited by hand can hold no list at all, or null entries.</summary>
    internal static List<UserMapping> Stored(ReconcileRules rules) => [.. (rules.UserMappings ?? []).Where(pair => pair is not null)];

    /// <summary>The choices of the form, in its order.</summary>
    /// <exception cref="RefusedException">A field cannot be read, or an account is named twice.</exception>
    private static List<Choice> Parse(IFormCollection form)
    {
        var choices = new List<Choice>();
        foreach (var (field, values) in form.Where(f => f.Key.StartsWith(UserField, StringComparison.OrdinalIgnoreCase)))
        {
            // Only the exact name the page writes counts: "user_020" would be account 20 a second time.
            if (!long.TryParse(field.AsSpan(UserField.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var account)
                || field != UserField + Number(account))
                throw new RefusedException("The form names a Plex account that is not a number.");
            // Asked about this account alone, so only the check of its id can fail.
            if (UserMappingCheck.ProblemWithList([new UserMapping(account, "", 0)]) is { } problem)
                throw new RefusedException(problem);
            if (values.Count != 1)
                throw new RefusedException("A Plex account can be paired only once.");
            choices.Add(new Choice(account, ParseShokoUser(values.ToString())));
        }

        return choices.Count > 0 ? choices : throw new RefusedException("The form names no Plex account.");
    }

    private static int? ParseShokoUser(string value) =>
        value.Length == 0 ? null
        : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var user) ? user
        : throw new RefusedException("The Shoko user of a Plex account must be a whole number.");

    /// <summary>
    /// Whether a pair the page showed is stored differently now. Then no choice of the form can be trusted, not even an
    /// untouched one: "not synced" may be the pair the admin meant to undo. An account whose choice is what is stored now
    /// does not count, so that the same form can be sent twice. A form without these fields is never out of date.
    /// </summary>
    private static bool IsOutOfDate(IFormCollection form, IReadOnlyList<Choice> choices, IReadOnlyList<UserMapping> stored)
    {
        var now = stored.DistinctBy(pair => pair.PlexAccountId)
            .ToDictionary(pair => Number(pair.PlexAccountId), pair => Number(pair.ShokoUserId), StringComparer.Ordinal);
        var chosen = choices.ToDictionary(
            c => Number(c.PlexAccountId), c => c.ShokoUserId is { } user ? Number(user) : "", StringComparer.Ordinal);
        return form.Where(f => f.Key.StartsWith(ShownField, StringComparison.OrdinalIgnoreCase))
            .Any(f => Differs(f.Key[ShownField.Length..], f.Value.ToString()));

        bool Differs(string account, string shown)
        {
            var current = now.GetValueOrDefault(account, "");
            return shown != current && chosen.GetValueOrDefault(account) != current;
        }
    }

    /// <summary>
    /// The pairs to save: the stored ones in their order with the form's choices applied, then the new ones. A pair the
    /// form does not name stays. Every pair takes the name Plex gives its account now.
    /// </summary>
    /// <param name="names">The accounts Plex lists, with the names it gives them.</param>
    /// <exception cref="RefusedException">The form is out of date, or the result cannot be saved.</exception>
    private static List<UserMapping> Apply(
        List<UserMapping> stored, IFormCollection form, List<Choice> choices, Dictionary<long, string> names, ShokoUserList shoko)
    {
        if (IsOutOfDate(form, choices, stored))
            throw new RefusedException("The pairs were changed since this page was opened. Open the page again and repeat your changes.");
        var paired = stored.Select(pair => pair.PlexAccountId).ToHashSet();
        if (choices.Find(c => c.ShokoUserId is not null && !paired.Contains(c.PlexAccountId) && !names.ContainsKey(c.PlexAccountId)) is { } unknown)
            throw new RefusedException($"Plex does not list account {Number(unknown.PlexAccountId)} and it is not paired.");

        var chosen = choices.ToDictionary(c => c.PlexAccountId, c => c.ShokoUserId);
        var result = new List<UserMapping>();
        foreach (var pair in stored)
        {
            if (chosen.GetValueOrDefault(pair.PlexAccountId, pair.ShokoUserId) is { } user)
                result.Add(new UserMapping(pair.PlexAccountId, NameOf(pair, names), user));
        }
        foreach (var choice in choices.Where(c => !paired.Contains(c.PlexAccountId)))
        {
            if (choice.ShokoUserId is { } user)
                result.Add(new UserMapping(choice.PlexAccountId, names[choice.PlexAccountId], user));
        }

        if (UserMappingCheck.ProblemWithList(result) is { } problem)
            throw new RefusedException(Clashing(result) + problem);
        foreach (var pair in result)
        {
            if (UserMappingCheck.ProblemWithShokoUser(pair, shoko) is { } reason)
                throw new RefusedException($"{SyncUser.Label(pair.PlexAccountId, pair.PlexAccountName)}: {reason}");
        }

        return result;
    }

    /// <summary>
    /// The accounts of the first Shoko user that is chosen more than once, to put before the problem, whose own text
    /// names nobody. The ids tell accounts of one name apart.
    /// </summary>
    private static string Clashing(IEnumerable<UserMapping> pairs) =>
        pairs.GroupBy(pair => pair.ShokoUserId).FirstOrDefault(user => user.Count() > 1) is { } clash
            ? string.Join(", ", clash.Select(pair => SyncUser.Label(pair.PlexAccountId, pair.PlexAccountName)
                + (string.IsNullOrWhiteSpace(pair.PlexAccountName) ? "" : $" (id {Number(pair.PlexAccountId)})"))) + ": "
            : "";

    /// <summary>The name Plex gives a paired account now, else the one it was paired under.</summary>
    private static string NameOf(UserMapping pair, IReadOnlyDictionary<long, string> names) =>
        names.TryGetValue(pair.PlexAccountId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : pair.PlexAccountName ?? "";

    // ---- reading -----------------------------------------------------------------------------------------------

    /// <summary>
    /// The accounts of the server that have a play, and every paired one. Plex is asked for the plays of named
    /// accounts that are not paired only: a server can list dozens without a name.
    /// </summary>
    /// <exception cref="PlexException">Plex failed on any of the requests.</exception>
    private static async Task<UsersView> ReadAsync(
        IPlexClient plex, IReadOnlyList<UserMapping> pairs, ShokoUserList shoko, CancellationToken ct)
    {
        var accounts = (await plex.GetAccountsAsync(ct)).DistinctBy(a => a.Id).ToList();
        var names = accounts.ToDictionary(a => a.Id, a => a.Name);
        var unlisted = pairs.DistinctBy(pair => pair.PlexAccountId).ToDictionary(pair => pair.PlexAccountId);
        var others = new List<UserRow>();
        var unnamed = 0;
        foreach (var account in accounts.Where(a => a.Id != PlexClient.OwnerAccountId))
        {
            if (unlisted.Remove(account.Id, out var pair))
                others.Add(new UserRow(account.Id, NameOf(pair, names), pair.ShokoUserId));
            else if (string.IsNullOrWhiteSpace(account.Name))
                unnamed++;
            else if (account.Id >= UserMappingCheck.MinPlexAccountId && await plex.HasPlaysAsync(account.Id, ct))
                others.Add(new UserRow(account.Id, account.Name, null));
        }

        others.AddRange(unlisted.Values.Select(Row));
        return new UsersView
        {
            OwnerName = names.GetValueOrDefault(PlexClient.OwnerAccountId, ""),
            Others = others,
            ShokoUsers = shoko,
            Unnamed = unnamed,
        };
    }

    private static UsersView SavedOnly(IReadOnlyList<UserMapping> pairs, ShokoUserList? shoko, string problem) =>
        new() { Others = [.. pairs.Select(Row)], ShokoUsers = shoko, Problem = problem };

    private static UserRow Row(UserMapping pair) => new(pair.PlexAccountId, pair.PlexAccountName ?? "", pair.ShokoUserId);

    // ---- rendering ---------------------------------------------------------------------------------------------

    public static string Render(UsersView v)
    {
        var editable = v.Problem is null && v.Others.Count > 0;
        var offered = (v.ShokoUsers?.Users ?? []).Where(user => ProblemWith(user.Id, v) is null).ToList();
        var body = new StringBuilder("<h1>Users</h1>");
        if (v.Problem is not null)
            body.Append($"<p class=\"problem\" role=\"alert\">{v.Problem}</p>");
        body.Append("<p>Pair another Plex account with a Shoko user to save that person's plays as watched for that user. "
            + "Nothing is written to Plex or AniDB for them.</p>");
        if (editable)
        {
            body.Append("<p class=\"note\">Shoko's AniDB user and the user the Plex owner syncs with cannot be chosen, "
                + "because another person's watches would then count as the owner's.</p>");
            if (offered.Count == 0)
                body.Append("<p class=\"note\">Shoko has no user to choose. Add one in Shoko first.</p>");
        }

        var rows = v.Others
            .Select(row => new[] { Account(row), editable ? Dropdown(row, v, offered) : ShokoUser(row.ShokoUserId, v) + LeftOut(row, v), Direction(row, v) })
            .Prepend([Owner(v.OwnerName), OwnersShokoUser(v), "both ways"]);
        var table = PxarHtmlRenderer.Table(["Plex account", "Shoko user", "Direction"], rows, "", "Users");
        var notes = Notes(v);
        body.Append(editable
            ? $"<form method=\"post\" action=\"{PagePath}\">{table}{notes}"
              + PxarHtmlRenderer.Actions(Markup.Trusted("<button type=\"submit\" class=\"primary\">Save users</button>"), PxarHtmlRenderer.Cancel)
              + "</form>"
            : table + notes + (v.Problem is null
                ? PxarHtmlRenderer.Actions(PxarHtmlRenderer.BackToStatus)
                : PxarHtmlRenderer.Actions(PxarHtmlRenderer.Link(PagePath, "Try again"), PxarHtmlRenderer.BackToStatus)));
        return PxarHtmlRenderer.Layout("Users", body.ToString(), NavPage.Users);
    }

    /// <summary>Which accounts are missing from the table, and why. Not known when Plex was not read.</summary>
    private static string Notes(UsersView v)
    {
        if (v.Problem is not null)
            return "";
        return "<p class=\"note\">" + (v.Others.Count == 0 ? "There is no other account to pair. " : "")
            + "Accounts that have not played anything are not shown."
            + (v.Unnamed > 0
                ? " " + PxarHtmlRenderer.Plural(v.Unnamed, "account without a name is not shown.", "accounts without a name are not shown.")
                : "")
            + "</p>";
    }

    private static Markup Owner(string name) =>
        string.IsNullOrWhiteSpace(name) ? OwnerLabel : Markup.Text(name) + Markup.Trusted($" <small>{OwnerLabel}</small>");

    private static Markup OwnersShokoUser(UsersView v) => v.ShokoUsers is { OwnerId: null } ? "none" : ShokoUser(v.ShokoUsers?.OwnerId, v, "not known");

    /// <summary>The account's name and its id, which tells accounts of one name apart and is what Tautulli sends.</summary>
    private static Markup Account(UserRow row)
    {
        Markup label = SyncUser.Label(row.PlexAccountId, row.Name);
        return string.IsNullOrWhiteSpace(row.Name) ? label : label + Markup.Trusted($" <small>id {Number(row.PlexAccountId)}</small>");
    }

    private static string? ProblemWith(int shokoUserId, UsersView v) =>
        v.ShokoUsers is { } users ? UserMappingCheck.ProblemWithShokoUser(new UserMapping(0, "", shokoUserId), users) : null;

    private static string ShokoName(int id, UsersView v) =>
        v.ShokoUsers?.Users.FirstOrDefault(user => user.Id == id)?.Name is { Length: > 0 } name ? name : $"Shoko user {Number(id)}";

    private static Markup ShokoUser(int? id, UsersView v, string none = "not synced") => id is { } user ? ShokoName(user, v) : none;

    /// <summary>
    /// The Shoko users that can be chosen for one account. A paired user that cannot be used any more is kept in the
    /// list and marked, so that the page shows what is stored.
    /// </summary>
    private static Markup Dropdown(UserRow row, UsersView v, IReadOnlyList<ShokoUserInfo> offered)
    {
        var label = SyncUser.Label(row.PlexAccountId, row.Name) + (string.IsNullOrWhiteSpace(row.Name) ? "" : ", id " + Number(row.PlexAccountId));
        var stored = row.ShokoUserId is { } id ? Number(id) : "";
        var options = offered.Select(user => (Value: Number(user.Id), Text: ShokoName(user.Id, v))).Prepend((Value: "", Text: "not synced")).ToList();
        var describedBy = "";
        if (row.ShokoUserId is { } paired && ProblemWith(paired, v) is not null)
        {
            options.Add((stored, ShokoName(paired, v) + " (not available)"));
            describedBy = $" aria-describedby=\"{ProblemId(row)}\"";
        }

        return Markup.Trusted(
            $"<input type=\"hidden\" name=\"{ShownField}{Number(row.PlexAccountId)}\" value=\"{stored}\">"
            + $"<select name=\"{UserField}{Number(row.PlexAccountId)}\" aria-label=\"{Markup.Encode("Shoko user for " + label)}\"{describedBy}>"
            + string.Concat(options.Select(o =>
                $"<option value=\"{o.Value}\"{(o.Value == stored ? " selected" : "")}>{Markup.Encode(o.Text)}</option>"))
            + "</select>") + LeftOut(row, v, $" id=\"{ProblemId(row)}\"");
    }

    private static string ProblemId(UserRow row) => "problem_" + Number(row.PlexAccountId);

    /// <summary>
    /// Why a run leaves the pair out; empty when it does not. It stands under the Shoko user, not in a column of its
    /// own, so that a narrow screen shows it without scrolling sideways.
    /// </summary>
    private static Markup LeftOut(UserRow row, UsersView v, string attributes = "") =>
        row.ShokoUserId is { } user && ProblemWith(user, v) is { } problem
            ? Markup.Trusted($"<div{attributes}>") + PxarHtmlRenderer.Span("warn", "left out") + " " + problem + Markup.Trusted("</div>")
            : Markup.Trusted("");

    /// <summary>What a run does with the pair as it is stored.</summary>
    private static Markup Direction(UserRow row, UsersView v) =>
        row.ShokoUserId is { } user && ProblemWith(user, v) is null ? "Plex to Shoko" : "-";

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
