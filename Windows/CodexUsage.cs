using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Mobius;

internal static class CodexUsage
{
    public static async Task<CodexResult> ReadAsync(Profile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (profile.Provider != Provider.Codex || !Directory.Exists(profile.Home)) return new(null);
            string directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string? executable = Resolve();
            if (executable is null) return new(null, "Codex CLI not found on PATH");
            if (directory.Length == 0) return new(null);

            // Match Profile.Launch's single quoted expansion for npm shims. Keep
            // stdin/stdout as pipes all the way through cmd to the app server.
            bool shim = executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            var start = new ProcessStartInfo
            {
                FileName = shim ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : executable,
                Arguments = shim ? "/d /v:off /s /c \"\"%MOBIUS_CLI%\" app-server\"" : "app-server",
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false, true)
            };
            if (shim) start.Environment["MOBIUS_CLI"] = executable;
            start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
            start.Environment["CODEX_HOME"] = profile.Home;

            timeout.Token.ThrowIfCancellationRequested();
            using var server = Process.Start(start);
            if (server is null) return new(null);
            using var input = server.StandardInput;
            using var output = server.StandardOutput;
            using var error = server.StandardError;
            var drain = error.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            try
            {
                return await ProbeAsync(server, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                if (!server.HasExited) server.Kill(entireProcessTree: true);
                await drain.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or Win32Exception or UnauthorizedAccessException
            or InvalidOperationException or JsonException or ArgumentException or FormatException
            or TimeoutException or OperationCanceledException or AggregateException)
        {
            // A failed or incomplete probe provides no switching signal.
            cancellationToken.ThrowIfCancellationRequested();
            return new(null);
        }
    }

    private static string? Resolve()
    {
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string path = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path) || path[1] != ':' || path.Contains('"') ||
                path.Contains('\r') || path.Contains('\n')) continue;
            string folder = Path.GetFullPath(path);
            foreach (string name in new[] { "codex.exe", "codex.cmd" })
            {
                string candidate = Path.Combine(folder, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static async Task<CodexResult> ProbeAsync(Process server, CancellationToken token)
    {
        await RequestAsync(server, 1, """{"id":1,"method":"initialize","params":{"clientInfo":{"name":"mobius","title":"Mobius","version":"1.0"}}}""", token)
            .ConfigureAwait(false);
        await server.StandardInput.WriteLineAsync("""{"method":"initialized","params":{}}""".AsMemory(), token)
            .ConfigureAwait(false);
        var account = await RequestAsync(server, 2, """{"id":2,"method":"account/read","params":{"refreshToken":false}}""", token)
            .ConfigureAwait(false);
        if (!account.TryGetProperty("account", out var identity)) return new(null);
        if (identity.ValueKind == JsonValueKind.Null) return new(null, "Sign in to Codex", SignedOut: true);
        if (!identity.TryGetProperty("type", out var type) || type.GetString() != "chatgpt") return new(null);

        var result = await RequestAsync(server, 3, """{"id":3,"method":"account/rateLimits/read"}""", token)
            .ConfigureAwait(false);
        return new(ParseLimits(result));
    }

    private static async Task<JsonElement> RequestAsync(Process server, int id, string request, CancellationToken token)
    {
        await server.StandardInput.WriteLineAsync(request.AsMemory(), token).ConfigureAwait(false);
        while (await server.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is string line)
        {
            using var message = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = message.RootElement;
            if (root.TryGetProperty("error", out _)) throw new InvalidDataException();
            if (!root.TryGetProperty("id", out var responseId))
            {
                // Notifications may interleave with replies.
                if (root.TryGetProperty("method", out var method) && method.GetString() is not (null or "" or "error")
                    && !root.TryGetProperty("result", out _)) continue;
                throw new InvalidDataException();
            }
            if (responseId.GetInt32() != id || root.TryGetProperty("method", out _) ||
                !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException();
            return result.Clone();
        }
        throw new EndOfStreamException();
    }

    internal static UsageReading? ParseLimits(JsonElement result)
    {
        // The legacy snapshot may represent a different metered feature.
        JsonElement limits;
        if (result.TryGetProperty("rateLimitsByLimitId", out var buckets) && buckets.ValueKind != JsonValueKind.Null)
        {
            if (!buckets.TryGetProperty("codex", out limits)) return null;
        }
        else if (!result.TryGetProperty("rateLimits", out limits)) return null;
        if (limits.TryGetProperty("limitId", out var id) && id.GetString() is not (null or "codex")) return null;

        var windows = new List<UsageWindow>(2);
        foreach (string name in new[] { "primary", "secondary" })
        {
            if (!limits.TryGetProperty(name, out var window) || window.ValueKind == JsonValueKind.Null) continue;
            if (!window.TryGetProperty("usedPercent", out var used) ||
                !used.TryGetDouble(out double percent) || !double.IsFinite(percent) || percent is < 0 or > 100)
                return null;
            DateTimeOffset? reset = null;
            if (window.TryGetProperty("resetsAt", out var seconds) && seconds.ValueKind != JsonValueKind.Null)
            {
                if (!seconds.TryGetInt64(out long unix) || unix <= 0) return null;
                reset = DateTimeOffset.FromUnixTimeSeconds(unix);
            }
            string label = name == "primary" ? "Primary" : "Secondary";
            if (window.TryGetProperty("windowDurationMins", out var duration) &&
                duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out int minutes) && minutes > 0)
                label = minutes switch
                {
                    10080 => "Weekly",
                    _ when minutes % 1440 == 0 => $"{minutes / 1440}d",
                    _ when minutes % 60 == 0 => $"{minutes / 60}h",
                    _ => $"{minutes}m"
                };
            windows.Add(new UsageWindow(percent, reset, label));
        }
        return windows.Count == 0 ? null : new UsageReading(DateTimeOffset.UtcNow, windows);
    }
}
