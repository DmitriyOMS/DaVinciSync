using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace DaVinciSync.Core.Tests;

/// <summary>
/// Поддельный Яндекс Диск в памяти: те запросы REST API, которыми пользуется
/// программа. Пути — «disk:/папка/файл», регистр имён различается, как в облаке.
/// </summary>
public sealed class FakeYandex : HttpMessageHandler
{
    public sealed class Node
    {
        public bool Dir;
        public byte[] Data = Array.Empty<byte>();
        public DateTimeOffset Modified = DateTimeOffset.UtcNow;
    }

    public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal) { ["/"] = new Node { Dir = true } };
    readonly Dictionary<string, string> _uploads = new();
    public long Total = 10L << 30, MaxFile = 1L << 30;
    public string Token = "good";
    public int Fail429 = 0;           // столько ближайших запросов к API ответят 429
    public int FailUploadNetwork = 0; // столько ближайших загрузок оборвутся
    public int Requests;
    public bool HideSha;              // Яндекс ещё не посчитал сумму
    public Action? OnUpload;          // вызывается после приёма загрузки
    public TimeSpan AcceptDelay;      // пауза перед ответом на загрузку
    public bool Accept202;            // ответ 202: файл появится позже
    readonly Dictionary<string, (Node Node, int After)> _late = new();
    public readonly List<string> Log = new();

    static string Norm(string p)
    {
        if (p.StartsWith("disk:")) p = p[5..];
        p = "/" + p.Trim('/');
        return p;
    }

    static string Parent(string p) => p == "/" ? "/" : (p[..p.LastIndexOf('/')] is var x && x.Length == 0 ? "/" : x);

    public void PutFile(string path, string text, DateTimeOffset? modified = null)
    {
        path = Norm(path);
        EnsureDirs(Parent(path));
        Nodes[path] = new Node { Data = Encoding.UTF8.GetBytes(text), Modified = modified ?? DateTimeOffset.UtcNow };
    }

    public void EnsureDirs(string path)
    {
        path = Norm(path);
        var cur = "";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            cur += "/" + part;
            if (!Nodes.ContainsKey(cur)) Nodes[cur] = new Node { Dir = true };
        }
    }

    public string? Text(string path) => Nodes.TryGetValue(Norm(path), out var n) && !n.Dir ? Encoding.UTF8.GetString(n.Data) : null;

    public List<string> Files(string under) => Nodes
        .Where(kv => !kv.Value.Dir && kv.Key.StartsWith(Norm(under) + "/"))
        .Select(kv => kv.Key[(Norm(under).Length + 1)..]).OrderBy(x => x, StringComparer.Ordinal).ToList();

    long Used => Nodes.Values.Sum(n => (long)n.Data.Length);

    static HttpResponseMessage Json(HttpStatusCode code, object body) => new(code)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    static HttpResponseMessage Err(HttpStatusCode code, string msg) => Json(code, new { error = code.ToString(), message = msg });

    object Meta(string path, int limit = 0, int offset = 0)
    {
        var n = Nodes[path];
        var name = path == "/" ? "disk" : path[(path.LastIndexOf('/') + 1)..];
        var d = new Dictionary<string, object?>
        {
            ["name"] = name, ["path"] = "disk:" + path, ["type"] = n.Dir ? "dir" : "file",
            ["modified"] = n.Modified.ToString("o"),
        };
        if (!n.Dir)
        {
            d["size"] = n.Data.LongLength;
            if (!HideSha)
            {
                d["sha256"] = Convert.ToHexString(SHA256.HashData(n.Data)).ToLowerInvariant();
                d["md5"] = Convert.ToHexString(MD5.HashData(n.Data)).ToLowerInvariant();
            }
        }
        else if (limit > 0)
        {
            var kids = Nodes.Keys.Where(k => k != "/" && Parent(k) == path).OrderBy(k => k, StringComparer.Ordinal).ToList();
            d["_embedded"] = new
            {
                items = kids.Skip(offset).Take(limit).Select(k => Meta(k)).ToList(),
                total = kids.Count,
            };
        }
        return d;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Requests++;
        var url = req.RequestUri!;
        var q = HttpUtility.ParseQueryString(url.Query);
        Log.Add($"{req.Method} {url.AbsolutePath} {q["path"] ?? q["from"]}");

        // загрузка по подписанной ссылке
        if (url.Host == "upload.fake")
        {
            if (FailUploadNetwork > 0) { FailUploadNetwork--; throw new HttpRequestException("обрыв"); }
            var target = _uploads[url.AbsolutePath.Trim('/')];
            var data = await req.Content!.ReadAsByteArrayAsync(ct);
            if (Used + data.Length > Total) return Err(HttpStatusCode.InsufficientStorage, "нет места");
            if (Accept202)
            {
                // данные приняты, файл появится на Диске после нескольких запросов
                _late[target] = (new Node { Data = data }, 2);
                OnUpload?.Invoke();
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            Nodes[target] = new Node { Data = data };
            OnUpload?.Invoke();
            if (AcceptDelay > TimeSpan.Zero) await Task.Delay(AcceptDelay, ct);   // Яндекс «обрабатывает» файл
            return new HttpResponseMessage(HttpStatusCode.Created);
        }

        if (req.Headers.Authorization?.Parameter != Token) return Err(HttpStatusCode.Unauthorized, "токен недействителен");
        if (Fail429 > 0) { Fail429--; return Err(HttpStatusCode.TooManyRequests, "слишком много запросов"); }

        var api = url.AbsolutePath.Replace("/v1/disk", "");
        var path = q["path"] is { } p ? Norm(p) : "";
        foreach (var k in _late.Keys.ToList())
        {
            var (node, after) = _late[k];
            if (after <= 0) { Nodes[k] = node; _late.Remove(k); }
            else _late[k] = (node, after - 1);
        }
        switch (req.Method.Method, api)
        {
            case ("GET", "/" or ""):
                return Json(HttpStatusCode.OK, new { total_space = Total, used_space = Used, max_file_size = MaxFile, user = new { login = "tester", display_name = "Тест" } });

            case ("GET", "/resources"):
                if (!Nodes.ContainsKey(path)) return Err(HttpStatusCode.NotFound, "не найдено");
                return Json(HttpStatusCode.OK, Meta(path, int.Parse(q["limit"] ?? "20"), int.Parse(q["offset"] ?? "0")));

            case ("PUT", "/resources"):
                if (Nodes.ContainsKey(path)) return Err(HttpStatusCode.Conflict, "уже есть");
                if (!Nodes.TryGetValue(Parent(path), out var par) || !par.Dir) return Err(HttpStatusCode.Conflict, "нет родительской папки");
                Nodes[path] = new Node { Dir = true };
                return Json(HttpStatusCode.Created, new { href = "x" });

            case ("GET", "/resources/upload"):
                if (Nodes.ContainsKey(path)) return Err(HttpStatusCode.Conflict, "уже есть");
                if (!Nodes.TryGetValue(Parent(path), out var up) || !up.Dir) return Err(HttpStatusCode.Conflict, "нет родительской папки");
                var id = Guid.NewGuid().ToString("N");
                _uploads[id] = path;
                return Json(HttpStatusCode.OK, new { href = $"https://upload.fake/{id}", method = "PUT" });

            case ("POST", "/resources/move"):
            {
                var from = Norm(q["from"]!);
                if (!Nodes.ContainsKey(from)) return Err(HttpStatusCode.NotFound, "не найдено");
                if (Nodes.ContainsKey(path)) return Err(HttpStatusCode.Conflict, "уже есть");
                foreach (var k in Nodes.Keys.Where(k => k == from || k.StartsWith(from + "/")).ToList())
                {
                    Nodes[path + k[from.Length..]] = Nodes[k];
                    Nodes.Remove(k);
                }
                return Json(HttpStatusCode.Created, new { href = "x" });
            }

            case ("DELETE", "/resources"):
                if (!Nodes.ContainsKey(path)) return Err(HttpStatusCode.NotFound, "не найдено");
                foreach (var k in Nodes.Keys.Where(k => k == path || k.StartsWith(path + "/")).ToList()) Nodes.Remove(k);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        return Err(HttpStatusCode.BadRequest, $"не поддерживается: {req.Method} {api}");
    }
}
