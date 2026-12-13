using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mobius;

internal sealed record WindowsRelease(Version Version, long Size, string Sha256)
{
    internal const string Asset = "Mobius-windows-x64.exe";
    internal const string Releases = "https://github.com/jjssoft/mobius/releases";
    private const string Api = "https://api.github.com/repos/jjssoft/mobius/releases";
    private const long MaxSize = 512L * 1024 * 1024;
    internal static readonly Version Current = new(typeof(WindowsRelease).Assembly.GetName().Version!.ToString(3));
    internal string Page => $"{Releases}/tag/windows-v{Version}";
    private string Download => $"{Releases}/download/windows-v{Version}/{Asset}";

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static Version? ParseTag(string? tag)
    {
        if (tag is null || !Regex.IsMatch(tag, @"\Awindows-v(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z"))
            return null;
        return Version.TryParse(tag[9..], out var v) && Math.Max(v.Major, Math.Max(v.Minor, v.Build)) < 65535 ? v : null;
    }

    internal static WindowsRelease? Select(IEnumerable<JsonElement> items, Version current)
    {
        JsonElement best = default;
        foreach (var item in items)
        {
            if (item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean()) continue;
            if (ParseTag(item.GetProperty("tag_name").GetString()) is not { } v || v <= current) continue;
            current = v;
            best = item;
        }
        if (best.ValueKind == JsonValueKind.Undefined) return null;
        var assets = best.GetProperty("assets").EnumerateArray()
            .Where(a => a.GetProperty("name").GetString() == Asset).ToArray();
        if (assets.Length == 1)
        {
            var a = assets[0];
            if (a.TryGetProperty("digest", out var d) && d.GetString() is string hash &&
                Regex.IsMatch(hash, @"\Asha256:[a-fA-F0-9]{64}\z") &&
                a.GetProperty("size").TryGetInt64(out var size) && size is > 0 and <= MaxSize)
            {
                var release = new WindowsRelease(current, size, hash[7..]);
                if (a.GetProperty("browser_download_url").GetString() == release.Download &&
                    a.GetProperty("state").GetString() == "uploaded") return release;
            }
        }
        throw new InvalidDataException($"Windows {current} has no verifiable x64 download. Retry after publication.");
    }

    private static async Task<HttpResponseMessage> Get(Uri uri, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd($"Mobius-Windows/{Current}");
        return await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    internal static async Task<WindowsRelease?> Check(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var pages = new List<JsonElement>();
        for (int i = 1; i <= 3; i++)
        {
            using var response = await Get(new Uri($"{Api}?per_page=100&page={i}"), timeout.Token);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new InvalidOperationException("GitHub limited this request. Try again later.");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException($"GitHub returned HTTP {(int)response.StatusCode}. Try again later.");
            await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, timeout.Token);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            pages.AddRange(doc.RootElement.EnumerateArray().Select(x => x.Clone()));
            if (doc.RootElement.GetArrayLength() < 100) break;
        }
        return Select(pages, Current);
    }

    internal static bool AllowedRedirect(Uri url) => url.IsAbsoluteUri && url.Scheme == "https" &&
        url.IsDefaultPort && url.UserInfo == "" && url.Host is
            "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    internal async Task DownloadTo(FileStream output, IProgress<int> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var uri = new Uri(Download);
        for (int i = 0; i < 4; i++)
        {
            using var response = await Get(uri, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect or HttpStatusCode.MovedPermanently)
            {
                if (response.Headers.Location is not { } next || !AllowedRedirect(next)) break;
                uri = next;
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException($"Download failed (HTTP {(int)response.StatusCode}). Retry later.");
            if (response.Content.Headers.ContentLength is long length && length != Size)
                throw new InvalidDataException("Download size differs from GitHub metadata.");
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[81920];
            int previous = -1;
            while (true)
            {
                int count = await stream.ReadAsync(buffer, timeout.Token);
                if (count == 0) break;
                if (output.Position + count > Size) throw new InvalidDataException("Download exceeds expected size.");
                await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                int percent = (int)(output.Position * 100 / Size);
                if (percent != previous) progress.Report(previous = percent);
            }
            output.Flush(true);
            Verify(output);
            return;
        }
        throw new InvalidDataException("GitHub download redirect rejected.");
    }

    internal void Verify(Stream input)
    {
        input.Position = 0;
        if (input.Length != Size || !Convert.ToHexString(SHA256.HashData(input)).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Update size or SHA-256 verification failed. The update was blocked.");
    }
}
