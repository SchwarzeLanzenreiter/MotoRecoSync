using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MotoRecoSync.Core;

namespace MotoRecoSync.Tests;

public sealed record FakeRide(string Ride, string Chip, string? Name, string Log, long Total, string Crc, byte[][] Chunks, long Seq, long CompletedAt)
{
    public bool WrongSha { get; set; }
}

public sealed class FakePackage
{
    public string RideId = "";
    public long StartedAt;
    public long Seq;
    public byte[] Meta = Array.Empty<byte>();
    public Dictionary<string, byte[]> Files = new();
    public bool WrongSha;
}

/// <summary>a stand-in for the MotoReco server (the read side and the PC login), on 127.0.0.1</summary>
public sealed class FakeServer : IDisposable
{
    private readonly HttpListener _l = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, (string Challenge, string Redirect)> _codes = new();
    public Uri BaseUri { get; }
    public string? Token { get; private set; }
    public string ScopeGiven { get; set; } = "read";
    public bool Revoked { get; private set; }
    public List<FakeRide> Rides { get; } = new();
    public List<FakePackage> Packages { get; } = new();
    public ConcurrentQueue<string> Requests { get; } = new();
    public int FailNextWith { get; set; }
    public int FailCount { get; set; }
    public string? RetryAfter { get; set; }
    public string FailPathContains { get; set; } = "";
    public string? LastLabel { get; private set; }

    public FakeServer()
    {
        int port = 0;
        for (int i = 0; i < 50; i++)
        {
            port = Random.Shared.Next(20000, 40000);
            try
            {
                _l.Prefixes.Clear();
                _l.Prefixes.Add($"http://127.0.0.1:{port}/");
                _l.Start();
                break;
            }
            catch (HttpListenerException) { }
        }
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        _ = Task.Run(Loop);
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext c;
            try { c = await _l.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => Handle(c));
        }
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static void Send(HttpListenerResponse r, int status, byte[] body, string type = "application/json", params (string, string)[] headers)
    {
        r.StatusCode = status;
        r.ContentType = type;
        foreach (var (k, v) in headers) r.Headers[k] = v;
        r.ContentLength64 = body.Length;
        r.OutputStream.Write(body, 0, body.Length);
        r.Close();
    }

    private static void Json(HttpListenerResponse r, int status, object o) =>
        Send(r, status, JsonSerializer.SerializeToUtf8Bytes(o, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));

    private void Handle(HttpListenerContext c)
    {
        try
        {
            var req = c.Request;
            var res = c.Response;
            var path = req.Url!.AbsolutePath;
            Requests.Enqueue($"{req.HttpMethod} {path}");

            if (path == "/auth/desktop/dev" && req.HttpMethod == "GET")
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.Url.Query);
                var redirect = q["redirect_uri"] ?? "";
                if (!System.Text.RegularExpressions.Regex.IsMatch(redirect, @"^http://127\.0\.0\.1:[1-9][0-9]{3,4}/callback$")) { Json(res, 400, new { error = "bad redirect_uri" }); return; }
                var code = LoginFlow.B64Url(RandomNumberGenerator.GetBytes(32));
                lock (_codes) _codes[code] = (q["code_challenge"] ?? "", redirect);
                Send(res, 302, Array.Empty<byte>(), "text/plain", ("Location", $"{redirect}?code={code}&state={Uri.EscapeDataString(q["state"] ?? "")}"));
                return;
            }
            if (path == "/auth/app/token" && req.HttpMethod == "POST")
            {
                using var d = JsonDocument.Parse(new StreamReader(req.InputStream).ReadToEnd());
                var code = d.RootElement.GetProperty("code").GetString()!;
                var verifier = d.RootElement.GetProperty("code_verifier").GetString()!;
                var redirect = d.RootElement.TryGetProperty("redirect_uri", out var r1) ? r1.GetString() : null;
                LastLabel = d.RootElement.TryGetProperty("label", out var l1) ? l1.GetString() : null;
                (string Challenge, string Redirect) row;
                lock (_codes)
                {
                    if (!_codes.Remove(code, out row)) { Json(res, 400, new { error = "the code is wrong, expired or already used" }); return; }
                }
                if (LoginFlow.B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != row.Challenge || redirect != row.Redirect)
                {
                    Json(res, 400, new { error = "the code is wrong, expired or already used, or the verifier does not match" });
                    return;
                }
                Token = "mru_" + LoginFlow.B64Url(RandomNumberGenerator.GetBytes(32));
                Revoked = false;
                Json(res, 201, new { token = Token, scope = ScopeGiven, user = new { id = 7, name = "テスト太郎", email = "t@dev.invalid" } });
                return;
            }

            var auth = req.Headers["Authorization"];
            bool authed = Token is not null && !Revoked && auth == "Bearer " + Token;
            if (path == "/auth/app/token" && req.HttpMethod == "DELETE")
            {
                if (!authed) { Json(res, 401, new { error = "unknown token" }); return; }
                Revoked = true;
                Json(res, 200, new { revoked = true });
                return;
            }
            if (!authed) { Json(res, 401, new { error = "unknown or revoked token" }); return; }
            if (req.HttpMethod != "GET") { Json(res, 403, new { error = "this token is read-only" }); return; }
            if (FailCount > 0 && path.Contains(FailPathContains))
            {
                FailCount--;
                if (RetryAfter is not null) Send(res, FailNextWith, Encoding.UTF8.GetBytes("{\"error\":\"injected\"}"), "application/json", ("Retry-After", RetryAfter));
                else Json(res, FailNextWith, new { error = "injected" });
                return;
            }
            var qs = System.Web.HttpUtility.ParseQueryString(req.Url.Query);

            if (path == "/v1/sync")
            {
                long after = long.Parse(qs["after"] ?? "0");
                int limit = int.Parse(qs["limit"] ?? "100");
                var items = Rides.Where(r => r.Seq > after).OrderBy(r => r.Seq).Take(limit).ToList();
                Json(res, 200, new
                {
                    rides = items.Select(r => new
                    {
                        ride = r.Ride, chip_id = r.Chip, device_name = r.Name, log_name = r.Log + ".dat", nonce = "CAFEBABE", total_records = r.Total, crc32 = r.Crc,
                        can_chunks = r.Chunks.Length, phone_chunks = 0, bytes = r.Chunks.Sum(x => (long)x.Length), seq = r.Seq, completed_at = r.CompletedAt,
                    }),
                    next = items.Count > 0 ? items[^1].Seq : after,
                });
                return;
            }
            if (path == "/v1/sync/packages")
            {
                long after = long.Parse(qs["after"] ?? "0");
                int limit = int.Parse(qs["limit"] ?? "50");
                var items = Packages.Where(p => p.Seq > after).OrderBy(p => p.Seq).Take(limit).ToList();
                Json(res, 200, new
                {
                    packages = items.Select(p => new
                    {
                        ride_id = p.RideId, started_at = p.StartedAt, source = "A", bytes = p.Files.Values.Sum(x => (long)x.Length), seq = p.Seq, completed_at = p.StartedAt + 1000,
                        files = p.Files.Select(f => new { path = f.Key, sha256 = p.WrongSha ? new string('0', 64) : Sha(f.Value), bytes = f.Value.Length }),
                        trips = Array.Empty<object>(),
                    }),
                    next = items.Count > 0 ? items[^1].Seq : after,
                });
                return;
            }
            var m = System.Text.RegularExpressions.Regex.Match(path, @"^/v1/rides/([^/]+)/can/(\d+)$");
            if (m.Success)
            {
                var r = Rides.FirstOrDefault(x => x.Ride == m.Groups[1].Value);
                int n = int.Parse(m.Groups[2].Value);
                if (r is null || n >= r.Chunks.Length) { Json(res, 404, new { error = "no such chunk" }); return; }
                var body = r.Chunks[n];
                Send(res, 200, body, "application/octet-stream", ("x-content-sha256", r.WrongSha ? new string('0', 64) : Sha(body)));
                return;
            }
            m = System.Text.RegularExpressions.Regex.Match(path, @"^/v1/packages/([^/]+)/(meta|files/(.+))$");
            if (m.Success)
            {
                var p = Packages.FirstOrDefault(x => x.RideId == m.Groups[1].Value);
                if (p is null) { Json(res, 404, new { error = "no such package" }); return; }
                if (m.Groups[2].Value == "meta") { Send(res, 200, p.Meta); return; }
                var key = Uri.UnescapeDataString(m.Groups[3].Value);
                if (!p.Files.TryGetValue(key, out var f)) { Json(res, 404, new { error = "no such file" }); return; }
                Send(res, 200, f, "application/octet-stream");
                return;
            }
            Json(res, 404, new { error = "no such endpoint" });
        }
        catch
        {
            try { c.Response.Abort(); } catch { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _l.Close(); } catch { }
    }
}
