using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MotoRecoSync.Core;

/// <summary>where files go: the day (the site's rule: Asia/Tokyo, a day runs 04:00 to 04:00), and names that are safe on Windows</summary>
public static partial class Layout
{
    public const int DayStartHour = 4;
    public const int TzOffsetMinutes = 9 * 60;

    [GeneratedRegex(@"^(\d{4})(\d{2})(\d{2})_(\d{2})(\d{2})(\d{2})")]
    private static partial Regex LogNameRe();

    /// <summary>a Pico log name (20261109_091500) is the Pico's local wall clock</summary>
    public static DateTime? WallOfLog(string? name)
    {
        var m = LogNameRe().Match(name ?? "");
        if (!m.Success) return null;
        try
        {
            return new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
                int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), int.Parse(m.Groups[6].Value), DateTimeKind.Unspecified);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>a real instant (unix ms) as the wall clock of Tokyo</summary>
    public static DateTime? WallOfUnixMs(long? ms)
    {
        if (ms is null or <= 0 or > 4_102_444_800_000L) return null;
        return DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).UtcDateTime.AddMinutes(TzOffsetMinutes), DateTimeKind.Unspecified);
    }

    /// <summary>the display day of a wall clock time: before 04:00 belongs to the day before. "yyyy-MM-dd"</summary>
    public static string DayOf(DateTime wall) => wall.AddHours(-DayStartHour).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>"2026-11-09" -> "2026\1109"</summary>
    public static string DayFolder(string day) => Path.Combine(day[..4], day[5..7] + day[8..10]);

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>one folder or file name that Windows accepts (never a path)</summary>
    public static string SafeName(string? s, string fallback, int max = 80)
    {
        var sb = new StringBuilder();
        foreach (var ch in (s ?? "").Normalize(NormalizationForm.FormC))
        {
            if (ch < 0x20 || ch == 0x7F || "<>:\"/\\|?*".IndexOf(ch) >= 0) sb.Append('_');
            else sb.Append(ch);
        }
        var r = sb.ToString().Trim().TrimEnd('.', ' ');
        if (r.Length > max) r = r[..max].TrimEnd('.', ' ');
        if (r.Length == 0 || r == "." || r == "..") return fallback;
        var stem = r.Split('.')[0];
        if (Reserved.Contains(stem)) r = "_" + r;
        return r;
    }

    /// <summary>a package file path from the server ("events/123_marker/event.json"): relative, plain segments only, else null</summary>
    public static string? SafeRelPath(string? p)
    {
        if (string.IsNullOrEmpty(p) || p.Length > 200) return null;
        var parts = p.Split('/');
        foreach (var seg in parts)
            if (!SegRe().IsMatch(seg) || seg == "." || seg == "..") return null;
        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex SegRe();

    /// <summary>"name.ext" -> "name (2).ext": the number goes before the first dot</summary>
    public static string WithNumber(string fileName, int n)
    {
        int dot = fileName.IndexOf('.');
        return dot <= 0 ? $"{fileName} ({n})" : $"{fileName[..dot]} ({n}){fileName[dot..]}";
    }
}
