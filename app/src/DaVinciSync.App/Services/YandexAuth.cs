using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using DaVinciSync.Core.Cloud;

namespace DaVinciSync.App.Services;

/// <summary>
/// Вход в Яндекс (OAuth 2.0, код подтверждения + PKCE). Программа открывает
/// страницу Яндекса в браузере; после разрешения Яндекс перенаправляет браузер на
/// http://localhost:47652/callback, где программа принимает код и обменивает его
/// на токен. Пароль от Яндекса программа не видит.
/// </summary>
public static class YandexAuth
{
    public const int Port = 47652;
    public static string RedirectUri => $"http://localhost:{Port}/callback";
    const string AuthorizeUrl = "https://oauth.yandex.ru/authorize";
    const string TokenUrl = "https://oauth.yandex.ru/token";

    static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static async Task<CloudAccount> SignInAsync(CloudAppConfig app, CancellationToken ct)
    {
        var verifier = B64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64Url(RandomNumberGenerator.GetBytes(16));

        var listeners = new List<TcpListener>();
        foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            try { var l = new TcpListener(ip, Port); l.Start(); listeners.Add(l); }
            catch (SocketException) { }
        }
        if (listeners.Count == 0)
            throw new CloudException(CloudError.Server, $"Порт {Port} занят другой программой — вход невозможен. Закройте её и попробуйте снова.");

        try
        {
            var url = $"{AuthorizeUrl}?response_type=code&client_id={Uri.EscapeDataString(app.ClientId)}" +
                      $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&state={state}" +
                      $"&code_challenge={challenge}&code_challenge_method=S256&force_confirm=yes";
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            var code = await WaitForCodeAsync(listeners, state, ct).ConfigureAwait(false);
            var token = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = app.ClientId,
                ["client_secret"] = app.ClientSecret,
                ["code_verifier"] = verifier,
            }, ct).ConfigureAwait(false);

            var acc = new CloudAccount { Provider = "yandex" };
            Apply(acc, token);
            var disk = await new YandexClient(CloudAccounts.Http, new StaticToken("?", acc.AccessToken)).DiskAsync(ct).ConfigureAwait(false);
            acc.Login = disk.User?.Login is { Length: > 0 } l ? l : "yandex";
            acc.DisplayName = disk.User?.DisplayName ?? acc.Login;
            return acc;
        }
        finally
        {
            foreach (var l in listeners) l.Stop();
        }
    }

    public static async Task<CloudAccount> RefreshAsync(CloudAppConfig app, CloudAccount acc, CancellationToken ct)
    {
        var token = await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = acc.RefreshToken,
            ["client_id"] = app.ClientId,
            ["client_secret"] = app.ClientSecret,
        }, ct).ConfigureAwait(false);
        var fresh = new CloudAccount { Provider = acc.Provider, Login = acc.Login, DisplayName = acc.DisplayName, RefreshToken = acc.RefreshToken };
        Apply(fresh, token);
        return fresh;
    }

    static void Apply(CloudAccount acc, JsonElement t)
    {
        acc.AccessToken = t.GetProperty("access_token").GetString() ?? "";
        if (t.TryGetProperty("refresh_token", out var r) && r.GetString() is { Length: > 0 } rt) acc.RefreshToken = rt;
        if (t.TryGetProperty("expires_in", out var e) && e.TryGetInt64(out var secs))
            acc.ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + secs;
    }

    static async Task<JsonElement> PostTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var r = await CloudAccounts.Http.PostAsync(TokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        var body = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (!r.IsSuccessStatusCode)
        {
            var desc = doc.RootElement.TryGetProperty("error_description", out var d) ? d.GetString()
                     : doc.RootElement.TryGetProperty("error", out var er) ? er.GetString() : body;
            throw new CloudException(CloudError.Auth, "Яндекс отказал во входе: " + desc, (int)r.StatusCode);
        }
        return doc.RootElement.Clone();
    }

    /// <summary>Ждёт перенаправления браузера на localhost и возвращает код.</summary>
    static async Task<string> WaitForCodeAsync(List<TcpListener> listeners, string state, CancellationToken ct)
    {
        using var reg = ct.Register(() => { foreach (var l in listeners) l.Stop(); });
        var pending = listeners.Select(l => l.AcceptTcpClientAsync(ct).AsTask()).ToList();
        while (true)
        {
            Task<TcpClient> done;
            try { done = await Task.WhenAny(pending).ConfigureAwait(false); }
            catch { ct.ThrowIfCancellationRequested(); throw; }
            TcpClient client;
            try { client = await done.ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            var idx = pending.IndexOf(done);
            pending[idx] = listeners[idx].AcceptTcpClientAsync(ct).AsTask();

            using (client)
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? "";
                var parts = line.Split(' ');
                var target = parts.Length > 1 ? parts[1] : "/";
                var path = target.Split('?')[0];
                var q = HttpUtility.ParseQueryString(target.Contains('?') ? target[target.IndexOf('?')..] : "");

                if (path != "/callback")
                {
                    await RespondAsync(stream, 404, "Не найдено").ConfigureAwait(false);
                    continue;
                }
                if (q["error"] is { } err)
                {
                    await RespondAsync(stream, 200, "Вход отменён. Окно можно закрыть.").ConfigureAwait(false);
                    throw new CloudException(CloudError.Auth, err == "access_denied" ? "Доступ не разрешён." : "Яндекс вернул ошибку: " + (q["error_description"] ?? err));
                }
                if (q["state"] != state || q["code"] is not { Length: > 0 } code)
                {
                    await RespondAsync(stream, 400, "Неверный ответ. Попробуйте войти ещё раз.").ConfigureAwait(false);
                    continue;
                }
                await RespondAsync(stream, 200, "Готово: DaVinciSync получила доступ к Яндекс Диску. Это окно можно закрыть.").ConfigureAwait(false);
                return code;
            }
        }
    }

    static async Task RespondAsync(Stream s, int code, string text)
    {
        var html = $"<!doctype html><meta charset=utf-8><title>DaVinciSync</title>" +
                   $"<body style=\"font:16px Segoe UI,sans-serif;background:#FAF9F5;color:#141413;padding:48px\">" +
                   $"<h2 style=\"font-family:Georgia,serif;font-weight:400\">DaVinciSync</h2><p>{WebUtility.HtmlEncode(text)}</p>";
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await s.WriteAsync(head).ConfigureAwait(false);
        await s.WriteAsync(body).ConfigureAwait(false);
        await s.FlushAsync().ConfigureAwait(false);
    }
}
