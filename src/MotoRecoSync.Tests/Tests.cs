using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MotoRecoSync.Core;
using Xunit;

namespace MotoRecoSync.Tests;

/// <summary>a folder for one test, under the repository's .test-tmp (E:\Claude, never C:)</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(System.IO.Path.Combine(d.FullName, "MotoRecoSync.sln.slnx"))) d = d.Parent;
        var root = d is null ? System.IO.Path.GetTempPath() : System.IO.Path.Combine(d.FullName, ".test-tmp");
        Path = System.IO.Path.Combine(root, Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }

    public string this[string rel] => System.IO.Path.Combine(Path, rel);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { /* a leftover in .test-tmp is harmless */ }
    }
}

public static class Fx
{
    public static string Dir => System.IO.Path.Combine(AppContext.BaseDirectory, "fixtures");
    public static byte[] Bytes(string name) => File.ReadAllBytes(System.IO.Path.Combine(Dir, name));
    public static JsonElement Manifest(string name) => JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(Dir, "manifest.json"))).RootElement.GetProperty(name).Clone();
    public static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    public static string ShaOfFile(string p) => Sha(File.ReadAllBytes(p));

    public const string Chip = "E6613852831A2B2C";

    /// <summary>JST 2026-11-09 09:15 = 2026-11-09 00:15 UTC</summary>
    public static readonly long Nov9Morning = new DateTimeOffset(2026, 11, 9, 0, 15, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    public static FakeRide Small(long seq, string log = "20261109_091500", string chip = Chip, string? name = "GSA", string nonce = "CAFEBABE")
    {
        var m = Manifest("small");
        return new FakeRide($"{chip}.{log}.{nonce}", chip, name, log, m.GetProperty("records").GetInt64(), m.GetProperty("crc32").GetString()!,
            new[] { Bytes("small.0.mrc.z") }, seq, Nov9Morning);
    }

    public static FakeRide Two(long seq, string log = "20261109_101500", string chip = Chip, string? name = "GSA")
    {
        var m = Manifest("two");
        return new FakeRide($"{chip}.{log}.CAFEBABE", chip, name, log, m.GetProperty("records").GetInt64(), m.GetProperty("crc32").GetString()!,
            new[] { Bytes("two.0.mrc.z"), Bytes("two.1.mrc.z") }, seq, Nov9Morning);
    }

    public static FakePackage Package(long seq, string rideId, long startedAtMs, int files = 3)
    {
        var p = new FakePackage { RideId = rideId, StartedAt = startedAtMs, Seq = seq };
        p.Meta = Encoding.UTF8.GetBytes($"{{\"v\":2,\"ride_id\":\"{rideId}\",\"state\":\"complete\"}}");
        for (int i = 0; i < files; i++) p.Files[$"phone_imu_{i:00000}.mnrc.z"] = Enumerable.Range(0, 300 + i).Select(x => (byte)(x * 7 + i)).ToArray();
        p.Files["events/12345_marker/event.json"] = Encoding.UTF8.GetBytes("{\"t\":12345}");
        return p;
    }

    public const string Rid1 = "7c1e0b2a-1111-4222-8333-944455556666";
    public const string Rid2 = "7c1e0b2a-1111-4222-8333-000000000002";

    public static Syncer NewSyncer(FakeServer s, string dir, Func<string?>? token = null, Action<string>? log = null)
    {
        var api = new ApiClient(s.BaseUri, token ?? (() => s.Token)) { RetryDelays = new[] { TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5) }, MinInterval = TimeSpan.Zero, WaitScale = 0.001 };
        return new Syncer(api, dir, log);
    }

    /// <summary>log in the way the app does, with the "browser" being an HTTP client that follows the server's redirect to the local callback</summary>
    public static async Task<LoginResult> Login(FakeServer s, string name = "tester")
    {
        using var api = new ApiClient(s.BaseUri, () => null);
        async Task Open(Uri u)
        {
            using var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var r = await h.GetAsync(u);
            Assert.Equal(System.Net.HttpStatusCode.Found, r.StatusCode);
            var cb = await h.GetAsync(r.Headers.Location);
            Assert.Equal(System.Net.HttpStatusCode.OK, cb.StatusCode);
            Assert.Contains("MotoRecoSync", await cb.Content.ReadAsStringAsync());
        }
        return await LoginFlow.RunAsync(api, Open, "MotoRecoSync（TEST-PC）", name, CancellationToken.None, TimeSpan.FromSeconds(20));
    }

    public static async Task<FakeServer> LoggedIn(Action<FakeServer>? setup = null)
    {
        var s = new FakeServer();
        setup?.Invoke(s);
        await Login(s);
        return s;
    }
}

public class CanChunkTests
{
    [Fact]
    public void A_chunk_the_servers_own_encoder_made_comes_back_byte_for_byte_odd_times_included()
    {
        var (first, recs) = CanChunk.Decode(CanChunk.Inflate(Fx.Bytes("small.0.mrc.z")));
        Assert.Equal(0u, first);
        Assert.Equal(Fx.Bytes("small.dat"), recs);
    }

    [Fact]
    public void A_long_chunk_and_the_next_one_give_the_files_sha256_and_crc32()
    {
        var m = Fx.Manifest("two");
        var all = new List<byte>();
        for (int n = 0; n < 2; n++)
        {
            var (first, recs) = CanChunk.Decode(CanChunk.Inflate(Fx.Bytes($"two.{n}.mrc.z")));
            Assert.Equal((uint)(n * CanChunk.ChunkRecords), first);
            all.AddRange(recs);
        }
        Assert.Equal(m.GetProperty("records").GetInt64() * 16, all.Count);
        var arr = all.ToArray();
        Assert.Equal(m.GetProperty("sha256").GetString(), Fx.Sha(arr));
        Assert.Equal(m.GetProperty("crc32").GetString(), Crc32.Update(0, arr).ToString("X8"));
    }

    [Fact]
    public void Damaged_chunks_are_refused()
    {
        var raw = CanChunk.Inflate(Fx.Bytes("small.0.mrc.z"));
        Assert.Throws<InvalidDataException>(() => CanChunk.Decode(raw.AsSpan(0, 20)));
        Assert.Throws<InvalidDataException>(() => CanChunk.Decode(raw.AsSpan(0, raw.Length - 1)));
        var bad = (byte[])raw.Clone();
        bad[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => CanChunk.Decode(bad));
        // an id in the sequence that the table does not have
        var bad2 = (byte[])raw.Clone();
        int idsPos = 26 + 6 * BitConverter.ToUInt16(raw, 16) + 6 * (5000 - 1);
        bad2[idsPos] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => CanChunk.Decode(bad2));
        Assert.Throws<InvalidDataException>(() => CanChunk.Inflate(new byte[] { 1, 2, 3, 4, 5 }));
    }

    [Fact]
    public void Crc32_matches_the_standard_check_value()
    {
        Assert.Equal(0xCBF43926u, Crc32.Update(0, Encoding.ASCII.GetBytes("123456789")));
        var a = Encoding.ASCII.GetBytes("1234");
        var b = Encoding.ASCII.GetBytes("56789");
        Assert.Equal(0xCBF43926u, Crc32.Update(Crc32.Update(0, a), b));
    }
}

public class LayoutTests
{
    [Theory]
    [InlineData("20261109_091500", "2026-11-09")]
    [InlineData("20261110_035959", "2026-11-09")] // before 04:00 is the day before
    [InlineData("20261110_040000", "2026-11-10")]
    [InlineData("20270101_030000", "2026-12-31")]
    public void The_day_runs_from_0400_to_0400(string log, string day) => Assert.Equal(day, Layout.DayOf(Layout.WallOfLog(log)!.Value));

    [Fact]
    public void A_phone_ride_is_dated_by_its_start_in_Tokyo_time()
    {
        // 2026-11-09 18:30 UTC = 2026-11-10 03:30 JST: still the 9th
        var ms = new DateTimeOffset(2026, 11, 9, 18, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal("2026-11-09", Layout.DayOf(Layout.WallOfUnixMs(ms)!.Value));
        Assert.Null(Layout.WallOfUnixMs(null));
        Assert.Null(Layout.WallOfUnixMs(0));
        Assert.Null(Layout.WallOfLog("notadate"));
        Assert.Null(Layout.WallOfLog("20261399_091500"));
    }

    [Fact]
    public void Day_folder_is_year_then_month_and_day() => Assert.Equal(Path.Combine("2026", "1109"), Layout.DayFolder("2026-11-09"));

    [Theory]
    [InlineData("GS/A:1", "GS_A_1")]
    [InlineData("  my bike.. ", "my bike")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("", "fallback")]
    [InlineData("..", "fallback")]
    [InlineData("バイク1", "バイク1")]
    [InlineData("a|b?c*d\"e<f>g\\h", "a_b_c_d_e_f_g_h")]
    public void Names_are_safe_for_windows(string input, string expected) => Assert.Equal(expected, Layout.SafeName(input, "fallback"));

    [Theory]
    [InlineData("events/123_marker/event.json", true)]
    [InlineData("phone_imu_00000.mnrc.z", true)]
    [InlineData("../x", false)]
    [InlineData("a/../b", false)]
    [InlineData("/abs", false)]
    [InlineData("a\\b", false)]
    [InlineData("C:/x", false)]
    [InlineData("a//b", false)]
    [InlineData("", false)]
    public void Package_paths_from_the_server_are_plain_relative_paths(string p, bool ok) => Assert.Equal(ok, Layout.SafeRelPath(p) is not null);

    [Fact]
    public void Numbering_goes_before_the_extension() => Assert.Equal("a (2).mnrc.z", Layout.WithNumber("a.mnrc.z", 2));
}

public class LoginTests
{
    [Fact]
    public async Task Login_through_a_local_callback_gives_a_read_token_and_the_name()
    {
        using var s = new FakeServer();
        var r = await Fx.Login(s);
        Assert.StartsWith("mru_", r.Token);
        Assert.Equal("テスト太郎", r.UserName);
        Assert.Equal(s.Token, r.Token);
        Assert.Equal("MotoRecoSync（TEST-PC）", s.LastLabel);
    }

    [Fact]
    public async Task A_stray_request_to_the_callback_is_ignored_and_the_real_one_still_works()
    {
        using var s = new FakeServer();
        using var api = new ApiClient(s.BaseUri, () => null);
        async Task Open(Uri u)
        {
            var q = System.Web.HttpUtility.ParseQueryString(u.Query);
            var port = new Uri(q["redirect_uri"]!).Port;
            using var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await h.GetAsync($"http://127.0.0.1:{port}/callback?code=zzz&state=wrong")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await h.GetAsync($"http://127.0.0.1:{port}/other")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await h.GetAsync($"http://127.0.0.1:{port}/callback")).StatusCode);
            var r = await h.GetAsync(u);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await h.GetAsync(r.Headers.Location)).StatusCode);
        }
        var res = await LoginFlow.RunAsync(api, Open, "x", "tester", CancellationToken.None, TimeSpan.FromSeconds(20));
        Assert.Equal(s.Token, res.Token);
    }

    [Fact]
    public async Task The_start_url_carries_PKCE_state_and_the_exact_loopback_callback()
    {
        using var s = new FakeServer();
        using var api = new ApiClient(s.BaseUri, () => null);
        Uri? seen = null;
        async Task Open(Uri u)
        {
            seen = u;
            using var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var r = await h.GetAsync(u);
            await h.GetAsync(r.Headers.Location);
        }
        await LoginFlow.RunAsync(api, Open, "x", null == "" ? null : "tester", CancellationToken.None, TimeSpan.FromSeconds(20));
        var q = System.Web.HttpUtility.ParseQueryString(seen!.Query);
        Assert.Equal("/auth/desktop/dev", seen.AbsolutePath);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal(43, q["code_challenge"]!.Length);
        Assert.True(q["state"]!.Length >= 8);
        Assert.Matches(@"^http://127\.0\.0\.1:(49[1-9]\d\d|[5-6]\d{4})/callback$", q["redirect_uri"]);
    }

    [Fact]
    public async Task Without_a_dev_name_it_goes_to_the_real_start_page()
    {
        using var s = new FakeServer();
        using var api = new ApiClient(s.BaseUri, () => null);
        Uri? seen = null;
        var task = LoginFlow.RunAsync(api, u => { seen = u; return Task.CompletedTask; }, "x", null, CancellationToken.None, TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); // nobody comes back: it gives up
        Assert.Equal("/auth/desktop/start", seen!.AbsolutePath);
    }

    [Fact]
    public async Task A_token_that_is_not_read_only_is_refused_and_revoked()
    {
        using var s = new FakeServer { ScopeGiven = "" };
        await Assert.ThrowsAsync<InvalidDataException>(() => Fx.Login(s));
        Assert.True(s.Revoked);
    }

    [Fact]
    public async Task Cancelling_the_login_stops_it()
    {
        using var s = new FakeServer();
        using var api = new ApiClient(s.BaseUri, () => null);
        using var cts = new CancellationTokenSource();
        var task = LoginFlow.RunAsync(api, _ => { cts.Cancel(); return Task.CompletedTask; }, "x", "t", cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task Logout_revokes_the_token_on_the_server()
    {
        using var s = await Fx.LoggedIn();
        using var api = new ApiClient(s.BaseUri, () => s.Token);
        await api.RevokeAsync(s.Token!, CancellationToken.None);
        Assert.True(s.Revoked);
        await api.RevokeAsync(s.Token!, CancellationToken.None); // already gone: still fine
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("http://192.168.0.5:8787")]
    [InlineData("ftp://example.com")]
    public void The_token_never_goes_over_plain_http_to_another_host(string url) => Assert.Throws<ArgumentException>(() => new ApiClient(new Uri(url), () => "t"));

    [Fact]
    public void Https_and_loopback_http_are_accepted()
    {
        new ApiClient(new Uri("https://motoreco.jp"), () => "t").Dispose();
        new ApiClient(new Uri("http://127.0.0.1:8787"), () => "t").Dispose();
        new ApiClient(new Uri("http://localhost:8787"), () => "t").Dispose();
    }
}

public class SyncTests
{
    private static string Datp(string dir, string pico, string day, string name) => Path.Combine(dir, pico, day, name);

    [Fact]
    public async Task First_sync_writes_the_dat_byte_for_byte_into_Pico_year_monthday()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(1, res.DatWritten);
        var f = Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_091500.dat");
        Assert.Equal(Fx.Bytes("small.dat"), File.ReadAllBytes(f));
        var st = SyncState.Load(dir.Path);
        Assert.Equal(1, st.RidesAfter);
        Assert.Equal(Fx.Manifest("small").GetProperty("sha256").GetString(), st.Rides[Fx.Small(1).Ride].Sha256);
        Assert.Empty(Directory.GetFiles(Path.Combine(dir.Path, ".motorecosync", "tmp")));
    }

    [Fact]
    public async Task A_dat_of_two_chunks_is_checked_and_written()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Two(1)));
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        var f = Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_101500.dat");
        Assert.Equal(Fx.Manifest("two").GetProperty("sha256").GetString(), Fx.ShaOfFile(f));
    }

    [Fact]
    public async Task A_late_ride_before_0400_goes_into_the_previous_day()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1, log: "20261110_021500")));
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(File.Exists(Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261110_021500.dat")));
    }

    [Fact]
    public async Task The_second_sync_fetches_only_what_is_new()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        while (s.Requests.TryDequeue(out _)) { }
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(0, res.DatWritten + res.DatSame);
        Assert.DoesNotContain(s.Requests, r => r.Contains("/can/"));

        s.Rides.Add(Fx.Small(2, log: "20261109_111500"));
        while (s.Requests.TryDequeue(out _)) { }
        res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(1, res.DatWritten);
        Assert.Single(s.Requests, r => r.Contains("/can/"));
        Assert.Equal(2, SyncState.Load(dir.Path).RidesAfter);
    }

    [Fact]
    public async Task A_local_file_with_the_same_name_and_other_content_is_never_overwritten()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        using var dir = new TempDir();
        var f = Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_091500.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "mine, edited");
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal("mine, edited", File.ReadAllText(f));
        var f2 = Path.Combine(Path.GetDirectoryName(f)!, "20261109_091500 (2).dat");
        Assert.Equal(Fx.Bytes("small.dat"), File.ReadAllBytes(f2));
        Assert.Equal(Path.Combine("GSA", "2026", "1109", "20261109_091500 (2).dat"), SyncState.Load(dir.Path).Rides[Fx.Small(1).Ride].Path);
    }

    [Fact]
    public async Task An_existing_file_with_the_same_content_is_recognised_even_after_the_state_is_lost_and_nothing_is_duplicated()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        File.Delete(SyncState.PathIn(dir.Path));
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(1, res.DatSame);
        Assert.Equal(0, res.DatWritten);
        Assert.Single(Directory.GetFiles(Path.Combine(dir.Path, "GSA"), "*.dat", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_file_the_user_deleted_is_not_brought_back_and_the_rest_is_untouched()
    {
        using var s = await Fx.LoggedIn(x => { x.Rides.Add(Fx.Small(1)); x.Rides.Add(Fx.Small(2, log: "20261109_111500")); });
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        File.Delete(Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_091500.dat"));
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(0, res.DatWritten);
        Assert.False(File.Exists(Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_091500.dat")));
        Assert.True(File.Exists(Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_111500.dat")));
    }

    [Fact]
    public async Task A_chunk_whose_bytes_do_not_match_the_servers_sha256_writes_nothing_and_the_ride_is_retried()
    {
        var bad = Fx.Small(1);
        bad.WrongSha = true;
        using var s = await Fx.LoggedIn(x => { x.Rides.Add(bad); x.Rides.Add(Fx.Small(2, log: "20261109_111500")); });
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.False(res.Ok);
        Assert.Single(res.Failed);
        Assert.Contains("SHA-256", res.Failed[0]);
        Assert.False(File.Exists(Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_091500.dat")));
        Assert.True(File.Exists(Datp(dir.Path, "GSA", Path.Combine("2026", "1109"), "20261109_111500.dat")));
        var st = SyncState.Load(dir.Path);
        Assert.Equal(0, st.RidesAfter); // does not move past the failure
        // it heals next time; the one already saved is not fetched again
        bad.WrongSha = false;
        while (s.Requests.TryDequeue(out _)) { }
        res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(1, res.DatWritten);
        Assert.Equal(1, res.DatSame);
        Assert.Single(s.Requests, r => r.Contains("/can/"));
        Assert.Equal(2, SyncState.Load(dir.Path).RidesAfter);
    }

    [Fact]
    public async Task A_wrong_crc32_or_record_count_writes_nothing()
    {
        var wrongCrc = Fx.Small(1) with { Crc = "00000000" };
        var wrongCount = Fx.Small(2, log: "20261109_111500") with { Total = 4999 };
        using var s = await Fx.LoggedIn(x => { x.Rides.Add(wrongCrc); x.Rides.Add(wrongCount); });
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(2, res.Failed.Count);
        Assert.Contains("CRC32", res.Failed[0]);
        Assert.Contains("records", res.Failed[1]);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "GSA")));
    }

    [Fact]
    public async Task A_busy_server_is_tried_again_and_a_revoked_token_stops_the_sync()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        s.FailNextWith = 503;
        s.FailCount = 2;
        s.FailPathContains = "/can/";
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(1, res.DatWritten);

        s.Rides.Add(Fx.Small(2, log: "20261109_111500"));
        using var api = new ApiClient(s.BaseUri, () => s.Token);
        await api.RevokeAsync(s.Token!, CancellationToken.None);
        await Assert.ThrowsAsync<AuthExpiredException>(() => Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None));
        // not logged in at all
        await Assert.ThrowsAsync<AuthExpiredException>(() => Fx.NewSyncer(s, dir.Path, () => null).RunAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task Cancelling_keeps_what_was_done_and_leaves_no_temp_file()
    {
        using var s = await Fx.LoggedIn(x =>
        {
            for (int i = 1; i <= 4; i++) x.Rides.Add(Fx.Small(i, log: $"2026110{i}_101500"));
        });
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var progress = new Progress<SyncProgress>(p => { if (p.Done >= 2) cts.Cancel(); });
        // Progress<T> posts to the thread pool, so wait on the state instead of on the report
        var run = Fx.NewSyncer(s, dir.Path).RunAsync(new SyncProgressSync(p => { if (p.Done >= 2) cts.Cancel(); }), cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        var st = SyncState.Load(dir.Path);
        Assert.InRange(st.Rides.Count, 2, 3);
        Assert.Equal(st.Rides.Count, Directory.GetFiles(dir.Path, "*.dat", SearchOption.AllDirectories).Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(dir.Path, ".motorecosync", "tmp")));
        // and it carries on from there
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(4, Directory.GetFiles(dir.Path, "*.dat", SearchOption.AllDirectories).Length);
        _ = progress;
    }

    private sealed class SyncProgressSync : IProgress<SyncProgress>
    {
        private readonly Action<SyncProgress> _a;
        public SyncProgressSync(Action<SyncProgress> a) => _a = a;
        public void Report(SyncProgress value) => _a(value);
    }

    [Fact]
    public async Task Progress_counts_rides_and_bytes()
    {
        using var s = await Fx.LoggedIn(x => { x.Rides.Add(Fx.Small(1)); x.Rides.Add(Fx.Two(2)); x.Packages.Add(Fx.Package(1, Fx.Rid1, Fx.Nov9Morning)); });
        using var dir = new TempDir();
        var reports = new List<SyncProgress>();
        await Fx.NewSyncer(s, dir.Path).RunAsync(new SyncProgressSync(reports.Add), CancellationToken.None);
        var last = reports[^1];
        Assert.Equal(3, last.Total);
        Assert.Equal(3, last.Done);
        Assert.True(last.BytesTotal > 400_000);
        Assert.Equal(last.BytesTotal, last.BytesDone);
        Assert.Contains(reports, r => r.Total == 3 && r.Done == 0);
    }

    [Fact]
    public async Task Picos_with_the_same_name_or_an_unsafe_name_get_their_own_safe_folders_and_keep_them_when_renamed()
    {
        using var s = await Fx.LoggedIn(x =>
        {
            x.Rides.Add(Fx.Small(1, name: "GS/A"));
            x.Rides.Add(Fx.Small(2, log: "20261109_111500", chip: "E6613852831A0001", name: "GS_A"));
            x.Rides.Add(Fx.Small(3, log: "20261109_121500", chip: "E6613852831A0002", name: null));
            x.Rides.Add(Fx.Small(4, log: "20261109_131500", chip: "E6613852831A0003", name: "phone"));
        });
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        var st = SyncState.Load(dir.Path);
        Assert.Equal("GS_A", st.Picos[Fx.Chip]);
        Assert.Equal("GS_A_0001", st.Picos["E6613852831A0001"]);
        Assert.Equal("E6613852831A0002", st.Picos["E6613852831A0002"]);
        Assert.Equal("Pico_phone", st.Picos["E6613852831A0003"]);
        // renamed on the site: the folder does not change
        s.Rides.Add(Fx.Small(5, log: "20261109_141500", name: "Tenere"));
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(File.Exists(Datp(dir.Path, "GS_A", Path.Combine("2026", "1109"), "20261109_141500.dat")));
    }

    [Fact]
    public async Task Phone_rides_go_to_phone_year_monthday_rideid_in_the_apps_shape_and_are_checked()
    {
        var pkg = Fx.Package(1, Fx.Rid1, Fx.Nov9Morning);
        using var s = await Fx.LoggedIn(x => x.Packages.Add(pkg));
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(1, res.PackagesWritten);
        var d = Path.Combine(dir.Path, "phone", "2026", "1109", Fx.Rid1);
        Assert.Equal(pkg.Meta, File.ReadAllBytes(Path.Combine(d, "meta.json")));
        foreach (var (k, v) in pkg.Files) Assert.Equal(v, File.ReadAllBytes(Path.Combine(d, k.Replace('/', Path.DirectorySeparatorChar))));
        var st = SyncState.Load(dir.Path);
        Assert.Equal(1, st.PackagesAfter);
        Assert.Equal(Fx.Sha(pkg.Files["phone_imu_00001.mnrc.z"]), st.Packages[Fx.Rid1].Files["phone_imu_00001.mnrc.z"]);
        Assert.Contains("events/12345_marker/event.json", st.Packages[Fx.Rid1].Files.Keys);
        // again: nothing
        while (s.Requests.TryDequeue(out _)) { }
        res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(0, res.PackagesWritten + res.PackagesSame);
        Assert.DoesNotContain(s.Requests, r => r.Contains("/files/"));
    }

    [Fact]
    public async Task A_phone_file_with_a_wrong_sha256_fails_the_ride_and_the_position_holds()
    {
        var bad = Fx.Package(1, Fx.Rid1, Fx.Nov9Morning);
        bad.WrongSha = true;
        using var s = await Fx.LoggedIn(x => { x.Packages.Add(bad); x.Packages.Add(Fx.Package(2, Fx.Rid2, Fx.Nov9Morning)); });
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Single(res.Failed);
        Assert.Contains("sha256", res.Failed[0]);
        Assert.Equal(0, SyncState.Load(dir.Path).PackagesAfter);
        Assert.False(SyncState.Load(dir.Path).Packages.ContainsKey(Fx.Rid1));
        Assert.True(SyncState.Load(dir.Path).Packages.ContainsKey(Fx.Rid2));
    }

    [Fact]
    public async Task A_phone_file_already_there_with_other_content_is_not_overwritten()
    {
        var pkg = Fx.Package(1, Fx.Rid1, Fx.Nov9Morning);
        using var s = await Fx.LoggedIn(x => x.Packages.Add(pkg));
        using var dir = new TempDir();
        var d = Path.Combine(dir.Path, "phone", "2026", "1109", Fx.Rid1);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "phone_imu_00000.mnrc.z"), "mine");
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(d, "phone_imu_00000.mnrc.z")));
        Assert.Equal(pkg.Files["phone_imu_00000.mnrc.z"], File.ReadAllBytes(Path.Combine(d, "phone_imu_00000 (2).mnrc.z")));
    }

    [Fact]
    public async Task A_file_path_that_tries_to_leave_the_folder_is_refused()
    {
        var pkg = Fx.Package(1, Fx.Rid1, Fx.Nov9Morning);
        pkg.Files["../../evil.txt"] = new byte[] { 1 };
        using var s = await Fx.LoggedIn(x => x.Packages.Add(pkg));
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Single(res.Failed);
        Assert.False(File.Exists(Path.Combine(dir.Path, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(dir.Path)!, "evil.txt")));
    }

    [Fact]
    public async Task The_day_list_counts_dat_and_phone_rides_by_day_and_source()
    {
        using var s = await Fx.LoggedIn(x =>
        {
            x.Rides.Add(Fx.Small(1));
            x.Rides.Add(Fx.Two(2));
            x.Rides.Add(Fx.Small(3, log: "20261105_081500", name: "Tenere", chip: "E6613852831A0009"));
            x.Packages.Add(Fx.Package(1, Fx.Rid1, Fx.Nov9Morning));
        });
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        var days = SyncState.Load(dir.Path).Days();
        Assert.Equal(new[] { "2026-11-09", "2026-11-09", "2026-11-05" }, days.Select(d => d.Day));
        Assert.Contains(days, d => d.Day == "2026-11-09" && d.Source == "GSA" && d.Dat == 2 && d.Phone == 0);
        Assert.Contains(days, d => d.Day == "2026-11-09" && d.Source == "スマホ" && d.Dat == 0 && d.Phone == 1);
        Assert.Contains(days, d => d.Day == "2026-11-05" && d.Source == "Tenere" && d.Dat == 1);
    }

    [Fact]
    public async Task The_state_file_holds_no_token()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        var text = File.ReadAllText(SyncState.PathIn(dir.Path));
        Assert.DoesNotContain(s.Token!, text);
        Assert.DoesNotContain("mru_", text);
        foreach (var f in Directory.GetFiles(dir.Path, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".json")))
            Assert.DoesNotContain("mru_", File.ReadAllText(f));
    }

    [Fact]
    public async Task A_damaged_state_file_is_set_aside_and_the_files_are_recognised_again()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        using var dir = new TempDir();
        await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        File.WriteAllText(SyncState.PathIn(dir.Path), "{ not json");
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(1, res.DatSame);
        Assert.Single(Directory.GetFiles(Path.Combine(dir.Path, ".motorecosync"), "state.json.damaged-*"));
    }

    [Fact]
    public async Task Another_server_does_not_reuse_this_servers_positions_but_keeps_the_files()
    {
        using var s1 = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(5)));
        using var dir = new TempDir();
        await Fx.NewSyncer(s1, dir.Path).RunAsync(null, CancellationToken.None);
        using var s2 = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        var res = await Fx.NewSyncer(s2, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.Equal(1, res.DatSame);
        Assert.Single(Directory.GetFiles(Path.Combine(dir.Path, "GSA"), "*.dat", SearchOption.AllDirectories));
        Assert.Equal(1, SyncState.Load(dir.Path).RidesAfter);
    }

    [Fact]
    public async Task Two_syncs_on_one_folder_do_not_run_at_once()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        using var dir = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, ".motorecosync"));
        using var held = new FileStream(Path.Combine(dir.Path, ".motorecosync", "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await Assert.ThrowsAsync<IOException>(() => Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task Nothing_new_is_a_clean_empty_run()
    {
        using var s = await Fx.LoggedIn();
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(0, res.DatWritten + res.PackagesWritten);
    }

    [Fact]
    public async Task More_rides_than_one_page_are_all_fetched_in_order()
    {
        using var s = await Fx.LoggedIn(x =>
        {
            // 105 tiny rides: more than the 100 of a page. The same chunk is fine; the ride names differ
            for (int i = 1; i <= 105; i++) x.Rides.Add(Fx.Small(i, log: $"20260101_{i:000000}".Replace("20260101_000", "20260101_090")[..15], nonce: i.ToString("X8")));
        });
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(105, res.DatWritten + res.DatSame);
        Assert.Equal(105, SyncState.Load(dir.Path).RidesAfter);
    }
}

public class RateLimitTests
{
    [Fact]
    public async Task A_429_waits_and_the_same_request_is_made_again_without_counting_as_a_failure()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        s.FailNextWith = 429;
        s.FailCount = 3; // more than the 2 retries of other errors
        s.FailPathContains = "/can/";
        s.RetryAfter = "7";
        using var dir = new TempDir();
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(1, res.DatWritten);
        Assert.Equal(4, s.Requests.Count(r => r.Contains("/can/"))); // 3 refused, 1 served
    }

    [Fact]
    public async Task Without_Retry_After_the_wait_is_2_4_8_and_never_over_60()
    {
        using var s = await Fx.LoggedIn(x => x.Rides.Add(Fx.Small(1)));
        s.FailNextWith = 429;
        s.FailCount = 2;
        s.FailPathContains = "/v1/sync";
        var api = new ApiClient(s.BaseUri, () => s.Token) { MinInterval = TimeSpan.Zero, WaitScale = 0.5 }; // 2 s -> 1 s, 4 s -> 2 s
        var t = DateTime.UtcNow;
        await api.GetRidesAsync(0, CancellationToken.None);
        Assert.InRange((DateTime.UtcNow - t).TotalSeconds, 2.9, 6);
    }

    [Fact]
    public async Task Again_and_again_429_stops_the_whole_sync_and_keeps_what_was_done()
    {
        using var s = await Fx.LoggedIn(x => { x.Rides.Add(Fx.Small(1)); x.Rides.Add(Fx.Small(2, log: "20261109_111500")); });
        using var dir = new TempDir();
        s.FailNextWith = 429;
        s.FailCount = 0;
        // after the first ride is written, every chunk request gets 429
        var syncer = Fx.NewSyncer(s, dir.Path, log: m => { if (m.StartsWith("wrote")) { s.FailCount = 1000; s.FailPathContains = "/can/"; } });
        await Assert.ThrowsAsync<RateLimitedException>(() => syncer.RunAsync(null, CancellationToken.None));
        var st = SyncState.Load(dir.Path);
        Assert.Single(st.Rides);
        Assert.Equal(1, st.RidesAfter);
        s.FailCount = 0;
        var res = await Fx.NewSyncer(s, dir.Path).RunAsync(null, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(1, res.DatWritten);
        Assert.Equal(2, SyncState.Load(dir.Path).Rides.Count);
    }

    [Fact]
    public async Task Requests_are_spaced_so_thousands_of_rides_stay_under_300_a_minute()
    {
        using var s = await Fx.LoggedIn();
        var api = new ApiClient(s.BaseUri, () => s.Token); // the default spacing
        Assert.True(api.MinInterval >= TimeSpan.FromMilliseconds(200)); // at most 300 a minute
        var t = DateTime.UtcNow;
        for (int i = 0; i < 5; i++) await api.GetRidesAsync(0, CancellationToken.None);
        Assert.True((DateTime.UtcNow - t).TotalMilliseconds >= 4 * 240);
    }
}

public class UpdateCheckTests
{
    private const string Url = "https://github.com/SchwarzeLanzenreiter/MotoRecoSync/releases/tag/v0.2.0";

    [Fact]
    public void A_newer_release_is_reported_with_its_own_page()
    {
        var n = UpdateCheck.Parse($"{{\"tag_name\":\"v0.2.0\",\"html_url\":\"{Url}\"}}", new Version(0, 1, 0));
        Assert.NotNull(n);
        Assert.Equal("0.2.0", n!.Version);
        Assert.Equal(Url, n.Url);
    }

    [Fact]
    public void The_same_or_an_older_release_is_not()
    {
        Assert.Null(UpdateCheck.Parse($"{{\"tag_name\":\"v0.1.0\",\"html_url\":\"{Url}\"}}", new Version(0, 1, 0)));
        Assert.Null(UpdateCheck.Parse($"{{\"tag_name\":\"v0.0.9\",\"html_url\":\"{Url}\"}}", new Version(0, 1, 0)));
    }

    [Theory]
    [InlineData("{\"tag_name\":\"v9.0.0\",\"html_url\":\"https://evil.example/x\"}")]
    [InlineData("{\"tag_name\":\"nightly\",\"html_url\":\"https://github.com/SchwarzeLanzenreiter/MotoRecoSync/x\"}")]
    [InlineData("{\"message\":\"Not Found\"}")]
    [InlineData("not json")]
    public void Anything_odd_is_no_news_and_only_our_own_page_is_ever_opened(string json) => Assert.Null(UpdateCheck.Parse(json, new Version(0, 1, 0)));

    [Fact]
    public async Task An_unreachable_or_failing_server_is_no_news()
    {
        using var s = new FakeServer();
        using var http = new HttpClient();
        Assert.Null(await UpdateCheck.CheckAsync(new Version(0, 1, 0), http, new Uri(s.BaseUri, "/nope").ToString(), CancellationToken.None));
        Assert.Null(await UpdateCheck.CheckAsync(new Version(0, 1, 0), http, "http://127.0.0.1:1/x", CancellationToken.None));
    }
}

public class SettingsTests
{
    [Fact]
    public void Settings_round_trip_and_a_missing_or_damaged_file_gives_defaults()
    {
        using var d = new TempDir();
        Assert.Null(AppSettings.Load(d.Path).SaveDir);
        new AppSettings { SaveDir = @"E:\x", UserName = "n" }.Save(d.Path);
        var s = AppSettings.Load(d.Path);
        Assert.Equal(@"E:\x", s.SaveDir);
        Assert.Equal("n", s.UserName);
        File.WriteAllText(Path.Combine(d.Path, "settings.json"), "{ nope");
        Assert.Null(AppSettings.Load(d.Path).SaveDir);
        Assert.EndsWith("MotoReco", AppSettings.DefaultSaveDir());
    }
}
