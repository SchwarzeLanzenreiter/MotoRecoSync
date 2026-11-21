using System.Net;
using System.Net.Http.Headers;
using MotoRecoSync.Core;
using Xunit;

namespace MotoRecoSync.Tests;

/// <summary>
/// Against a REAL server run locally (MotoRecoCloud `wrangler dev` with DEV_LOGIN=1, loaded by tools/e2e_prepare.py). Does nothing unless
/// MOTORECOSYNC_E2E_SERVER (http://127.0.0.1:8787) and MOTORECOSYNC_E2E_SRC (the folder e2e_prepare.py wrote) are set.
/// </summary>
public class E2ETests
{
    private static int FirstDiff(byte[] a, byte[] b)
    {
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++) if (a[i] != b[i]) return i;
        return Math.Min(a.Length, b.Length);
    }

    [Fact]
    public async Task Local_server_login_sync_and_the_files_are_byte_for_byte_the_originals()
    {
        var server = Environment.GetEnvironmentVariable("MOTORECOSYNC_E2E_SERVER");
        var src = Environment.GetEnvironmentVariable("MOTORECOSYNC_E2E_SRC");
        if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(src)) return;
        Assert.StartsWith("http://127.0.0.1:", server); // never a remote server from a test

        string? token = null;
        using var api = new ApiClient(new Uri(server), () => token);
        async Task Open(Uri u)
        {
            using var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var r = await h.GetAsync(u);
            Assert.Equal(HttpStatusCode.Found, r.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(r.Headers.Location)).StatusCode);
        }
        var login = await LoginFlow.RunAsync(api, Open, "MotoRecoSync（E2E）", "e2e", CancellationToken.None, TimeSpan.FromSeconds(30));
        token = login.Token;
        Assert.StartsWith("mru_", token);

        // the token is read-only on the real server
        using (var h = new HttpClient())
        {
            var req = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(server), "/v1/devices/register")) { Content = new StringContent("{\"chip_id\":\"E6613852831A9999\"}") };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.SendAsync(req)).StatusCode);
        }

        using var dir = new TempDir();
        var res = await new Syncer(api, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok, string.Join("; ", res.Failed));
        Assert.Equal(3, res.DatWritten);
        Assert.Equal(1, res.PackagesWritten);

        foreach (var original in Directory.GetFiles(src, "*.dat"))
        {
            var name = Path.GetFileName(original);
            var found = Directory.GetFiles(dir.Path, name, SearchOption.AllDirectories).Single();
            Assert.True(Fx.ShaOfFile(original) == Fx.ShaOfFile(found), $"{name}: {new FileInfo(original).Length} vs {new FileInfo(found).Length} bytes, first difference at {FirstDiff(File.ReadAllBytes(original), File.ReadAllBytes(found))}"); // byte for byte
            Assert.Equal(new FileInfo(original).Length, new FileInfo(found).Length);
            Assert.StartsWith(Path.Combine(dir.Path, "GSA テスト_1"), found); // the Pico's name, made safe
        }
        // 04:00 rule: the ride at 02:15 on the 10th is in the 9th
        Assert.True(File.Exists(Path.Combine(dir.Path, "GSA テスト_1", "2026", "1109", "20261110_021500.dat")));

        var phoneSrc = Directory.GetDirectories(Path.Combine(src, "phone")).Single();
        var phoneDst = Directory.GetDirectories(Path.Combine(dir.Path, "phone"), Path.GetFileName(phoneSrc), SearchOption.AllDirectories).Single();
        foreach (var f in Directory.GetFiles(phoneSrc))
        {
            var got = Path.Combine(phoneDst, Path.GetFileName(f));
            if (Path.GetFileName(f) == "meta.json")
                // the server keeps meta.json re-serialised (compact); its content is the same
                Assert.Equal(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(f))!.ToJsonString(), System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(got))!.ToJsonString());
            else
                Assert.Equal(Fx.ShaOfFile(f), Fx.ShaOfFile(got));
        }
        Assert.Equal(Directory.GetFiles(phoneSrc).Length, Directory.GetFiles(phoneDst).Length);

        // second time: nothing new, nothing rewritten
        var before = Directory.GetFiles(dir.Path, "*", SearchOption.AllDirectories).Where(p => !p.Contains(".motorecosync")).ToDictionary(p => p, File.GetLastWriteTimeUtc);
        var again = await new Syncer(api, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(again.Ok);
        Assert.Equal(0, again.DatWritten + again.PackagesWritten);
        foreach (var (p, t) in before) Assert.Equal(t, File.GetLastWriteTimeUtc(p));

        // logout revokes it on the real server: the next call is refused
        await api.RevokeAsync(token, CancellationToken.None);
        await Assert.ThrowsAsync<AuthExpiredException>(() => new Syncer(api, dir.Path).RunAsync(null, CancellationToken.None));
    }
}
