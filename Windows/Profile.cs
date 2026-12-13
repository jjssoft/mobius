using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mobius;

[JsonConverter(typeof(JsonStringEnumConverter<Provider>))]
internal enum Provider { Claude, Codex }

internal sealed record Profile(Guid Id, string Name, [property: JsonRequired] Provider Provider)
{
    internal static readonly string Root = Path.Combine(RequiredFolder(
        Environment.SpecialFolder.LocalApplicationData), "Mobius");
    private static readonly string Index = Path.Combine(Root, "profiles.json");

    public override string ToString() => $"{Provider}   ·   {Name}";
    [JsonIgnore]
    public string Home => Path.Combine(Root, "profiles", Id.ToString("N"));

    public static List<Profile> Load()
    {
        Directory.CreateDirectory(Root);
        string json;
        try { json = File.ReadAllText(Index); }
        catch (FileNotFoundException) { return []; }

        var profiles = JsonSerializer.Deserialize<List<Profile>>(json);
        if (profiles is null || profiles.Any(p => p is null || p.Id == Guid.Empty ||
                string.IsNullOrWhiteSpace(p.Name) || !Enum.IsDefined(p.Provider)) ||
            profiles.Select(p => p.Id).Distinct().Count() != profiles.Count)
            throw new InvalidDataException("Invalid profile list.");
        return profiles;
    }

    public static void Save(List<Profile> previous, List<Profile> profiles)
    {
        using var guard = WindowsDefaults.Lock();
        if (!Load().SequenceEqual(previous))
            throw new InvalidOperationException("Profiles changed in another session. Reopen the window.");
        foreach (var removed in previous.Except(profiles))
            if (WindowsDefaults.For(removed.Provider).Uses(removed))
                throw new InvalidOperationException("Switch or restore the Windows default before removing this profile.");
        string temporary = Index + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, JsonSerializer.Serialize(profiles));
        File.Move(temporary, Index, overwrite: true);
    }

    public void Launch(bool login)
    {
        bool claude = Provider == Provider.Claude;
        string command = claude ? "claude" : "codex";
        string home = RequiredFolder(Environment.SpecialFolder.UserProfile);
        string executable = Resolve(command);
        string directory = Home;
        Directory.CreateDirectory(directory);

        // cmd supports npm shims. Expand the quoted path once, with AutoRun and
        // delayed expansion disabled. No profile text is parsed as command syntax.
        string arguments = login ? (claude ? " auth login" : " login") : "";
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/d /v:off /s /k \"\"%MOBIUS_CLI%\"" + arguments + "\"",
            WorkingDirectory = home,
            UseShellExecute = false
        };
        start.Environment["MOBIUS_CLI"] = executable;
        start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        start.Environment[WindowsDefaults.Variable(Provider)] = directory;
        using var terminal = Process.Start(start);
    }

    private static string RequiredFolder(Environment.SpecialFolder folder)
    {
        string path = Environment.GetFolderPath(folder);
        return path.Length > 0 ? path : throw new DirectoryNotFoundException($"Cannot locate {folder}.");
    }

    private static string Resolve(string command)
    {
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string path = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path) || path.Contains('"') || path.Contains('\r') ||
                path.Contains('\n') || path[1] != ':') continue;
            string folder = Path.GetFullPath(path);
            foreach (string extension in new[] { ".exe", ".cmd" })
            {
                string candidate = Path.Combine(folder, command + extension);
                if (File.Exists(candidate)) return candidate;
            }
        }
        throw new FileNotFoundException($"Install {command} or add its installation folder to PATH, then restart Mobius.");
    }
}
