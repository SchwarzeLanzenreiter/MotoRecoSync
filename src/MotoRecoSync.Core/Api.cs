using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MotoRecoSync.Core;

public class ApiException : Exception
{
    public int Status { get; }
    public ApiException(int status, string message) : base(message) => Status = status;
}

/// <summary>429 again and again: the server asks to slow down; the sync stops here and goes on next time</summary>
public sealed class RateLimitedException : ApiException
{
    public RateLimitedException() : base(429, "the server is busy (too many requests); try again in a minute") { }
}

/// <summary>401: the token is revoked or unknown, log in again</summary>
public sealed class AuthExpiredException : ApiException
{
    public AuthExpiredException(string message) : base(401, message) { }
}

public sealed record RideItem(
    string Ride, string ChipId, string? DeviceName, string LogName, string Nonce, long TotalRecords, string Crc32,
    int CanChunks, long Bytes, long Seq, long? CompletedAt);

public sealed record RidePage(List<RideItem> Rides, long Next);

public sealed record PackageFile(string Path, string Sha256, long Bytes);

public sealed record PackageItem(string RideId, long? StartedAt, long Bytes, long Seq, long? CompletedAt, List<PackageFile> Files);

public sealed record PackagePage(List<PackageItem> Packages, long Next);

public sealed record TokenUser(long Id, string? Name, string? Email);

public sealed record TokenReply(string Token, string? Scope, TokenUser? User);

/// <summary>the MotoReco server's API, read only: https://motoreco.jp by default</summary>
public sealed class ApiClient : IDisposable
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString };

    private readonly HttpClient _http;
    private readonly Func<string?> _token;

    public Uri Server { get; }

    /// <summary>waits between tries of a call that failed on the network or with 5xx / 429 (tests shorten it)</summary>
    /// <summary>a gap between requests (the server allows about 300 a minute per token)</summary>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>429: waits Retry-After, else 2, 4, 8 ... seconds, never more than 60; tries this many times, then <see cref="RateLimitedException"/></summary>
    public int RateLimitTries { get; set; } = 6;

    /// <summary>tests shrink every 429 wait with this</summary>
    public double WaitScale { get; set; } = 1.0;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _last = DateTime.MinValue;

    private async Task PaceAsync(CancellationToken ct)
    {
        if (MinInterval <= TimeSpan.Zero) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wait = _last + MinInterval - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
            _last = DateTime.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    private TimeSpan RateWait(int n, HttpResponseHeaders h)
    {
        double secs = Math.Min(60, Math.Pow(2, n + 1)); // 2, 4, 8, ...
        var ra = h.RetryAfter;
        if (ra?.Delta is { } d) secs = Math.Min(60, Math.Max(0, d.TotalSeconds));
        else if (ra?.Date is { } at) secs = Math.Min(60, Math.Max(0, (at - DateTimeOffset.UtcNow).TotalSeconds));
        return TimeSpan.FromSeconds(secs * WaitScale);
    }

    public TimeSpan[] RetryDelays { get; set; } = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8) };

    public ApiClient(Uri server, Func<string?> token, HttpMessageHandler? handler = null)
    {
        if (server.Scheme != Uri.UriSchemeHttps && !(server.Scheme == Uri.UriSchemeHttp && IsLoopback(server)))
            throw new ArgumentException("the server address must be https (http only for a local test server)");
        Server = new Uri(server.GetLeftPart(UriPartial.Authority));
        _token = token;
        _http = handler is null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromMinutes(5);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MotoRecoSync", "1"));
    }

    public static bool IsLoopback(Uri u) => u.IsLoopback;

    private async Task<(HttpStatusCode Status, byte[] Body, HttpResponseHeaders Headers)> SendAsync(HttpMethod method, string path, string? jsonBody, bool auth, CancellationToken ct)
    {
        int limited = 0;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await PaceAsync(ct).ConfigureAwait(false);
                using var req = new HttpRequestMessage(method, new Uri(Server, path));
                if (auth)
                {
                    var t = _token();
                    if (string.IsNullOrEmpty(t)) throw new AuthExpiredException("not logged in");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
                }
                if (jsonBody is not null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                var body = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                int code = (int)res.StatusCode;
                if (code == 429)
                {
                    if (limited >= RateLimitTries) throw new RateLimitedException();
                    var w = RateWait(limited++, res.Headers);
                    attempt--; // a 429 is not a failure of the other kind
                    await Task.Delay(w, ct).ConfigureAwait(false);
                    continue;
                }
                bool transient = code >= 500;
                if (transient && attempt < RetryDelays.Length)
                {
                    await Task.Delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                    continue;
                }
                if (code == 401) throw new AuthExpiredException(ErrorText(body) ?? "unauthorized");
                if (code < 200 || code >= 300) throw new ApiException(code, ErrorText(body) ?? res.ReasonPhrase ?? "error");
                return (res.StatusCode, body, res.Headers);
            }
            catch (Exception e) when (attempt < RetryDelays.Length && !ct.IsCancellationRequested && (e is HttpRequestException || e is IOException || e is TaskCanceledException))
            {
                await Task.Delay(RetryDelays[attempt], ct).ConfigureAwait(false);
            }
        }
    }

    private static string? ErrorText(byte[] body)
    {
        try
        {
            using var d = JsonDocument.Parse(body);
            return d.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<T> GetJsonAsync<T>(string path, CancellationToken ct)
    {
        var (_, body, _) = await SendAsync(HttpMethod.Get, path, null, true, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("empty answer");
    }

    /// <summary>the body and the server's X-Content-SHA256 (if it sent one)</summary>
    public async Task<(byte[] Body, string? Sha256)> GetBytesAsync(string path, CancellationToken ct)
    {
        var (_, body, h) = await SendAsync(HttpMethod.Get, path, null, true, ct).ConfigureAwait(false);
        string? sha = h.TryGetValues("x-content-sha256", out var v) ? v.FirstOrDefault()?.ToLowerInvariant() : null;
        return (body, sha);
    }

    public Task<RidePage> GetRidesAsync(long after, CancellationToken ct) => GetJsonAsync<RidePage>($"/v1/sync?after={after}&limit=100", ct);

    public Task<PackagePage> GetPackagesAsync(long after, CancellationToken ct) => GetJsonAsync<PackagePage>($"/v1/sync/packages?after={after}&limit=50", ct);

    /// <summary>POST /auth/app/token: the one-time code (PKCE) for a read-only token</summary>
    public async Task<TokenReply> ExchangeCodeAsync(string code, string verifier, string redirectUri, string label, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { code, code_verifier = verifier, redirect_uri = redirectUri, label });
        var (_, res, _) = await SendAsync(HttpMethod.Post, "/auth/app/token", body, false, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<TokenReply>(res, Json) ?? throw new InvalidDataException("empty answer");
    }

    /// <summary>DELETE /auth/app/token with this token (log out). A token the server no longer knows counts as done.</summary>
    public async Task RevokeAsync(string token, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, new Uri(Server, "/auth/app/token"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (res.StatusCode != HttpStatusCode.Unauthorized && !res.IsSuccessStatusCode) throw new ApiException((int)res.StatusCode, "logout failed");
        }
        catch (HttpRequestException)
        {
            throw new ApiException(0, "could not reach the server");
        }
    }

    public void Dispose() => _http.Dispose();
}
