using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace MotoRecoSync.Core;

public sealed record LoginResult(string Token, string? UserName);

/// <summary>
/// The PC login: PKCE, the default browser, and a one-time listener on 127.0.0.1 that receives
/// http://127.0.0.1:&lt;port&gt;/callback?code&amp;state. The server hands out a read-only token (scope "read").
/// </summary>
public static class LoginFlow
{
    public static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static (string Verifier, string Challenge) NewPkce()
    {
        var verifier = B64Url(RandomNumberGenerator.GetBytes(48)); // 64 characters
        var challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    public const string DonePage = "<!doctype html><html lang=\"ja\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
        "<title>MotoRecoSync</title><body style=\"font-family:sans-serif;max-width:32em;margin:15vh auto;padding:0 1em\">" +
        "<h1>ログインできました</h1><p>MotoRecoSync（アプリ）に戻ってください。このタブは閉じてかまいません。</p></body></html>";

    /// <param name="openBrowser">opens the URL in the default browser (a test follows it with HTTP instead)</param>
    /// <param name="devName">the local dev login (the server's /auth/desktop/dev); null = Google through /auth/desktop/start</param>
    public static async Task<LoginResult> RunAsync(ApiClient api, Func<Uri, Task> openBrowser, string label, string? devName, CancellationToken ct, TimeSpan? timeout = null)
    {
        var (verifier, challenge) = NewPkce();
        var state = B64Url(RandomNumberGenerator.GetBytes(24));

        HttpListener? listener = null;
        int port = 0;
        for (int i = 0; i < 40 && listener is null; i++)
        {
            port = RandomNumberGenerator.GetInt32(49152, 65536);
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                l.Start();
                listener = l;
            }
            catch (HttpListenerException)
            {
                l.Close();
            }
        }
        if (listener is null) throw new IOException("could not open a local port for the login");

        try
        {
            var redirect = $"http://127.0.0.1:{port}/callback";
            var q = new StringBuilder();
            if (devName is not null) q.Append("name=").Append(Uri.EscapeDataString(devName)).Append('&');
            q.Append("code_challenge=").Append(challenge).Append("&code_challenge_method=S256&state=").Append(state)
                .Append("&redirect_uri=").Append(Uri.EscapeDataString(redirect));
            var start = new Uri(api.Server, (devName is null ? "/auth/desktop/start?" : "/auth/desktop/dev?") + q);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromMinutes(5));
            var waiting = WaitForCodeAsync(listener, state, cts.Token);
            await openBrowser(start).ConfigureAwait(false);
            var code = await waiting.ConfigureAwait(false);

            var reply = await api.ExchangeCodeAsync(code, verifier, redirect, label, ct).ConfigureAwait(false);
            if (reply.Scope != "read")
            {
                // never keep a token that can write
                try { await api.RevokeAsync(reply.Token, CancellationToken.None).ConfigureAwait(false); } catch { /* best effort */ }
                throw new InvalidDataException("the server did not give a read-only token");
            }
            return new LoginResult(reply.Token, reply.User?.Name ?? reply.User?.Email);
        }
        finally
        {
            listener.Close();
        }
    }

    private static async Task<string> WaitForCodeAsync(HttpListener listener, string state, CancellationToken ct)
    {
        using var reg = ct.Register(() => { try { listener.Stop(); } catch { /* already closed */ } });
        while (true)
        {
            HttpListenerContext c;
            try
            {
                c = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("the login was not finished in time", ct);
            }
            var url = c.Request.Url!;
            var code = "";
            bool ok = false;
            if (c.Request.HttpMethod == "GET" && url.AbsolutePath == "/callback")
            {
                var query = System.Web.HttpUtility.ParseQueryString(url.Query);
                code = query["code"] ?? "";
                // a stray request (wrong state, no code) is answered and ignored, not taken for the login
                ok = code.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(query["state"] ?? ""), Encoding.UTF8.GetBytes(state));
            }
            var body = Encoding.UTF8.GetBytes(ok ? DonePage : "Not found");
            c.Response.StatusCode = ok ? 200 : 404;
            c.Response.ContentType = ok ? "text/html; charset=utf-8" : "text/plain";
            c.Response.Headers["Cache-Control"] = "no-store";
            c.Response.ContentLength64 = body.Length;
            await c.Response.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
            c.Response.Close();
            if (ok) return code;
        }
    }
}
