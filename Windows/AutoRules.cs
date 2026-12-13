using System.Text.Json;

namespace Mobius;

internal sealed record AutoRule(Guid Revision, Guid Primary, Guid[] Fallbacks, Guid? Active,
    DateTimeOffset? LastSwitch = null, DateTimeOffset? PrimaryReset = null, bool DefaultChanged = false)
{
    public int Priority(Guid id)
    {
        if (id == Primary) return -1;
        int index = Array.IndexOf(Fallbacks, id);
        return index < 0 ? int.MaxValue : index;
    }

    public AutoRule Evaluate(Provider provider, IReadOnlyDictionary<Guid, UsageReading> samples, DateTimeOffset now)
    {
        var decision = AutoSwitchPolicy.Decide(provider, now, Primary, Active!.Value,
            Fallbacks, samples, PrimaryReset, LastSwitch);
        var active = decision.Target ?? Active;
        return this with
        {
            Active = active,
            PrimaryReset = active == Primary ? null : decision.PrimaryReset,
            LastSwitch = decision.Target.HasValue ? now : LastSwitch
        };
    }

    public Profile[] Resolve(Provider provider, IEnumerable<Profile> profiles)
    {
        var available = profiles.Where(p => p.Provider == provider).ToDictionary(p => p.Id);
        Guid[] ids = [Primary, .. Fallbacks];
        if (ids.Length < 2 || ids.Distinct().Count() != ids.Length ||
            !ids.Contains(Active ?? Primary) || !ids.All(available.ContainsKey))
            throw new InvalidOperationException("Choose a primary and at least one different fallback.");
        return ids.Select(id => available[id]).ToArray();
    }
}

// All read-modify-write operations run under WindowsDefaults.Lock. A revision
// also invalidates pending probes when the same profile is reselected.
internal sealed class AutoRules(string root, Provider provider)
{
    private readonly string file = Path.Combine(root, $"auto-{provider}.json");

    public AutoRule? Load()
    {
        try
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var rule = JsonSerializer.Deserialize<AutoRule>(stream);
            return rule is { Fallbacks: not null } && rule.Revision != Guid.Empty
                ? rule : throw new InvalidDataException();
        }
        catch (FileNotFoundException) { return null; }
    }

    private void Save(AutoRule rule)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(rule));
            File.Move(temp, file, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public void Disable()
    {
        AutoRule? rule;
        try { rule = Load(); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            File.Move(file, file + "." + Guid.NewGuid().ToString("N") + ".invalid");
            return;
        }
        if (rule != null && (rule.Active != null || rule.DefaultChanged))
            Save(rule with { Revision = Guid.NewGuid(), Active = null, PrimaryReset = null, DefaultChanged = false });
    }

    public void Enable(Guid? revision, Guid primary, Guid[] fallbacks, IEnumerable<Profile> profiles, WindowsDefaults defaults)
    {
        var old = Load();
        if (old?.Revision != revision)
            throw new InvalidOperationException("Rule changed. Reopen automatic switching.");
        var rule = new AutoRule(Guid.NewGuid(), primary, fallbacks, primary, old?.LastSwitch);
        if (!defaults.Uses(rule.Resolve(provider, profiles)[0]))
            throw new InvalidOperationException("Select the primary in Mobius, click Set as Windows default, then reopen and enable.");
        Save(rule);
    }

    public void MoveFallback(Guid revision, Guid source, Guid target, IEnumerable<Profile> profiles)
    {
        var rule = Load();
        if (rule == null || rule.Revision != revision)
            throw new InvalidOperationException("Rule changed. Refresh and try again.");
        rule.Resolve(provider, profiles);
        var order = rule.Fallbacks.ToList();
        int from = order.IndexOf(source), to = order.IndexOf(target);
        if (from < 0 || to < 0) throw new InvalidOperationException("Only configured fallbacks can move.");
        if (from == to) return;
        order.RemoveAt(from);
        order.Insert(to, source);
        Save(rule with { Revision = Guid.NewGuid(), Fallbacks = order.ToArray() });
    }

    public bool CheckDefault(AutoRule rule, Profile current, WindowsDefaults defaults)
    {
        if (Load()?.Revision != rule.Revision) return false;
        if (defaults.Uses(current)) return true;
        DisableForExternalChange(rule);
        return false;
    }

    private void DisableForExternalChange(AutoRule rule) =>
        Save(rule with { Revision = Guid.NewGuid(), Active = null, PrimaryReset = null, DefaultChanged = true });

    public bool Commit(AutoRule before, AutoRule after, IEnumerable<Profile> profiles, WindowsDefaults defaults,
        Func<string, bool> homeExists)
    {
        var candidates = before.Resolve(provider, profiles);
        var current = candidates.Single(p => p.Id == before.Active);
        if (!CheckDefault(before, current, defaults)) return false;
        if (before == after) return true;

        var target = candidates.Single(p => p.Id == after.Active);
        if (current != target && !homeExists(target.Home))
            throw new DirectoryNotFoundException($"Cannot access {target.Name}'s home. Restore the folder or update the rule.");
        // Persist intent first. An interruption with mismatched defaults
        // disables the rule on the next check.
        Save(after with { Revision = Guid.NewGuid() });
        if (current != target)
        {
            try { defaults.Set(target.Home, current); }
            catch (DefaultChangedException)
            {
                DisableForExternalChange(before);
                return false;
            }
            catch
            {
                if (defaults.Uses(current)) Save(before with { Revision = Guid.NewGuid() });
                else if (!defaults.Uses(target)) DisableForExternalChange(before);
                throw;
            }
        }
        return true;
    }
}
