using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using MotoRecoSync.Core;

namespace MotoRecoSync;

/// <summary>the token, encrypted with DPAPI for this Windows user (CurrentUser), in %LOCALAPPDATA%\MotoRecoSync. One file per server.</summary>
public sealed class DpapiTokenStore : ITokenStore
{
    private readonly string _path;

    public DpapiTokenStore(string dataDir, string server)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server)))[..8].ToLowerInvariant();
        _path = Path.Combine(dataDir, $"token-{id}.bin");
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MotoRecoSync token v1");

    public string? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is CryptographicException or IOException)
        {
            return null; // another Windows user, or a damaged file: the same as "not logged in"
        }
    }

    public void Save(string token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllBytes(_path + ".tmp", ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
        File.Move(_path + ".tmp", _path, overwrite: true);
    }

    public void Clear()
    {
        try { File.Delete(_path); } catch (IOException) { }
    }
}

/// <summary>"sync when Windows starts": a value under HKCU\...\Run (this user only, no administrator rights)</summary>
public static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "MotoRecoSync";

    public static bool IsOn()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(Name) is string s && s.Contains("--autostart");
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (on)
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
            k.SetValue(Name, $"\"{exe}\" --autostart");
        }
        else
        {
            k.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}
