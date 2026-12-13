using System.Security.Cryptography;
using System.Text.Json;
using Mobius;

int count = 0;
void Check(bool ok)
{
    count++;
    if (!ok) throw new Exception($"Check {count} failed.");
}
void Reject(Action action)
{
    try { action(); }
    catch (InvalidDataException) { Check(true); return; }
    throw new Exception("Expected verification to fail.");
}

var current = new Version(0, 1, 0);
foreach (var bad in new[] { "v1.0.0", "windows-v01.1.2", "windows-v0.1", "windows-v1.0.2.1",
    "windows-v0.2.0-beta", "windows-v65535.0.0", "windows-v1.0.0\n", "Windows-v1.2.3" })
    Check(WindowsRelease.ParseTag(bad) == null);
Check(WindowsRelease.ParseTag("windows-v0.1.0") == current);

byte[] bytes = [1, 2, 3];
var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
object Item(string version, bool draft = false, bool pre = false, string? hash = null,
    string name = WindowsRelease.Asset, int size = 3, string? url = null) => new
{
    tag_name = "windows-v" + version, draft, prerelease = pre,
    assets = new[] { new { name, size, state = "uploaded", digest = hash ?? digest,
        browser_download_url = url ?? $"{WindowsRelease.Releases}/download/windows-v{version}/{name}" } }
};
WindowsRelease? Pick(params object[] items) => WindowsRelease.Select(JsonSerializer.SerializeToElement(items).EnumerateArray(), current);
Check(Pick() == null);
Check(Pick(Item("0.1.0"), Item("0.0.9"), Item("2.0.0", draft: true), Item("3.0.0", pre: true)) == null);
var release = Pick(Item("0.9.0"), Item("0.10.0"), Item("0.2.1"))!;
Check(release.Version == new Version(0, 10, 0));
Reject(() => Pick(Item("0.3.0", hash: "")));
Reject(() => Pick(Item("0.3.0", hash: "sha256:" + new string('g', 64))));
Reject(() => Pick(Item("0.3.0", size: 0)));
Reject(() => Pick(Item("0.3.0", size: int.MaxValue)));
Reject(() => Pick(Item("0.3.0", name: "other.exe")));
Reject(() => Pick(Item("0.3.0", url: "https://example.org/evil")));
Reject(() => Pick(new { tag_name = "windows-v1.0.0", draft = false, prerelease = false,
    assets = new[] { new { name = WindowsRelease.Asset } } }));

var path = Path.GetTempFileName();
try
{
    using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    file.Write(bytes);
    release.Verify(file);
    file.Position = 1;
    file.WriteByte(42);
    Reject(() => release.Verify(file));
    file.SetLength(2);
    Reject(() => release.Verify(file));
}
finally { File.Delete(path); }

Check(WindowsRelease.AllowedRedirect(new Uri("https://release-assets.githubusercontent.com/a")));
foreach (var bad in new[] { "http://objects.githubusercontent.com/", "https://objects.githubusercontent.com.evil.com/",
    "https://example.com/", "https://objects.githubusercontent.com:4433/", "https://a@objects.githubusercontent.com/" })
    Check(!WindowsRelease.AllowedRedirect(new Uri(bad)));
Check(!PortableUpdate.CanInstall);
Check(!PortableUpdate.Eligible("Mobius.exe", false, false));
Check(!PortableUpdate.Eligible("Mobius.exe", true, true));
Check(!PortableUpdate.Eligible("other.exe", true, false));
Check(PortableUpdate.Eligible("Mobius.exe", true, false));
Check(PortableUpdate.Eligible(WindowsRelease.Asset, true, false));
Console.WriteLine($"{count} Windows update checks passed.");
