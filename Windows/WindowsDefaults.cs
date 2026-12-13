using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mobius;

internal sealed record HomeValue([property: JsonRequired] string Text, [property: JsonRequired] RegistryValueKind Kind = RegistryValueKind.String);
internal sealed record SwitchState([property: JsonRequired] HomeValue? Original,
    [property: JsonRequired] string Target, string? Previous = null)
{
    public bool Owns(HomeValue? value) => value is { Kind: RegistryValueKind.String } &&
        (value.Text == Target || value.Text == Previous);
}

internal interface IHomeStore
{
    HomeValue? Read();
    void Write(HomeValue? value);
    SwitchState? Load();
    void Save(SwitchState? state);
}

internal sealed class DefaultChangedException(string message) : InvalidOperationException(message);

internal sealed class WindowsDefaults(IHomeStore store)
{
    public static string Variable(Provider provider) => provider switch
    {
        Provider.Claude => "CLAUDE_CONFIG_DIR",
        Provider.Codex => "CODEX_HOME",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    public static WindowsDefaults For(Provider provider) => new(new UserHomeStore(Variable(provider)));

    // Local session mutexes alone don't cover other interactive sessions of this user.
    public static FileStream Lock() => File.Open(Path.Combine(Profile.Root, "profiles.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static bool Matches(HomeValue? value, Profile profile)
    {
        if (value is null || value.Text.Length == 0) return false;
        var path = value.Kind == RegistryValueKind.ExpandString
            ? Environment.ExpandEnvironmentVariables(value.Text) : value.Text;
        return Path.IsPathFullyQualified(path) && string.Equals(Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(path)), profile.Home, StringComparison.OrdinalIgnoreCase);
    }

    public bool Uses(Profile profile) => Matches(store.Read(), profile);

    public bool FinishPending(Profile expected)
    {
        var state = store.Load();
        if (state?.Previous == null || state.Target != expected.Home ||
            store.Read() != new HomeValue(state.Target)) return false;
        store.Save(state with { Previous = null });
        return true;
    }

    public (Profile? Active, string Label, bool CanRestore) Status(IEnumerable<Profile> profiles)
    {
        var current = store.Read();
        var active = profiles.FirstOrDefault(p => Matches(current, p));
        var state = store.Load();
        bool managed = state?.Owns(current) == true;
        var label = active?.Name ?? (current is null ? "No user override" : "Custom path");
        if (state != null && !managed && current != state.Original) label += " (changed outside Mobius)";
        return (active, label, managed);
    }

    public void Set(string home, Profile? expected = null)
    {
        var current = store.Read();
        if (expected != null && !Matches(current, expected))
            throw new DefaultChangedException("The Windows default changed.");
        var state = store.Load();
        if (current == new HomeValue(home))
        {
            if (state?.Previous != null && state.Owns(current))
                store.Save(new SwitchState(state.Original, home));
            return;
        }
        bool managed = state?.Owns(current) == true;
        // Write ahead. If interrupted, either side of a managed switch still
        // leads back to the same original. An external edit starts a new chain.
        var next = new SwitchState(managed ? state!.Original : current, home, managed ? current!.Text : null);
        store.Save(next);
        try { Replace(current, new HomeValue(home)); }
        catch
        {
            // Disarm the proposed target if the write definitely didn't happen.
            if (store.Read() == current) store.Save(state);
            throw;
        }
        if (managed) store.Save(next with { Previous = null });
    }

    public void Restore(Action? beforeWrite = null)
    {
        var state = store.Load();
        var current = store.Read();
        if (state is null || !state.Owns(current))
            throw new InvalidOperationException("The user setting changed. It was left untouched.");
        beforeWrite?.Invoke();
        Replace(current, state.Original);
        store.Save(null);
    }

    private void Replace(HomeValue? expected, HomeValue? replacement)
    {
        if (store.Read() != expected)
            throw new DefaultChangedException("The user setting changed. Check the current default.");
        store.Write(replacement);
    }

    public static void Change(Provider provider, Profile? selected, Action disableAutomation)
    {
        using (Lock())
        {
            var defaults = For(provider);
            if (selected != null)
            {
                if (selected.Provider != provider || !Profile.Load().Contains(selected))
                    throw new InvalidOperationException("This profile is no longer available.");
                if (defaults.Uses(selected)) return;
                Directory.CreateDirectory(selected.Home);
            }
            bool disabled = false;
            void Disable()
            {
                disableAutomation();
                disabled = true;
            }
            try
            {
                if (selected is null) defaults.Restore(Disable);
                else
                {
                    Disable();
                    defaults.Set(selected.Home);
                }
            }
            catch (Exception error) when (disabled)
            {
                throw new InvalidOperationException("Automatic switching is off. " + error.Message, error);
            }
        }
        Notify();
    }

    public static void Notify()
    {
        // HWND_BROADCAST, WM_SETTINGCHANGE, SMTO_ABORTIFHUNG. Timeout per recipient.
        _ = SendMessageTimeoutW(0xffff, 0x1a, 0, "Environment", 2, 250, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint parameter,
        string section, uint flags, uint timeout, out nuint result);
}

internal sealed class UserHomeStore(string variable) : IHomeStore
{
    private const string Backup = @"Software\Jjssoft\Mobius\Defaults";

    public HomeValue? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        if (key is null || !key.GetValueNames().Contains(variable, StringComparer.OrdinalIgnoreCase)) return null;
        var kind = key.GetValueKind(variable);
        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString) ||
            key.GetValue(variable, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string text)
            throw new InvalidDataException($"Unsupported user setting for {variable}.");
        return new(text, kind);
    }

    public void Write(HomeValue? value)
    {
        using var key = Registry.CurrentUser.CreateSubKey("Environment");
        if (value is null) key.DeleteValue(variable);
        else key.SetValue(variable, value.Text, value.Kind);
    }

    public SwitchState? Load()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Backup);
        var raw = key?.GetValue(variable, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null) return null;
        if (raw is not string json || JsonSerializer.Deserialize<SwitchState>(json) is not { } state ||
            string.IsNullOrEmpty(state.Target) || state.Original is { Text: null } or
                { Kind: not (RegistryValueKind.String or RegistryValueKind.ExpandString) })
            throw new InvalidDataException($"Invalid backup for {variable}.");
        return state;
    }

    public void Save(SwitchState? state)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Backup);
        if (state is null) key.DeleteValue(variable);
        else key.SetValue(variable, JsonSerializer.Serialize(state), RegistryValueKind.String);
    }
}
