namespace Mobius;

internal sealed record CodexResult(UsageReading? Reading, string? Problem = null, bool SignedOut = false);

// Owned by the UI thread. Each ticket is for one exact profile and rule
// revision. The last successful display value survives transient failures.
internal sealed class CodexPolls
{
    internal sealed record Ticket(Profile Profile, Guid? Revision, DateTimeOffset QueuedAt)
    {
        public CancellationTokenSource? Source { get; set; }
    }

    private sealed class Entry
    {
        public Ticket? Pending;
        public Guid? Revision;
        public DateTimeOffset Completed;
        public CodexResult Last = new(null);
        public UsageReading? Display;
    }

    private readonly Dictionary<Profile, Entry> entries = [];
    private readonly Queue<Ticket> queue = [];
    private readonly HashSet<Guid> running = [];

    public void Schedule(IEnumerable<Profile> profiles, AutoRule? rule, DateTimeOffset now, bool manual = false)
    {
        var managed = profiles.Where(p => p.Provider == Provider.Codex).ToArray();
        foreach (var removed in entries.Keys.Except(managed).ToArray()) Forget(removed);

        // Prioritize the active profile and ordered fallbacks within a batch.
        // Older queued work stays ahead of later refreshes.
        if (rule?.Active == null) rule = null;
        foreach (var profile in managed.OrderBy(p => p.Id == rule?.Active ? -2 : rule?.Priority(p.Id)))
        {
            if (!entries.TryGetValue(profile, out var entry)) entries.Add(profile, entry = new());
            bool candidate = rule != null && rule.Priority(profile.Id) != int.MaxValue;
            if (entry.Pending is { } pending)
            {
                if (!candidate || pending.Revision == rule?.Revision) continue;
                // Keep the running slot until Finish. Replacing Pending also
                // invalidates queued tickets and late completions.
                pending.Source?.Cancel();
            }
            var delay = manual ? TimeSpan.FromSeconds(15) :
                TimeSpan.FromMinutes(entry.Last.Reading == null ? 5 : 2);
            bool newRule = candidate && (entry.Pending != null || entry.Revision != rule?.Revision);
            if (!newRule && now >= entry.Completed && now - entry.Completed < delay) continue;
            entry.Pending = new(profile, rule?.Revision, now);
            queue.Enqueue(entry.Pending);
        }
    }

    public Ticket? Take()
    {
        if (running.Count >= 4) return null;
        for (int count = queue.Count; count > 0; count--)
        {
            var ticket = queue.Dequeue();
            if (!ReferenceEquals(entries.GetValueOrDefault(ticket.Profile)?.Pending, ticket)) continue;
            if (!running.Add(ticket.Profile.Id)) { queue.Enqueue(ticket); continue; }
            ticket.Source = new();
            return ticket;
        }
        return null;
    }

    public void Finish(Ticket ticket, CodexResult result, DateTimeOffset now)
    {
        running.Remove(ticket.Profile.Id);
        ticket.Source!.Dispose();
        if (!entries.TryGetValue(ticket.Profile, out var entry) || !ReferenceEquals(entry.Pending, ticket)) return;
        entry.Pending = null;
        entry.Completed = now;
        entry.Revision = ticket.Revision;
        if (result.Reading is { } reading && !Recent(reading, now))
        {
            entry.Display ??= reading;
            result = new(null, "Usage out of date");
        }
        entry.Last = result;
        if (result.SignedOut || result.Reading != null) entry.Display = result.Reading;
    }

    public (UsageReading? Reading, string? Status) View(Profile profile)
    {
        if (!entries.TryGetValue(profile, out var entry)) return default;
        return (entry.Display, entry.Pending != null ? "Checking usage…" :
            entry.Last.Reading != null ? null : entry.Last.Problem ?? "Refresh failed");
    }

    public Dictionary<Guid, UsageReading> Samples(Profile[] candidates, Guid revision, DateTimeOffset now)
    {
        Dictionary<Guid, UsageReading> samples = [];
        foreach (var profile in candidates)
        {
            if (!entries.TryGetValue(profile, out var entry)) continue;
            // A rule can change between scheduling and evaluation.
            if ((entry.Pending != null ? entry.Pending.Revision : entry.Revision) != revision) return [];
            // Give ordered candidates one probe timeout before treating a
            // straggler as missing. Unrelated display probes never gate rules.
            if (entry.Pending is { } pending && now - pending.QueuedAt < TimeSpan.FromSeconds(15)) return [];
            if (entry.Pending == null && entry.Last.Reading is { } sample &&
                Recent(sample, now)) samples.Add(profile.Id, sample);
        }
        return samples;
    }

    private static bool Recent(UsageReading sample, DateTimeOffset now) =>
        sample.ObservedAt <= now && now - sample.ObservedAt <= TimeSpan.FromMinutes(5) &&
        sample.Windows.Count > 0;

    // Only the display requires every window to be current. The policy can
    // still establish exhaustion from another window after one has reset.
    public static bool Fresh(UsageReading sample, DateTimeOffset now) =>
        Recent(sample, now) && sample.Windows.All(w => !(w.ResetsAt <= now));

    public void Forget(Profile profile)
    {
        if (entries.Remove(profile, out var entry)) entry.Pending?.Source?.Cancel();
    }

    public void Cancel()
    {
        foreach (var entry in entries.Values) entry.Pending?.Source?.Cancel();
        entries.Clear();
        queue.Clear();
    }
}
