namespace Mobius;

// Timer callbacks and commits stay on the WinForms thread. Only the probes
// run on workers, without the profiles lock or a dependency on the UI thread.
internal sealed class AutoSwitchController : IDisposable
{
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 15000 };
    private readonly Dictionary<Provider, CancellationTokenSource> running = [];
    private readonly Dictionary<Provider, Task> workers = [];
    private readonly Dictionary<Provider, DateTimeOffset> due = [];
    private readonly Dictionary<Guid, DateTimeOffset> retry = [];
    private readonly Dictionary<Provider, string> status = [];
    private IReadOnlyDictionary<Guid, UsageReading> codexSamples = new Dictionary<Guid, UsageReading>();
    public UsageReading? Usage(Profile profile) => profile.Provider == Provider.Claude
        ? ClaudeUsage.Read(profile) : codexSamples.GetValueOrDefault(profile.Id);
    private bool stopped;
    public event Action? Updated;

    public AutoSwitchController()
    {
        timer.Tick += (_, _) =>
        {
            foreach (var provider in Enum.GetValues<Provider>()) Check(provider);
        };
        timer.Start();
    }

    public static AutoRules Rules(Provider provider) => new(Profile.Root, provider);

    public string Status(Provider provider)
    {
        try
        {
            var rule = Rules(provider).Load();
            if (rule?.DefaultChanged == true) return "Off · Windows default changed. Select primary, reload and enable.";
            if (rule?.Active == null) return "Off";
            return status.GetValueOrDefault(provider, "On · waiting for first check");
        }
        catch { return "Cannot read rule. Check permissions or disable to reset."; }
    }

    public void Changed(Provider provider)
    {
        running.GetValueOrDefault(provider)?.Cancel();
        due.Remove(provider);
        status.Remove(provider);
        Updated?.Invoke();
    }

    private async void Check(Provider provider)
    {
        if (stopped || running.ContainsKey(provider) || due.GetValueOrDefault(provider) > DateTimeOffset.UtcNow) return;
        using var source = new CancellationTokenSource();
        running.Add(provider, source);
        try
        {
            var rules = Rules(provider);
            if (rules.Load()?.Active == null) { status.Remove(provider); return; }
            var defaults = WindowsDefaults.For(provider);
            AutoRule? rule;
            Profile[] candidates;
            bool finalized;
            using (WindowsDefaults.Lock())
            {
                rule = rules.Load();
                if (rule?.Active == null) return;
                candidates = rule.Resolve(provider, Profile.Load());
                var current = candidates.Single(p => p.Id == rule.Active);
                if (!rules.CheckDefault(rule, current, defaults)) return;
                finalized = defaults.FinishPending(current);
            }
            if (finalized) WindowsDefaults.Notify();
            var token = source.Token;
            token.ThrowIfCancellationRequested();
            status[provider] = "On · checking usage…";
            Updated?.Invoke();
            var probe = Task.Run(() => Probe(candidates, token), token);
            workers[provider] = probe;
            var samples = await probe;
            token.ThrowIfCancellationRequested();
            if (provider == Provider.Codex) codexSamples = samples;
            var now = DateTimeOffset.UtcNow;
            due[provider] = now.AddSeconds(provider == Provider.Codex ? 120 : 30);
            var next = rule.Evaluate(provider, samples, now);
            using (WindowsDefaults.Lock())
            {
                if (!rules.Commit(rule, next, Profile.Load(), defaults, Directory.Exists))
                {
                    status[provider] = "Rule or default changed. Rechecking…";
                    due.Remove(provider);
                    return;
                }
            }
            if (next.Active != rule.Active) WindowsDefaults.Notify();
            var missing = candidates.Where(p => !samples.TryGetValue(p.Id, out var sample) ||
                now - sample.ObservedAt > TimeSpan.FromMinutes(5) ||
                sample.Windows.Any(w => w.ResetsAt <= now)).Select(p => p.Name).ToArray();
            string active = candidates.Single(p => p.Id == next.Active).Name;
            bool exhausted = samples.TryGetValue(next.Active!.Value, out var reading) &&
                now - reading.ObservedAt <= TimeSpan.FromMinutes(5) &&
                reading.Windows.Any(w => w.UsedPercent >= 100 && !(w.ResetsAt <= now));
            status[provider] = $"On · {active} · checked {now.LocalDateTime:t}" +
                (exhausted ? " · at limit, waiting for capacity or cooldown" : "") +
                (next.PrimaryReset is { } reset ? $" · primary reset {reset.LocalDateTime:g}" : "") +
                (missing.Length == 0 ? "" : $" · need recent usage for {string.Join(", ", missing)}");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (DirectoryNotFoundException error) { status[provider] = error.Message; }
        catch
        {
            status[provider] = "Check failed. Verify profiles, rule and Windows permissions. Retrying.";
        }
        finally
        {
            workers.Remove(provider);
            running.Remove(provider);
            if (!stopped) Updated?.Invoke();
        }
    }

    private async Task<Dictionary<Guid, UsageReading>> Probe(Profile[] profiles, CancellationToken token)
    {
        Dictionary<Guid, UsageReading> result = [];
        foreach (var profile in profiles)
        {
            token.ThrowIfCancellationRequested();
            if (profile.Provider == Provider.Claude)
            {
                if (ClaudeUsage.Read(profile) is { } sample) result.Add(profile.Id, sample);
                continue;
            }
            if (retry.GetValueOrDefault(profile.Id) > DateTimeOffset.UtcNow) continue;
            if (await CodexUsage.ReadAsync(profile, token).ConfigureAwait(false) is { } reading)
            {
                retry.Remove(profile.Id);
                result.Add(profile.Id, reading);
            }
            else retry[profile.Id] = DateTimeOffset.UtcNow.AddMinutes(5);
        }
        return result;
    }

    public void Dispose()
    {
        if (stopped) return;
        stopped = true;
        timer.Dispose();
        foreach (var source in running.Values) source.Cancel();
        try { Task.WaitAll(workers.Values.ToArray(), TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { } // Cancellation can fault a probe during teardown.
    }
}
