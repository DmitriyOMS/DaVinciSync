using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DaVinciSync.Core.Cloud;

public sealed class YaItem
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("modified")] public DateTimeOffset Modified { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("md5")] public string? Md5 { get; set; }
    [JsonPropertyName("_embedded")] public YaList? Embedded { get; set; }

    public bool IsDir => Type == "dir";
}

public sealed class YaList
{
    [JsonPropertyName("items")] public List<YaItem> Items { get; set; } = new();
    [JsonPropertyName("total")] public int Total { get; set; }
}

public sealed class YaDisk
{
    [JsonPropertyName("total_space")] public long TotalSpace { get; set; }
    [JsonPropertyName("used_space")] public long UsedSpace { get; set; }
    [JsonPropertyName("max_file_size")] public long MaxFileSize { get; set; }
    [JsonPropertyName("user")] public YaUser? User { get; set; }
}

public sealed class YaUser
{
    [JsonPropertyName("login")] public string Login { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
}

sealed class YaLink
{
    [JsonPropertyName("href")] public string Href { get; set; } = "";
}

sealed class YaStatus
{
    [JsonPropertyName("status")] public string Status { get; set; } = "";
}

/// <summary>
/// REST API Яндекс Диска (cloud-api.yandex.net). Кратковременный обрыв сети,
/// «слишком много запросов» (429) и ошибки сервера повторяются с нарастающей паузой.
/// Истёкший токен обновляется один раз; если не вышло — ошибка «нужен повторный вход».
/// </summary>
public sealed class YandexClient
{
    public const string ApiBase = "https://cloud-api.yandex.net/v1/disk";
    public const int Attempts = 6;
    /// <summary>Запрос к API без ответа дольше этого считается обрывом и повторяется.</summary>
    public static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    readonly HttpClient _http;
    readonly ITokenSource _tokens;

    /// <summary>Пауза между повторами (в тестах — без ожидания).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public string Account => _tokens.Account;

    public YandexClient(HttpClient http, ITokenSource tokens)
    {
        _http = http;
        _tokens = tokens;
    }

    public static string Q(string s) => Uri.EscapeDataString(s);

    static TimeSpan Backoff(int attempt, HttpResponseMessage? r)
    {
        if (r?.Headers.RetryAfter?.Delta is { } d && d < TimeSpan.FromMinutes(2)) return d;
        return TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt)));   // 1, 2, 4, 8, 16 с
    }

    static bool Transient(HttpStatusCode c) =>
        c == HttpStatusCode.TooManyRequests || (int)c >= 500 && c != HttpStatusCode.InsufficientStorage;

    /// <summary>Отправляет запрос с повторами. Возвращает ответ любого не временного статуса.</summary>
    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, CancellationToken ct, bool auth = true)
    {
        bool refreshed = false;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var req = make();
            if (auth)
            {
                var token = await _tokens.GetAsync(ct).ConfigureAwait(false)
                    ?? throw new CloudException(CloudError.Auth, $"Требуется вход в Яндекс Диск ({Account}).");
                req.Headers.Authorization = new AuthenticationHeaderValue("OAuth", token);
            }
            HttpResponseMessage? resp = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                if (attempt + 1 >= Attempts)
                    throw new CloudException(CloudError.Network, "Нет связи с Яндекс Диском: " + e.Message);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt + 1 >= Attempts)
                    throw new CloudException(CloudError.Network, "Яндекс Диск не отвечает.");
            }

            if (resp != null)
            {
                if (resp.StatusCode == HttpStatusCode.Unauthorized && auth)
                {
                    resp.Dispose();
                    if (!refreshed && await _tokens.RefreshAsync(ct).ConfigureAwait(false)) { refreshed = true; attempt--; continue; }
                    throw new CloudException(CloudError.Auth, $"Требуется повторный вход в Яндекс Диск ({Account}).", 401);
                }
                if (!Transient(resp.StatusCode) || attempt + 1 >= Attempts) return resp;
            }
            await Delay(Backoff(attempt, resp), ct).ConfigureAwait(false);
            resp?.Dispose();
        }
    }

    /// <summary>Превращает неуспешный ответ в CloudException.</summary>
    public static async Task<CloudException> ErrorAsync(HttpResponseMessage r, string what)
    {
        string detail = "";
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("message", out var m)) detail = m.GetString() ?? "";
        }
        catch { }
        var code = (int)r.StatusCode;
        var kind = r.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => CloudError.Auth,
            HttpStatusCode.NotFound => CloudError.NotFound,
            HttpStatusCode.Conflict => CloudError.Conflict,
            HttpStatusCode.RequestEntityTooLarge => CloudError.TooBig,
            HttpStatusCode.InsufficientStorage => CloudError.NoSpace,
            _ => CloudError.Server,
        };
        var text = kind switch
        {
            CloudError.NoSpace => "на Яндекс Диске нет места",
            CloudError.Auth => $"нет доступа к Яндекс Диску ({detail})",
            _ => $"Яндекс Диск ответил {code}{(detail.Length > 0 ? ": " + detail : "")}",
        };
        return new CloudException(kind, $"{what}: {text}", code);
    }

    static async Task<T> JsonAsync<T>(HttpResponseMessage r, CancellationToken ct) =>
        (await JsonSerializer.DeserializeAsync<T>(await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false))!;

    // ---- запросы -------------------------------------------------------------

    public async Task<YaDisk> DiskAsync(CancellationToken ct = default)
    {
        using var r = await SendAsync(() => new(HttpMethod.Get, ApiBase + "/"), ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, "Сведения о диске").ConfigureAwait(false);
        return await JsonAsync<YaDisk>(r, ct).ConfigureAwait(false);
    }

    /// <summary>Сведения о файле или папке; null — не найдено.</summary>
    public async Task<YaItem?> MetaAsync(string path, CancellationToken ct = default)
    {
        using var r = await SendAsync(() => new(HttpMethod.Get,
            $"{ApiBase}/resources?path={Q(path)}&limit=0"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, path).ConfigureAwait(false);
        return await JsonAsync<YaItem>(r, ct).ConfigureAwait(false);
    }

    /// <summary>Содержимое папки целиком (постранично); null — папки нет.</summary>
    public async Task<List<YaItem>?> ListAsync(string path, CancellationToken ct = default)
    {
        const int page = 1000;
        var all = new List<YaItem>();
        for (int offset = 0; ; offset += page)
        {
            using var r = await SendAsync(() => new(HttpMethod.Get,
                $"{ApiBase}/resources?path={Q(path)}&limit={page}&offset={offset}"), ct).ConfigureAwait(false);
            if (r.StatusCode == HttpStatusCode.NotFound) return null;
            if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, path).ConfigureAwait(false);
            var item = await JsonAsync<YaItem>(r, ct).ConfigureAwait(false);
            var items = item.Embedded?.Items ?? new();
            all.AddRange(items);
            if (items.Count < page) return all;
        }
    }

    /// <summary>Создаёт папку. False — уже существует.</summary>
    public async Task<bool> MkdirAsync(string path, CancellationToken ct = default)
    {
        using var r = await SendAsync(() => new(HttpMethod.Put, $"{ApiBase}/resources?path={Q(path)}"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.Created) return true;
        if (r.StatusCode == HttpStatusCode.Conflict && await MetaAsync(path, ct).ConfigureAwait(false) is { IsDir: true }) return false;
        throw await ErrorAsync(r, $"Создание папки {path}").ConfigureAwait(false);
    }

    public async Task MoveAsync(string from, string to, CancellationToken ct = default)
    {
        using var r = await SendAsync(() => new(HttpMethod.Post,
            $"{ApiBase}/resources/move?from={Q(from)}&path={Q(to)}&overwrite=false"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.Accepted) { await WaitOperationAsync(r, $"Переименование {from}", ct).ConfigureAwait(false); return; }
        if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, $"Переименование {from} → {to}").ConfigureAwait(false);
    }

    /// <summary>Удаляет в корзину Яндекс Диска. Отсутствующий файл — не ошибка.</summary>
    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        using var r = await SendAsync(() => new(HttpMethod.Delete,
            $"{ApiBase}/resources?path={Q(path)}&permanently=false"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return;
        if (r.StatusCode == HttpStatusCode.Accepted) { await WaitOperationAsync(r, $"Удаление {path}", ct).ConfigureAwait(false); return; }
        if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, $"Удаление {path}").ConfigureAwait(false);
    }

    /// <summary>Ссылка для загрузки нового файла.</summary>
    public async Task<string> UploadLinkAsync(string path, CancellationToken ct = default)
    {
        using var r = await SendAsync(() => new(HttpMethod.Get,
            $"{ApiBase}/resources/upload?path={Q(path)}&overwrite=false"), ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, $"Загрузка {path}").ConfigureAwait(false);
        return (await JsonAsync<YaLink>(r, ct).ConfigureAwait(false)).Href;
    }

    /// <summary>Загружает поток по ссылке. Ссылка подписана, токен не нужен.</summary>
    public async Task<HttpResponseMessage> PutAsync(string href, HttpContent content, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, href) { Content = content };
        return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    async Task WaitOperationAsync(HttpResponseMessage accepted, string what, CancellationToken ct)
    {
        var link = await JsonAsync<YaLink>(accepted, ct).ConfigureAwait(false);
        for (int i = 0; i < 600; i++)
        {
            using var r = await SendAsync(() => new(HttpMethod.Get, link.Href), ct).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, what).ConfigureAwait(false);
            var st = await JsonAsync<YaStatus>(r, ct).ConfigureAwait(false);
            if (st.Status == "success") return;
            if (st.Status == "failed") throw new CloudException(CloudError.Server, $"{what}: операция не выполнена");
            await Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        throw new CloudException(CloudError.Server, $"{what}: операция не завершилась за 10 минут");
    }
}
