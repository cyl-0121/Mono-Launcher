using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MonoLauncher.Core.Update;

public sealed class UpdateInfo
{
    public string Tag { get; init; } = "";
    public string Name { get; init; } = "";
    public string Body { get; init; } = "";
    public string HtmlUrl { get; init; } = "";

    /// <summary>Direct package URL. When the mirror reports it, the updater downloads from there.</summary>
    public string? DownloadUrl { get; init; }

    /// <summary>Where this info came from: mirror / github / cache.</summary>
    public string Source { get; init; } = "";

    public DateTimeOffset PublishedAt { get; init; }
    public bool IsNewer { get; init; }

    /// <summary>Set by the mirror when the release must be installed before the app can be used.</summary>
    public bool Mandatory { get; init; }
}

/// <summary>
/// Reads the latest GitHub release for the configured repository and compares it with the
/// running version. Results are cached so the home page can render instantly on next start.
///
/// The unauthenticated REST API is limited to 60 requests/hour per IP, which is easy to exhaust
/// (and does not reset on app restart), so the Atom feed is tried first: it needs no token and
/// has no such quota. The REST API is kept as a fallback.
/// </summary>
public sealed class UpdateService
{
    private static readonly Regex TagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex BlankLines = new(@"\n{3,}", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly AppPaths _paths;

    public UpdateService(HttpClient http, AppPaths paths)
    {
        _http = http;
        _paths = paths;
    }

    public string? Repository { get; set; }
    public string CurrentVersion { get; set; } = "1.0.5";

    /// <summary>Mirror site (may carry a share code). Checked first; GitHub is the fallback.</summary>
    public string? DownloadSiteUrl { get; set; }

    public string? LastError { get; private set; }

    private string CacheFile => Path.Combine(_paths.CacheDir, "update-cache.json");
    private string Repo => (Repository ?? "").Trim().Trim('/');

    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Repo) && string.IsNullOrWhiteSpace(DownloadSiteUrl))
            return LoadCache();
        LastError = null;

        // Hard budget: a dead mirror or a blocked GitHub must never freeze the update button for
        // minutes (the shared HttpClient allows 180 s). Anything cached is better than a hang.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        var token = budget.Token;

        // 1) Mirror site first: it is the primary channel and works from mainland China.
        var mirror = await TryMirrorAsync(token).ConfigureAwait(false);
        if (mirror is not null) return mirror;
        if (token.IsCancellationRequested)
        {
            LastError = "更新检查超时（网络太慢或被拦截）";
            return LoadCache();
        }

        // 2) GitHub Atom feed (no token, no quota).
        if (!string.IsNullOrWhiteSpace(Repo))
        {
            var atom = await TryAtomAsync(token).ConfigureAwait(false);
            if (atom is not null) return atom;
            if (token.IsCancellationRequested)
            {
                LastError = "更新检查超时（网络太慢或被拦截）";
                return LoadCache();
            }

            // 3) GitHub REST as the last network attempt.
            var api = await TryApiAsync(token).ConfigureAwait(false);
            if (api is not null) return api;
        }

        return LoadCache();
    }

    /// <summary>Reads {mirror}/releases.json (shared query string is preserved).</summary>
    private async Task<UpdateInfo?> TryMirrorAsync(CancellationToken ct)
    {
        var site = (DownloadSiteUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(site)) return null;
        try
        {
            var jsonUrl = BuildMirrorUrl("releases.json", site);
            if (jsonUrl is null) return null;

            using var request = new HttpRequestMessage(HttpMethod.Get, jsonUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", "MonoLauncher/1.0");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LastError = $"镜像站 HTTP {(int)response.StatusCode}";
                return null;
            }

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("latest", out var latest)) return null;

            string? Get(string name) =>
                latest.TryGetProperty(name, out var value) ? value.GetString() : null;

            var version = (Get("version") ?? "").Trim().TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(version)) return null;

            var download = Get("download");
            var downloadUrl = string.IsNullOrWhiteSpace(download)
                ? null
                : (Uri.TryCreate(download, UriKind.Absolute, out var abs) ? abs.ToString() : BuildMirrorUrl(download, site));

            var dateText = Get("date");
            var mandatory = latest.TryGetProperty("mandatory", out var mv) && mv.ValueKind == JsonValueKind.True;
            return await SaveAndBuildAsync(new UpdateInfo
            {
                Tag = "v" + version,
                Name = "MonoLauncher v" + version,
                Body = Get("notes") ?? "",
                HtmlUrl = site,
                DownloadUrl = downloadUrl,
                Source = "mirror",
                Mandatory = mandatory,
                PublishedAt = DateTimeOffset.TryParse(dateText, out var dt) ? dt : DateTimeOffset.Now,
                IsNewer = IsNewerVersion(version, CurrentVersion)
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LastError = "镜像站检查失败：" + ex.Message;
            return null;
        }
    }

    /// <summary>Joins a relative path onto the mirror URL, keeping its query (share code).</summary>
    private static string? BuildMirrorUrl(string relative, string site)
    {
        if (!Uri.TryCreate(site, UriKind.Absolute, out var uri)) return null;
        var basePart = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (basePart.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            basePart = basePart[..basePart.LastIndexOf('/')];
        return $"{basePart}/{relative.TrimStart('/')}{uri.Query}";
    }

    /// <summary>Reads https://github.com/{repo}/releases.atom — no token, no quota.</summary>
    private async Task<UpdateInfo?> TryAtomAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://github.com/{Repo}/releases.atom");
            request.Headers.TryAddWithoutValidation("User-Agent", "MonoLauncher/0.9");
            request.Headers.TryAddWithoutValidation("Accept", "application/atom+xml");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LastError = $"Atom feed HTTP {(int)response.StatusCode}";
                return null;
            }

            var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var doc = XDocument.Parse(xml);
            XNamespace ns = "http://www.w3.org/2005/Atom";
            var entry = doc.Root?.Element(ns + "entry");
            if (entry is null)
            {
                LastError = "Atom feed 中没有 release";
                return null;
            }

            var link = entry.Element(ns + "link")?.Attribute("href")?.Value ?? "";
            var tag = ExtractTag(link);
            var title = entry.Element(ns + "title")?.Value ?? tag;
            var updatedText = entry.Element(ns + "updated")?.Value;
            var html = entry.Element(ns + "content")?.Value ?? "";
            var body = ToPlainText(html);

            return await SaveAndBuildAsync(new UpdateInfo
            {
                Tag = tag,
                Name = string.IsNullOrWhiteSpace(title) ? tag : title,
                Body = body,
                HtmlUrl = link,
                PublishedAt = DateTimeOffset.TryParse(updatedText, out var dt) ? dt : DateTimeOffset.Now,
                IsNewer = IsNewerVersion(tag, CurrentVersion)
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LastError = "Atom feed 失败：" + ex.Message;
            return null;
        }
    }

    private async Task<UpdateInfo?> TryApiAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Repo}/releases/latest");
            request.Headers.TryAddWithoutValidation("User-Agent", "MonoLauncher/0.9");
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if ((int)response.StatusCode == 403 && errBody.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                    LastError = "GitHub API 限额已用完（未登录 60 次/小时），稍后会自动恢复";
                else
                    LastError = $"HTTP {(int)response.StatusCode}";
                return LoadCache();
            }

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var node = JsonNode.Parse(text);
            if (node is null) return LoadCache();

            var tag = node["tag_name"]?.GetValue<string>() ?? "";
            return await SaveAndBuildAsync(new UpdateInfo
            {
                Tag = tag,
                Name = node["name"]?.GetValue<string>() ?? tag,
                Body = node["body"]?.GetValue<string>() ?? "",
                HtmlUrl = node["html_url"]?.GetValue<string>() ?? "",
                PublishedAt = DateTimeOffset.TryParse(node["published_at"]?.GetValue<string>(), out var dt)
                    ? dt
                    : DateTimeOffset.Now,
                IsNewer = IsNewerVersion(tag, CurrentVersion)
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return LoadCache();
        }
    }

    private async Task<UpdateInfo> SaveAndBuildAsync(UpdateInfo info, CancellationToken ct)
    {
        Directory.CreateDirectory(_paths.CacheDir);
        await File.WriteAllTextAsync(CacheFile, JsonSerializer.Serialize(info), ct).ConfigureAwait(false);
        return info;
    }

    private static string ExtractTag(string link)
    {
        var marker = "/releases/tag/";
        var index = link.IndexOf(marker, StringComparison.Ordinal);
        return index < 0 ? "" : Uri.UnescapeDataString(link[(index + marker.Length)..].Trim('/'));
    }

    private static string ToPlainText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = TagRegex.Replace(html, "\n");
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("\r\n", "\n").Replace("\r", "\n");
        text = BlankLines.Replace(text, "\n\n");
        text = string.Join('\n', text.Split('\n').Select(l => l.Trim()).Where((l, i) => l.Length > 0 || i > 0));
        text = text.Trim();
        return text.Length <= 4000 ? text : text[..4000] + "\n…";
    }

    public UpdateInfo? LoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile)) return null;
            return JsonSerializer.Deserialize<UpdateInfo>(File.ReadAllText(CacheFile));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Compares "v1.2.3" / "1.2.3" style tags with the running version.</summary>
    public static bool IsNewerVersion(string tag, string current)
    {
        static int[] Parse(string s) =>
            s.TrimStart('v', 'V').Split('.', '-', '+')
                .Select(p => int.TryParse(p, out var n) ? n : 0)
                .Take(3).ToArray();

        var a = Parse(tag);
        var b = Parse(current);
        for (int i = 0; i < 3; i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }
}
