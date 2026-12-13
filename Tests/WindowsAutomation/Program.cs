using Mobius;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

var root = Directory.CreateTempSubdirectory("MobiusRules");
try
{
    string cache = Path.Combine(root.FullName, "usage.json");
    const string stamp = """{"observed_at":"2024-01-01T00:00:00Z" """;
    const string sample = stamp + ""","five_hour":{"used_percentage":1}""";
    File.WriteAllText(cache, stamp + "}");
    Check(ClaudeUsage.ReadCache(cache) == null, "timestamp marker invalidates usage");
    File.WriteAllText(cache, sample + "}");
    Check(ClaudeUsage.ReadCache(cache)?.Windows.Count == 1, "absent second window allowed");
    File.WriteAllText(cache, stamp + ""","seven_day":{"used_percentage":3}}""");
    Check(ClaudeUsage.ReadCache(cache)?.Windows is [{ Label: "Weekly" }], "weekly-only Claude label");
    using var limits = System.Text.Json.JsonDocument.Parse("""
        {"rateLimits":{"primary":{"usedPercent":10,"windowDurationMins":300},
                       "secondary":{"usedPercent":60,"windowDurationMins":10080}}}
        """);
    Check(CodexUsage.ParseLimits(limits.RootElement)?.Windows is [{ Label: "5h" }, { Label: "Weekly" }],
        "Codex labels use reported durations");
    using var unknown = System.Text.Json.JsonDocument.Parse("""
        {"rateLimits":{"secondary":{"usedPercent":15}}}
        """);
    Check(CodexUsage.ParseLimits(unknown.RootElement)?.Windows is [{ Label: "Secondary" }],
        "Codex missing duration keeps window identity");
    foreach (var bad in new[] { "null", "{}", """{"used_percentage":101}""",
        """{"used_percentage":"5"}""", """{"used_percentage":2,"resets_at":null}""",
        """{"used_percentage":2,"resets_at":253402300800}""" })
    {
        File.WriteAllText(cache, sample + ",\"seven_day\":" + bad + "}");
        Check(ClaudeUsage.ReadCache(cache) == null, $"reject partial sample with {bad}");
    }
    File.WriteAllText(cache, sample + ""","seven_day":{"used_percentage":100,"resets_at":1}}""");
    Check(ClaudeUsage.ReadCache(cache)?.Windows is [_, { UsedPercent: 100 } end] &&
        end.ResetsAt == DateTimeOffset.FromUnixTimeSeconds(1), "expired window retained");

    foreach (var provider in Enum.GetValues<Provider>())
    {
        var rules = new AutoRules(root.FullName, provider);
        var store = new MemoryStore();
        var defaults = new WindowsDefaults(store);
        Profile a = new(Guid.NewGuid(), "primary", provider);
        Profile b = new(Guid.NewGuid(), "backup", provider);
        Profile c = new(Guid.NewGuid(), "preferred", provider);
        Profile[] profiles = [a, b, c];
        var now = DateTimeOffset.UnixEpoch;
        var reset = now.AddMinutes(10);
        Dictionary<Guid, UsageReading> usage = new()
        {
            [a.Id] = new(now, [new(100, reset)]),
            [b.Id] = new(now, [new(1, null)]),
            [c.Id] = new(now, [new(2, null)])
        };

        Check(rules.Load() == null && store.Value == null, $"{provider} initially off");
        try { rules.Enable(null, a.Id, [c.Id, b.Id], profiles, defaults); throw new Exception(); }
        catch (InvalidOperationException) { Check(store.Value == null, "enable requires primary"); }
        defaults.Set(a.Home);
        rules.Enable(null, a.Id, [c.Id, b.Id], profiles, defaults);
        var rule = rules.Load()!;
        var next = rule.Evaluate(provider, usage, now);
        store.Value = new("external");
        Check(!rules.Commit(rule, next, profiles, defaults, _ => true) && store.Value.Text == "external"
            && rules.Load() is { Active: null, DefaultChanged: true }, "outside edit protected");
        store.Value = new(a.Home);
        Check(!rules.Commit(rule, next, profiles, defaults, _ => true) && defaults.Uses(a),
            "restoring old value cannot resume disabled rule");
        rules.Enable(rules.Load()!.Revision, a.Id, [c.Id, b.Id], profiles, defaults);
        var replacement = rules.Load()!;
        store.Value = new("external");
        Check(!rules.Commit(rule, next, profiles, defaults, _ => true) &&
            rules.Load()!.Revision == replacement.Revision, "stale probe leaves replacement enabled");
        try { defaults.Restore(rules.Disable); throw new Exception(); }
        catch (InvalidOperationException) { Check(rules.Load()!.Active == a.Id, "invalid restore leaves rule enabled"); }
        Check(!rules.CheckDefault(replacement, a, defaults) && rules.Load() is { Active: null, DefaultChanged: true },
            "initial mismatch disables persistently");
        store.Value = new(a.Home);
        rules.Enable(rules.Load()!.Revision, a.Id, [c.Id, b.Id], profiles, defaults);
        rule = rules.Load()!;
        next = rule.Evaluate(provider, usage, now);
        try { rules.Commit(rule, next, profiles, defaults, _ => false); throw new Exception(); }
        catch (DirectoryNotFoundException) { Check(defaults.Uses(a), "missing target home protected"); }
        Check(!rules.Commit(rule, next, profiles, defaults, _ =>
        {
            store.Value = new("changed during commit");
            return true;
        }) && store.Value.Text == "changed during commit" && rules.Load() is { Active: null, DefaultChanged: true },
            "last write check disables without overwriting external edit");
        store.Value = new(a.Home);
        rules.Enable(rules.Load()!.Revision, a.Id, [c.Id, b.Id], profiles, defaults);
        rule = rules.Load()!;
        next = rule.Evaluate(provider, usage, now);
        store.Fail = true;
        try { rules.Commit(rule, next, profiles, defaults, _ => true); throw new Exception(); }
        catch (IOException) { Check(rules.Load()!.Active == a.Id, "rollback on write failure"); }
        store.Fail = false;
        rule = rules.Load()!;
        store.FailSaveIn = 2;
        try { rules.Commit(rule, rule.Evaluate(provider, usage, now), profiles, defaults, _ => true); throw new Exception(); }
        catch (IOException) { Check(defaults.Uses(c), "priority and retry"); }
        Check(defaults.FinishPending(c) && !defaults.FinishPending(c), "finalization recovered once");
        rules = new AutoRules(root.FullName, provider);
        rule = rules.Load()!;
        Check(rule.PrimaryReset == reset && rule.LastSwitch == now, "restart retains reset and cooldown");
        var extra = new Profile(Guid.NewGuid(), "other", provider);
        Check(new[] { extra, b, c, a }.OrderBy(p => rule.Priority(p.Id)).SequenceEqual([a, c, b, extra]),
            "primary, saved fallbacks, then nonparticipants");
        rules.MoveFallback(rule.Revision, b.Id, c.Id, profiles);
        var moved = new AutoRules(root.FullName, provider).Load()!;
        Check(moved.Fallbacks.SequenceEqual([b.Id, c.Id]) && moved.Revision != rule.Revision &&
            moved == (rule with { Revision = moved.Revision, Fallbacks = moved.Fallbacks }) && defaults.Uses(c),
            "move persists without changing active fallback, reset or cooldown");
        try { rules.MoveFallback(rule.Revision, c.Id, b.Id, profiles); throw new Exception(); }
        catch (InvalidOperationException) { Check(rules.Load()!.Revision == moved.Revision, "reject stale move"); }
        try { rules.MoveFallback(moved.Revision, a.Id, b.Id, profiles); throw new Exception(); }
        catch (InvalidOperationException) { Check(rules.Load()!.Revision == moved.Revision, "reject moving primary"); }
        rules.MoveFallback(moved.Revision, b.Id, c.Id, profiles);
        rule = rules.Load()!;
        usage[c.Id] = new(now, [new(100, reset)]);
        Check(rule.Evaluate(provider, usage, now.AddMinutes(2)) == rule, "cooldown");
        Check(rules.Commit(rule, rule.Evaluate(provider, usage, now.AddMinutes(3)), profiles, defaults, _ => true)
            && defaults.Uses(b), "rotate fallback");
        rule = rules.Load()!;
        usage.Clear();
        var later = reset.AddMinutes(1);
        Check(rule.Evaluate(provider, usage, later) == rule, "missing usage blocks timed return");
        usage[a.Id] = new(now, [new(100, reset)]);
        Check(rule.Evaluate(provider, usage, reset.AddSeconds(59)) == rule, "respect reset grace");
        Check((rule.Evaluate(provider, usage, later).Active == a.Id) == (provider == Provider.Claude),
            "idle return is provider specific");
        foreach (var conflict in new UsageWindow[] { new(100, null), new(100, reset.AddSeconds(1)),
            new(100, later.AddHours(1)), new(double.NaN, null) })
        {
            usage[a.Id] = new(now, [new(100, reset), conflict]);
            Check(rule.Evaluate(provider, usage, later) == rule, "conflicting historical window vetoes return");
        }
        usage[a.Id] = new(now, [new(1, null)]);
        Check(rule.Evaluate(provider, usage, later) == rule, "stale capacity cannot confirm reset");
        usage[a.Id] = new(later, [new(0, null)]);
        next = rule.Evaluate(provider, usage, later);
        Check(rules.Commit(rule, next, profiles, defaults, _ => true) && defaults.Uses(a)
            && rules.Load()!.PrimaryReset == null, "return after grace");
        rule = rules.Load()!;
        var secondSession = new AutoRules(root.FullName, provider);
        secondSession.Disable();
        rules.MoveFallback(rules.Load()!.Revision, b.Id, c.Id, profiles);
        Check(rules.Load() is { Active: null } off && off.Fallbacks.SequenceEqual([b.Id, c.Id]),
            "reorder keeps disabled rule off");
        Check(!rules.Commit(rule, rule with { Active = b.Id }, profiles, defaults, _ => true) && defaults.Uses(a),
            "disable rejects in-flight probe");
        defaults.Restore();
        Check(store.Value == null && rules.Load()!.Active == null, "original restored");
    }
}
finally { root.Delete(true); }

sealed class MemoryStore : IHomeStore
{
    public HomeValue? Value;
    public bool Fail;
    public int FailSaveIn;
    private SwitchState? backup;
    public HomeValue? Read() => Value;
    public void Write(HomeValue? value) => Value = Fail ? throw new IOException() : value;
    public SwitchState? Load() => backup;
    public void Save(SwitchState? state)
    {
        if (--FailSaveIn == 0) throw new IOException();
        backup = state;
    }
}
