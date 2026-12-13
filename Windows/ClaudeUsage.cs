using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mobius;

// Recording is a separate opt-in. Turning off automatic switching leaves the
// status line active until Remove is called. Removal leaves the last snapshot.
internal static class ClaudeUsage
{
    private const string CacheName = "mobius-claude-usage.json";
    private const int SettingsLimit = 1024 * 1024;

    public static void Install(Profile profile) => Configure(profile, install: true);
    public static void Remove(Profile profile) => Configure(profile, install: false);

    public static bool IsInstalled(Profile profile)
    {
        if (profile.Provider != Provider.Claude) return false;
        var settings = Load(Path.Combine(profile.Home, "settings.json"), SettingsLimit);
        return settings != null && JsonNode.DeepEquals(settings["statusLine"], StatusLine(profile));
    }

    private static void Configure(Profile profile, bool install)
    {
        if (profile.Provider != Provider.Claude)
            throw new ArgumentException("Select a Claude profile.", nameof(profile));

        string path = Path.Combine(profile.Home, "settings.json");
        var original = Load(path, SettingsLimit);
        var settings = original?.DeepClone().AsObject() ?? new JsonObject();
        var line = StatusLine(profile);
        if (JsonNode.DeepEquals(settings["statusLine"], line))
        {
            if (install) return;
            settings.Remove("statusLine");
        }
        else
        {
            if (!install) return;
            if (settings.Any(p => p.Key.Equals("statusLine", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"A custom statusLine exists in {path}. Back it up and remove it before installing Mobius usage recording.");
            settings.Add("statusLine", line);
        }

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(settings, new JsonSerializerOptions { WriteIndented = true });
        if (json.Length > SettingsLimit) throw new InvalidDataException("Claude settings would exceed 1 MiB.");
        Directory.CreateDirectory(profile.Home);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, json);
            if (!JsonNode.DeepEquals(original, Load(path, SettingsLimit)))
                throw new IOException("Claude settings changed during configuration. Please retry.");
            if (original == null) File.Move(temp, path);
            else File.Replace(temp, path, null);
        }
        finally { File.Delete(temp); }
    }

    private static JsonObject? Load(string path, int limit)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > limit) throw new InvalidDataException($"File too large: {path}");
            byte[] bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            ReadOnlySpan<byte> json = bytes;
            if (json.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
            return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
                as JsonObject ?? throw new JsonException($"Expected a JSON object in {path}.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // ObservedAt is the status line invocation time, not an API response time.
    // A missing reset stays unknown. Callers decide how old a sample may be.
    public static UsageReading? Read(Profile profile) =>
        profile.Provider == Provider.Claude ? ReadCache(Path.Combine(profile.Home, CacheName)) : null;

    internal static UsageReading? ReadCache(string path)
    {
        try
        {
            var data = Load(path, 4096);
            var now = DateTimeOffset.UtcNow;
            if (data?["observed_at"] is not JsonValue stamp || !stamp.TryGetValue<DateTimeOffset>(out var observed)
                || observed.Offset != TimeSpan.Zero || observed > now) return null;

            List<UsageWindow> windows = [];
            foreach (string key in new[] { "five_hour", "seven_day" })
            {
                if (!data.ContainsKey(key)) continue;
                if (data[key] is not JsonObject window || window["used_percentage"] is not JsonValue value
                    || !value.TryGetValue<double>(out var used) || !(used >= 0 && used <= 100)) return null;
                DateTimeOffset? reset = null;
                if (window.TryGetPropertyValue("resets_at", out var node))
                {
                    if (node is not JsonValue number || !number.TryGetValue<long>(out var seconds)
                        || seconds is < 0 or > 253402300799) return null;
                    reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
                }
                windows.Add(new UsageWindow(used, reset, key == "five_hour" ? "5h" : "Weekly"));
            }
            return windows.Count == 0 ? null : new UsageReading(observed, windows);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    // Only a fixed command and a base64 argument cross Git Bash or PowerShell.
    // Encode the path separately so no profile directory text becomes script syntax.
    private static JsonObject StatusLine(Profile profile)
    {
        string path = Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.Combine(profile.Home, CacheName)));
        string script = $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $display = 'Claude'
            try {
                $buf = New-Object char[] 262145
                $n = [Console]::In.ReadBlock($buf,0,$buf.Length)
                if ($n -ge $buf.Length) { return }
                $doc = ConvertFrom-Json -InputObject ([string]::new($buf,0,$n))
                if ($doc -isnot [pscustomobject] -or !$doc.PSObject.Properties['rate_limits']) { return }
                $now = [DateTimeOffset]::UtcNow
                $sample = @{ observed_at = $now.UtcDateTime.ToString('o') }
                foreach ($key in 'five_hour','seven_day') {
                    if ($doc.rate_limits -isnot [pscustomobject]) { break }
                    if (!$doc.rate_limits.PSObject.Properties[$key]) { continue }
                    $w = $doc.rate_limits.$key
                    if ($w -isnot [pscustomobject]) { $sample = $null; break }
                    $p = $w.used_percentage
                    if ($p -isnot [int] -and $p -isnot [long] -and $p -isnot [double] -and $p -isnot [decimal]) { $sample = $null; break }
                    if (!($p -ge 0 -and $p -le 100)) { $sample = $null; break }
                    $item = @{ used_percentage = $p }
                    $r = $w.resets_at
                    if ($w.PSObject.Properties['resets_at']) {
                        if ($r -isnot [int] -and $r -isnot [long]) { $sample = $null; break }
                        if ($r -lt 0 -or $r -gt 253402300799) { $sample = $null; break }
                        $item.resets_at = $r
                    }
                    $sample[$key] = $item
                    $label = if ($key -eq 'five_hour') {'5h'} else {'7d'}
                    $display += " | $label $p% used"
                }
                if ($null -eq $sample) {
                    $sample = @{ observed_at = $now.UtcDateTime.ToString('o') }
                    $display = 'Claude'
                }
                $path = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{path}}'))
                $tmp = $path + '.' + [Guid]::NewGuid().ToString('N')
                try {
                    [IO.File]::WriteAllText($tmp, (ConvertTo-Json $sample -Compress))
                    if ([IO.File]::Exists($path)) {
                        [IO.File]::Replace($tmp,$path,[System.Management.Automation.Language.NullString]::Value)
                    } else { [IO.File]::Move($tmp,$path) }
                } finally { [IO.File]::Delete($tmp) }
            } catch { } finally { [Console]::WriteLine($display) }
            """;
        return new JsonObject
        {
            ["type"] = "command",
            ["command"] = "powershell.exe -NoProfile -NonInteractive -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ReplaceLineEndings("\n")))
        };
    }
}
