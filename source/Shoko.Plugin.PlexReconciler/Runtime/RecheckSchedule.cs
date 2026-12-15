using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>What <see cref="RecheckSchedule"/> did with a key.</summary>
public enum RecheckOutcome
{
    /// <summary>The key waits for its next re-check.</summary>
    Pending,

    /// <summary>The key was already waiting (or its re-check is under way); nothing changed.</summary>
    AlreadyPending,

    /// <summary><see cref="RecheckSchedule.MaxPending"/> keys already wait: the key was not added.</summary>
    Refused,

    /// <summary>The key was waiting and no longer does.</summary>
    Resolved,

    /// <summary>The last re-check also found the key unplayed: it no longer waits.</summary>
    GaveUp,

    /// <summary>The key was not waiting for this (not pending, or not taken for a re-check).</summary>
    NotPending,
}

/// <summary>What a run does about the re-check of the keys it was asked for.</summary>
public enum RecheckRole
{
    /// <summary>Nothing: the run neither starts a re-check nor continues one.</summary>
    None,

    /// <summary>A webhook or token trigger: an unplayed key starts waiting for its first re-check.</summary>
    First,

    /// <summary>A re-check run: an unplayed key moves on to its next attempt, or is given up.</summary>
    Recheck,
}

/// <summary>
/// The rating keys a webhook or token trigger named that Plex had not played yet, each waiting for its next
/// re-check. A key is re-checked after <see cref="Delays"/> (90 s, then 120 s, then 300 s) and then given up. It is
/// held in memory only: after a restart a later run (the poll, if on) is the safety net. At most <see cref="MaxPending"/> keys wait.
/// Safe to use from any thread.
/// </summary>
public sealed class RecheckSchedule(TimeProvider clock)
{
    /// <summary>
    /// How long a key waits before its first, second and third re-check. The first wait is longer than the lag seen
    /// between a Tautulli webhook and Plex recording the play (about 70 s), so the first re-check usually finds it.
    /// </summary>
    public static IReadOnlyList<TimeSpan> Delays { get; } =
        [TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300)];

    /// <summary>
    /// The one rule for whether a run takes part in deferral, shared by the worker (which schedules) and the runner
    /// (which reports): only an apply run, and only a re-check or a scoped <c>trigger_token</c> / <c>plex_webhook</c> run.
    /// </summary>
    public static RecheckRole RoleOf(bool apply, RunScope scope, string? source)
    {
        if (!apply)
            return RecheckRole.None;
        if (source == RunSources.Recheck)
            return RecheckRole.Recheck;
        return scope.RatingKeys is not null && source is RunSources.TriggerToken or RunSources.PlexWebhook
            ? RecheckRole.First
            : RecheckRole.None;
    }

    /// <summary>
    /// Most keys that wait at once. Webhook callers feed the schedule, so it must not grow without limit. It is the
    /// most keys one queued request may name, so every key due at once fits one re-check request.
    /// </summary>
    public const int MaxPending = TriggerQueue.MaxRatingKeysPerRequest;

    /// <param name="Attempt">Re-checks taken so far (0 until the first one is taken).</param>
    /// <param name="DueAt">When the next re-check is due; <c>null</c> while a taken re-check has not reported back.</param>
    private sealed record Entry(int Attempt, DateTimeOffset? DueAt);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How many keys wait, those whose re-check is under way included.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>The earliest time a waiting key is due; <c>null</c> when none waits for the clock.</summary>
    public DateTimeOffset? NextDueAt
    {
        get
        {
            lock (_gate)
                return _entries.Values.Where(e => e.DueAt is not null).Min(e => e.DueAt);
        }
    }

    /// <summary>
    /// Adds a key with its first re-check due after <c>Delays[0]</c>. A key that already waits keeps its entry and
    /// its time, so a burst of triggers for one item costs one entry.
    /// </summary>
    public RecheckOutcome Defer(string ratingKey)
    {
        lock (_gate)
        {
            if (_entries.ContainsKey(ratingKey))
                return RecheckOutcome.AlreadyPending;
            if (_entries.Count >= MaxPending)
                return RecheckOutcome.Refused;
            _entries[ratingKey] = new Entry(0, clock.GetUtcNow() + Delays[0]);
            return RecheckOutcome.Pending;
        }
    }

    /// <summary>
    /// The keys whose re-check is due, in ordinal order. Each taken key's attempt goes up by one and it stops
    /// waiting for the clock until <see cref="Miss"/> or <see cref="Resolve"/> reports its re-check.
    /// </summary>
    public IReadOnlyList<string> TakeDue()
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            var due = _entries.Where(e => e.Value.DueAt <= now).Select(e => e.Key).Order(StringComparer.Ordinal).ToList();
            foreach (var key in due)
                _entries[key] = new Entry(_entries[key].Attempt + 1, null);
            return due;
        }
    }

    /// <summary>Which re-check of the key was taken last (0 before the first); <c>null</c> when it does not wait.</summary>
    public int? Attempt(string ratingKey)
    {
        lock (_gate)
            return _entries.TryGetValue(ratingKey, out var entry) ? entry.Attempt : null;
    }

    /// <summary>
    /// A taken re-check found the key still unplayed: it waits for the next delay, or after the last one is given
    /// up. A key that is not under way changes nothing.
    /// </summary>
    public RecheckOutcome Miss(string ratingKey)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(ratingKey, out var entry) || entry.DueAt is not null)
                return RecheckOutcome.NotPending;
            if (entry.Attempt >= Delays.Count)
            {
                _entries.Remove(ratingKey);
                return RecheckOutcome.GaveUp;
            }
            _entries[ratingKey] = entry with { DueAt = clock.GetUtcNow() + Delays[entry.Attempt] };
            return RecheckOutcome.Pending;
        }
    }

    /// <summary>The key has a play or an action now (or is left to a later run): it no longer waits.</summary>
    public RecheckOutcome Resolve(string ratingKey)
    {
        lock (_gate)
            return _entries.Remove(ratingKey) ? RecheckOutcome.Resolved : RecheckOutcome.NotPending;
    }

    public bool IsPending(string ratingKey)
    {
        lock (_gate)
            return _entries.ContainsKey(ratingKey);
    }

    /// <summary>Every waiting key, those whose re-check is under way included.</summary>
    public IReadOnlyList<string> PendingKeys()
    {
        lock (_gate)
            return [.. _entries.Keys];
    }
}
