namespace Mobius;

internal sealed record AutoSwitchDecision(Guid? Target, DateTimeOffset? PrimaryReset);

internal static class AutoSwitchPolicy
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    public static AutoSwitchDecision Decide(
        Provider provider, DateTimeOffset now, Guid primary, Guid active,
        IReadOnlyList<Guid> fallbacks, IReadOnlyDictionary<Guid, UsageReading> samples,
        DateTimeOffset? primaryReset, DateTimeOffset? lastAutomaticSwitchUtc = null)
    {
        if (primary == Guid.Empty || active == Guid.Empty ||
            (active != primary && !fallbacks.Contains(active)) ||
            provider is not (Provider.Claude or Provider.Codex))
            return new(null, primaryReset);

        samples.TryGetValue(primary, out var reading);
        var main = Inspect(reading, now);
        if (main.Exhausted)
        {
            // A partial reset schedule cannot establish a safe return time.
            if (main.Reset is null || primaryReset is null || main.Reset > primaryReset)
                primaryReset = main.Reset;
        }

        if (lastAutomaticSwitchUtc is { } last && now - last < Cooldown)
            return new(null, primaryReset);

        if (active != primary && !main.Exhausted)
        {
            if (primaryReset is { } reset)
            {
                if (now - reset >= Grace &&
                    (main.Healthy && reading!.ObservedAt >= reset ||
                     provider == Provider.Claude && ClaudeAllowsReturn(reading, reset, now)))
                    return new(primary, null);
            }
            else if (main.Healthy && lastAutomaticSwitchUtc is { } switched &&
                     reading!.ObservedAt > switched)
            {
                return new(primary, null);
            }
        }

        var current = active == primary ? main : Inspect(samples.GetValueOrDefault(active), now);
        if (current.Exhausted)
        {
            foreach (var id in fallbacks)
                if (id != Guid.Empty && id != primary && id != active &&
                    Inspect(samples.GetValueOrDefault(id), now).Healthy)
                    return new(id, primaryReset);
        }
        return new(null, primaryReset);
    }

    // Claude's status line can stop updating while the primary is idle.
    // Require evidence of the remembered blocker and grace for every blocker.
    private static bool ClaudeAllowsReturn(UsageReading? reading, DateTimeOffset remembered, DateTimeOffset now) =>
        reading != null && Valid(reading, now) &&
        reading.Windows.Any(w => w.UsedPercent == 100 && w.ResetsAt == remembered && reading.ObservedAt < remembered) &&
        reading.Windows.All(w => w.UsedPercent < 100 || w.ResetsAt is { } reset && now - reset >= Grace);

    private static bool Valid(UsageReading reading, DateTimeOffset now) =>
        reading.ObservedAt <= now && reading.Windows is { Count: > 0 } &&
        reading.Windows.All(w => w is { UsedPercent: >= 0 and <= 100 });

    private readonly record struct State(bool Healthy, bool Exhausted, DateTimeOffset? Reset);

    private static State Inspect(UsageReading? reading, DateTimeOffset now)
    {
        if (reading is null || !Valid(reading, now) || now - reading.ObservedAt > MaxAge)
            return default;

        bool expired = false;
        DateTimeOffset? latest = null;
        foreach (var window in reading.Windows)
        {
            if (window.ResetsAt <= now)
            {
                expired = true;
                continue;
            }
            if (window.UsedPercent < 100) continue;
            if (window.ResetsAt is null) return new(false, true, null);
            if (latest is null || window.ResetsAt > latest) latest = window.ResetsAt;
        }
        // An expired window no longer proves exhaustion or available capacity.
        return new(!expired && latest is null, latest is not null, latest);
    }
}
