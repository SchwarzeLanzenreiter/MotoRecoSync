using System.Text.Json;

namespace MotoRecoSync.Core;

public sealed class DatRecord
{
    /// <summary>relative to the save folder</summary>
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Bytes { get; set; }
    public string Day { get; set; } = "";
    public string Pico { get; set; } = "";
    public string Name { get; set; } = "";
    public long At { get; set; }
}

public sealed class PackageRecord
{
    /// <summary>the package's folder, relative to the save folder</summary>
    public string Path { get; set; } = "";
    public long Bytes { get; set; }
    public string Day { get; set; } = "";
    public long At { get; set; }
    /// <summary>file (relative to the package folder) -> SHA-256</summary>
    public Dictionary<string, string> Files { get; set; } = new();
}

public sealed record DaySummary(string Day, string Source, int Dat, int Phone, long Bytes);

/// <summary>
/// .motorecosync/state.json in the save folder: where the last sync stopped and what each file was (SHA-256). No token, nothing secret.
/// </summary>
public sealed class SyncState
{
    private static readonly JsonSerializerOptions Opt = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public int Version { get; set; } = 1;
    public string? Server { get; set; }
    public long RidesAfter { get; set; }
    public long PackagesAfter { get; set; }
    /// <summary>ride ("chip.log.nonce") -> the .dat saved for it</summary>
    public Dictionary<string, DatRecord> Rides { get; set; } = new();
    public Dictionary<string, PackageRecord> Packages { get; set; } = new();
    /// <summary>chip id -> the folder of that Pico (fixed at the first sync, so a rename on the site does not split the folder)</summary>
    public Dictionary<string, string> Picos { get; set; } = new();

    public static string PathIn(string root) => System.IO.Path.Combine(root, ".motorecosync", "state.json");

    public static SyncState Load(string root)
    {
        var p = PathIn(root);
        if (!File.Exists(p)) return new SyncState();
        try
        {
            return JsonSerializer.Deserialize<SyncState>(File.ReadAllText(p), Opt) ?? new SyncState();
        }
        catch (JsonException)
        {
            // a damaged state is set aside, not trusted: the files themselves are not touched
            File.Move(p, p + $".damaged-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
            return new SyncState();
        }
    }

    public void Save(string root)
    {
        var p = PathIn(root);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opt));
        File.Move(tmp, p, overwrite: true);
    }

    /// <summary>by day (newest first) and where it came from (a Pico's folder name, or "スマホ")</summary>
    public List<DaySummary> Days(string phoneLabel = "スマホ")
    {
        var map = new Dictionary<(string, string), (int Dat, int Phone, long Bytes)>();
        foreach (var d in Rides.Values)
        {
            var k = (d.Day, d.Pico);
            map.TryGetValue(k, out var v);
            map[k] = (v.Dat + 1, v.Phone, v.Bytes + d.Bytes);
        }
        foreach (var p in Packages.Values)
        {
            var k = (p.Day, phoneLabel);
            map.TryGetValue(k, out var v);
            map[k] = (v.Dat, v.Phone + 1, v.Bytes + p.Bytes);
        }
        return map.Select(kv => new DaySummary(kv.Key.Item1, kv.Key.Item2, kv.Value.Dat, kv.Value.Phone, kv.Value.Bytes))
            .OrderByDescending(x => x.Day, StringComparer.Ordinal).ThenBy(x => x.Source, StringComparer.CurrentCulture).ToList();
    }
}
