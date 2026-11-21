using System.Text.Json;
using System.Text.RegularExpressions;

namespace MotoRecoSync.Core;

/// <summary>where the token is kept (the app uses DPAPI; tests use memory)</summary>
public interface ITokenStore
{
    string? Load();
    void Save(string token);
    void Clear();
}

public sealed class MemoryTokenStore : ITokenStore
{
    private string? _t;
    public string? Load() => _t;
    public void Save(string token) => _t = token;
    public void Clear() => _t = null;
}

/// <summary>what the app remembers besides the token: nothing secret (%LOCALAPPDATA%\MotoRecoSync\settings.json)</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Opt = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public string? SaveDir { get; set; }
    public string? UserName { get; set; }

    /// <summary>%LOCALAPPDATA%\MotoRecoSync, or MOTORECOSYNC_DATA (tests)</summary>
    public static string DataDir()
    {
        var o = Environment.GetEnvironmentVariable("MOTORECOSYNC_DATA");
        if (!string.IsNullOrWhiteSpace(o)) return Path.GetFullPath(o);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MotoRecoSync");
    }

    public static string DefaultSaveDir() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MotoReco");

    public static AppSettings Load(string dataDir)
    {
        var p = Path.Combine(dataDir, "settings.json");
        try
        {
            return File.Exists(p) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(p), Opt) ?? new() : new();
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return new();
        }
    }

    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var p = Path.Combine(dataDir, "settings.json");
        File.WriteAllText(p + ".tmp", JsonSerializer.Serialize(this, Opt));
        File.Move(p + ".tmp", p, overwrite: true);
    }
}

/// <summary>"is there a newer MotoRecoSync": GitHub's latest release. It only tells; nothing is downloaded or run.</summary>
public static partial class UpdateCheck
{
    public const string LatestUrl = "https://api.github.com/repos/SchwarzeLanzenreiter/MotoRecoSync/releases/latest";
    private const string PagePrefix = "https://github.com/SchwarzeLanzenreiter/MotoRecoSync/";

    public sealed record Newer(string Version, string Url);

    [GeneratedRegex(@"^v?(\d+(\.\d+){1,3})")]
    private static partial Regex TagRe();

    public static Newer? Parse(string json, Version current)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var tag = d.RootElement.GetProperty("tag_name").GetString() ?? "";
            var url = d.RootElement.GetProperty("html_url").GetString() ?? "";
            var m = TagRe().Match(tag);
            if (!m.Success || !Version.TryParse(m.Groups[1].Value, out var v)) return null;
            // only our own release page is ever opened
            if (!url.StartsWith(PagePrefix, StringComparison.Ordinal)) return null;
            return v > current ? new Newer(m.Groups[1].Value, url) : null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>any failure (offline, rate limit, no release yet) is "no news"</summary>
    public static async Task<Newer?> CheckAsync(Version current, HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("MotoRecoSync");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            return Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false), current);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }
}
