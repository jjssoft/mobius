using Microsoft.Win32;
using Mobius;
using System.Text.Json;

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    Console.WriteLine($"PASS {message}");
}

var store = new FakeStore();
var defaults = new WindowsDefaults(store);
const string a = @"C:\profiles\a", b = @"C:\profiles\b";
var expandable = new HomeValue(@"%USERPROFILE%\old", RegistryValueKind.ExpandString);
foreach (var original in new HomeValue?[] { null, new(@"D:\custom"), expandable, new("") })
{
    store.Value = original;
    defaults.Set(a);
    Check(store.Value == new HomeValue(a) && store.Load()?.Original == original, "set");
    defaults.Set(b);
    defaults.Set(b);
    Check(store.Value == new HomeValue(b), "switch and repeat");
    new WindowsDefaults(store).Restore();
    Check(store.Value == original && store.Load() == null, $"restore {original?.Kind.ToString() ?? "absent"}");
}

defaults.Set(a);
store.Value = expandable;
try { defaults.Restore(); throw new Exception("expected conflict"); }
catch (InvalidOperationException) { Check(store.Value == expandable, "external change protected"); }
defaults.Set(b);
store.Fail = true;
try { defaults.Set(a); throw new Exception("expected write failure"); }
catch (IOException) { Check(store.Value == new HomeValue(b), "failed switch"); }
store.Fail = false;
defaults.Set(a);
defaults.Restore();
Check(store.Value == expandable, "retry retains external original");

store.FailSaveIn = 1;
try { defaults.Set(a); throw new Exception("expected backup failure"); }
catch (IOException) { Check(store.Value == expandable && store.Load() == null, "backup failure leaves original"); }
defaults.Set(a);
store.FailSaveIn = 2;
try { defaults.Set(b); throw new Exception("expected finalization failure"); }
catch (IOException) { Check(store.Value == new HomeValue(b), "interrupted finalization"); }
defaults.Set(b);
Check(store.Load()?.Previous == null && store.Load()?.Original == expandable, "retry finalizes switch");
store.Value = new HomeValue(a);
try { defaults.Restore(); throw new Exception("expected conflict"); }
catch (InvalidOperationException) { Check(store.Value == new HomeValue(a), "external return to prior profile protected"); }

sealed class FakeStore : IHomeStore
{
    public HomeValue? Value;
    public bool Fail;
    public int FailSaveIn;
    private string? saved;
    public HomeValue? Read() => Value;
    public void Write(HomeValue? value) => Value = Fail ? throw new IOException() : value;
    public SwitchState? Load() => saved == null ? null : JsonSerializer.Deserialize<SwitchState>(saved);
    public void Save(SwitchState? state)
    {
        if (--FailSaveIn == 0) throw new IOException();
        saved = state == null ? null : JsonSerializer.Serialize(state);
    }
}
