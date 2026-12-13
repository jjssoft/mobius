namespace Mobius;

internal sealed record Gauge(string Label, double Used, string Reset)
{
    public string Percent => $"{Math.Floor(Used)}%";

    public static Gauge From(UsageWindow window, DateTimeOffset now)
    {
        var time = window.ResetsAt - now;
        string remaining = time switch
        {
            null => "Reset unknown",
            { Days: > 0 } t => $"Resets in {t.Days}d {t.Hours}h",
            { Hours: > 0 } t => $"Resets in {t.Hours}h {t.Minutes}m",
            { } t => $"Resets in {Math.Ceiling(t.TotalMinutes)}m"
        };
        return new(window.Label, window.UsedPercent, remaining);
    }
}

internal sealed record AccountCard(Profile Profile, bool Active, bool Primary, string Detail, Gauge[] Rows)
{
    public int Height => Rows.Length == 0 ? 84 : 62 + 18 * Rows.Length;
    public string Hint => Profile.Provider == Provider.Claude
        ? "Automatic switching → Install recorder. Run Claude."
        : Detail == "Checking usage…" ? "Reading this profile’s limits."
        : "Check CLI and sign-in, then choose Refresh Usage.";

    public static AccountCard Create(Profile profile, bool active, bool primary, UsageReading? sample, string? status = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (sample == null) return new(profile, active, primary, status ?? "Usage unavailable", []);
        if (!CodexPolls.Fresh(sample, now))
            return new(profile, active, primary, status == "Checking usage…" ? status : "Usage out of date", []);
        string detail = $"Usage at {sample.ObservedAt.LocalDateTime:t}";
        return new(profile, active, primary, status == null ? detail : $"{detail} · {status}",
            sample.Windows.Select(w => Gauge.From(w, now)).ToArray());
    }
}

internal sealed record AccountGroup(Provider Kind, AutoRule? Rule, string Status, bool Restore, AccountCard[] Cards)
{
    public bool Enabled => Rule?.Active != null;
    public int CardsHeight => Cards.Sum(c => c.Height + 6);

    public static AccountGroup Load(Provider kind, List<Profile> profiles, AutoSwitchController automation)
    {
        var pool = profiles.Where(p => p.Provider == kind).ToArray();
        (Profile? Active, string Label, bool CanRestore) status;
        try { status = WindowsDefaults.For(kind).Status(pool); }
        catch { status = (null, "Cannot read Windows default", false); }
        AutoRule? rule;
        try { rule = AutoSwitchController.Rules(kind).Load(); }
        catch { rule = null; }
        var cards = pool.OrderBy(p => rule?.Priority(p.Id))
            .Select(p =>
            {
                var usage = automation.Usage(p);
                return AccountCard.Create(p, p == status.Active, p.Id == rule?.Primary, usage.Reading, usage.Status);
            }).ToArray();
        return new(kind, rule, status.Label, status.CanRestore, cards);
    }
}

internal sealed record PopoverData(List<Profile> Profiles, AccountGroup[] Groups)
{
    // Controller ticks also fire when no rule is enabled. Keep focused buttons
    // alive unless something displayed (or a rule revision) actually changed.
    public bool SameView(PopoverData other) =>
        Profiles.SequenceEqual(other.Profiles) && Groups.Length == other.Groups.Length &&
        Groups.Zip(other.Groups).All(pair =>
        {
            var (a, b) = pair;
            return a.Kind == b.Kind && a.Rule?.Revision == b.Rule?.Revision &&
                a.Status == b.Status && a.Restore == b.Restore && a.Cards.Length == b.Cards.Length &&
                a.Cards.Zip(b.Cards).All(cards =>
                    cards.First with { Rows = cards.Second.Rows } == cards.Second &&
                    cards.First.Rows.SequenceEqual(cards.Second.Rows));
        });

    public static PopoverData Load(AutoSwitchController automation)
    {
        var profiles = Profile.Load();
        automation.RefreshUsage(profiles);
        return new(profiles, Enum.GetValues<Provider>().Select(p => AccountGroup.Load(p, profiles, automation)).ToArray());
    }
}
