using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DaVinciSync.Core.Cloud;

/// <summary>
/// Папка на Яндекс Диске как назначение. Правила те же, что для локальной папки:
/// запись во временный файл, проверка суммы, перенос прежней версии в _OLD
/// переименованием. Яндекс Диск не хранит дату изменения файла, поэтому сверка
/// идёт по учёту и сумме SHA-256, которую считает сам Яндекс.
/// Содержимое папок кэшируется на время запуска, чтобы не спрашивать облако
/// о каждом файле.
/// </summary>
public sealed class YandexStorage : IDestStorage
{
    const int Chunk = 1 << 20;

    readonly YandexClient _api;
    readonly Dictionary<string, Dictionary<string, YaItem>?> _dirs = new(StringComparer.Ordinal);
    YaDisk? _disk;
    CancellationToken _ct;

    /// <summary>Сколько ждать подтверждения Яндекса после отправки всех данных файла.</summary>
    public static TimeSpan AcceptTimeout { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>Остановка запуска прерывает и запросы к облаку.</summary>
    public void SetCancellation(CancellationToken ct) => _ct = ct;

    public string Root { get; }
    public bool IsCloud => true;
    public string? UnavailableReason { get; private set; }

    /// <param name="root">Путь папки на диске: «/Архив/Фото».</param>
    public YandexStorage(YandexClient api, string root)
    {
        _api = api;
        Root = "/" + root.Replace('\\', '/').Trim('/');
    }

    static T Wait<T>(Task<T> t) => t.GetAwaiter().GetResult();
    static void Wait(Task t) => t.GetAwaiter().GetResult();

    public string ApiPath(string rel)
    {
        var r = rel.Trim('/');
        var root = Root == "/" ? "" : Root;
        return "disk:" + (r.Length == 0 ? (root.Length == 0 ? "/" : root) : root + "/" + r);
    }

    static (string Parent, string Name) Split(string rel)
    {
        var idx = rel.LastIndexOf('/');
        return idx < 0 ? ("", rel) : (rel[..idx], rel[(idx + 1)..]);
    }

    // ---- кэш содержимого папок -------------------------------------------------

    Dictionary<string, YaItem>? Listing(string dirRel)
    {
        if (_dirs.TryGetValue(dirRel, out var cached)) return cached;
        var items = Wait(_api.ListAsync(ApiPath(dirRel), _ct));
        var map = items?.ToDictionary(i => i.Name, StringComparer.Ordinal);
        _dirs[dirRel] = map;
        return map;
    }

    YaItem? Find(string rel, bool ignoreCase = false)
    {
        var (parent, name) = Split(rel);
        var list = Listing(parent);
        if (list == null) return null;
        if (list.TryGetValue(name, out var it)) return it;
        return ignoreCase ? list.Values.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) : null;
    }

    void Remember(string rel, YaItem item)
    {
        var (parent, name) = Split(rel);
        item.Name = name;
        if (_dirs.TryGetValue(parent, out var list) && list != null) list[name] = item;
        // Папка могла быть запомнена как несуществующая (null) — теперь она есть и пуста.
        if (item.IsDir && (!_dirs.TryGetValue(rel, out var known) || known == null)) _dirs[rel] = new(StringComparer.Ordinal);
    }

    void Forget(string rel)
    {
        var (parent, name) = Split(rel);
        if (_dirs.TryGetValue(parent, out var list) && list != null) list.Remove(name);
    }

    // ---- IDestStorage ----------------------------------------------------------

    public bool Available()
    {
        try
        {
            _disk = Wait(_api.DiskAsync(_ct));
            var root = Wait(_api.MetaAsync(ApiPath(""), _ct));
            if (root == null) { UnavailableReason = $"папка {Root} на Яндекс Диске не найдена"; return false; }
            if (!root.IsDir) { UnavailableReason = $"{Root} на Яндекс Диске — не папка"; return false; }
            UnavailableReason = null;
            return true;
        }
        catch (CloudException e)
        {
            UnavailableReason = e.Kind == CloudError.Auth
                ? $"требуется повторный вход в Яндекс Диск ({_api.Account})"
                : e.Message;
            return false;
        }
    }

    public FileRec? Stat(string rel)
    {
        var it = Find(rel);
        return it == null || it.IsDir ? null : new FileRec(rel, it.Size, it.Modified.ToUnixTimeMilliseconds() / 1000.0, Sha256: it.Sha256);
    }

    public bool Exists(string rel) => Find(rel) != null;

    public string? ActualRel(string rel)
    {
        var it = Find(rel, ignoreCase: true);
        if (it == null) return null;
        var (parent, _) = Split(rel);
        return parent.Length == 0 ? it.Name : parent + "/" + it.Name;
    }

    public void MakeDirs(string rel)
    {
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cur = "";
        foreach (var p in parts)
        {
            cur = cur.Length == 0 ? p : cur + "/" + p;
            var existing = Find(cur, ignoreCase: true);
            if (existing != null)
            {
                if (!existing.IsDir) throw new CloudException(CloudError.Conflict, $"{cur}: на Яндекс Диске уже есть файл с таким именем");
                // в облаке папка может отличаться регистром — продолжаем с её настоящим именем
                var (parent, _) = Split(cur);
                cur = parent.Length == 0 ? existing.Name : parent + "/" + existing.Name;
                continue;
            }
            Wait(_api.MkdirAsync(ApiPath(cur), _ct));
            Remember(cur, new YaItem { Type = "dir", Modified = DateTimeOffset.UtcNow });
        }
    }

    public void Rename(string fromRel, string toRel)
    {
        Wait(_api.MoveAsync(ApiPath(fromRel), ApiPath(toRel), _ct));
        var it = Find(fromRel);
        Forget(fromRel);
        if (it != null) Remember(toRel, it);
        else _dirs.Remove(Split(toRel).Parent);   // кэш не знал файл — перечитать папку при надобности
    }

    public void Delete(string rel)
    {
        Wait(_api.DeleteAsync(ApiPath(rel), _ct));
        Forget(rel);
    }

    public long FreeBytes()
    {
        _disk ??= Wait(_api.DiskAsync(_ct));
        return Math.Max(0, _disk.TotalSpace - _disk.UsedSpace);
    }

    public string TempRelFor(string rel)
    {
        var (parent, _) = Split(rel);
        var name = $"~sync.{Guid.NewGuid():N}.tmp";
        return parent.Length == 0 ? name : parent + "/" + name;
    }

    /// <summary>Шаг 1: загружает источник во временный файл, считая SHA-256 на лету.</summary>
    public string WriteFromSource(string srcPath, string tmpRel, long srcSize, double srcMtime, CancellationToken ct,
                                  Action<long>? progress = null)
    {
        _disk ??= Wait(_api.DiskAsync(ct));
        if (_disk.MaxFileSize > 0 && srcSize > _disk.MaxFileSize)
            throw new SkipFileException($"файл больше допустимого для Яндекс Диска размера ({srcSize / 1024 / 1024} МБ)");

        string? digest = null;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var href = Wait(_api.UploadLinkAsync(ApiPath(tmpRel), ct));
                using var fin = Scanner.Opener(srcPath);
                // Сторож: когда все данные отправлены, Яндекс ещё проверяет и сохраняет файл
                // (у больших файлов — минуты). Ждём ответа не дольше AcceptTimeout.
                using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var hashing = new HashingStream(fin, progress, ct, () => watchdog.CancelAfter(AcceptTimeout));
                using var content = new StreamContent(hashing, Chunk);
                content.Headers.ContentLength = srcSize;
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                HttpResponseMessage r;
                try { r = Wait(_api.PutAsync(href, content, watchdog.Token)); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && hashing.Finished)
                {
                    // Ответа нет, но файл мог уже появиться на Диске.
                    var landed = Wait(_api.MetaAsync(ApiPath(tmpRel), ct));
                    if (landed != null && landed.Size == srcSize) { digest = hashing.Digest(); break; }
                    throw new HttpRequestException("Яндекс Диск не подтвердил приём файла");
                }
                using var _r = r;
                if (r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Accepted or HttpStatusCode.OK)
                {
                    digest = hashing.Digest();
                    break;
                }
                var err = Wait(YandexClient.ErrorAsync(r, tmpRel));
                if (err.Kind == CloudError.TooBig) throw new SkipFileException("файл больше допустимого для Яндекс Диска размера");
                if (err.Kind is CloudError.Server && attempt + 1 < YandexClient.Attempts) { Pause(attempt, ct); continue; }
                throw err;
            }
            catch (HttpRequestException) when (attempt + 1 < YandexClient.Attempts)
            {
                // кратковременный обрыв: загрузка начинается заново по новой ссылке
                TryDelete(tmpRel);
                Pause(attempt, ct);
            }
            catch (HttpRequestException e)
            {
                TryDelete(tmpRel);
                throw new CloudException(CloudError.Network, "Обрыв связи при загрузке на Яндекс Диск: " + e.Message);
            }
            catch
            {
                TryDelete(tmpRel);
                throw;
            }
        }

        var fi = new FileInfo(srcPath);
        if (fi.Length != srcSize || Math.Abs(Paths.Mtime(fi) - srcMtime) > 1e-3)
        {
            TryDelete(tmpRel);
            throw new SourceChangedException(srcPath);
        }
        // Сведения о загруженном файле — в кэш (сумма нужна для проверки).
        try
        {
            // Ответ 202: данные приняты, но файл появится на Диске чуть позже — подождать.
            YaItem? meta = null;
            var until = DateTime.UtcNow + AcceptTimeout;
            while ((meta = Wait(_api.MetaAsync(ApiPath(tmpRel), ct))) == null && DateTime.UtcNow < until)
                Wait(_api.Delay(TimeSpan.FromSeconds(2), ct));
            if (meta == null) throw new CloudException(CloudError.Server, $"{tmpRel}: файл не появился на Яндекс Диске после загрузки");
            Remember(tmpRel, meta);
        }
        catch
        {
            TryDelete(tmpRel);   // остановка или обрыв сразу после загрузки — временный файл не оставляем
            throw;
        }
        return digest;
    }

    void Pause(int attempt, CancellationToken ct) =>
        Wait(_api.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt))), ct));

    void TryDelete(string rel)
    {
        // Уборка временного файла — даже после остановки, но не дольше 10 секунд.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { Wait(_api.DeleteAsync(ApiPath(rel), cts.Token)); } catch { }
        Forget(rel);
    }

    /// <summary>Сумма SHA-256, посчитанная Яндекс Диском. Скачивать файл не нужно.
    /// Сразу после загрузки большого файла Яндекс считает сумму не мгновенно — ждём
    /// до 30 секунд, потом сообщаем HashPending (движок сверит размер).</summary>
    public string Hash(string rel, Action<long>? progress = null, CancellationToken ct = default)
    {
        for (int i = 0; ; i++)
        {
            var cached = Find(rel);
            var meta = !string.IsNullOrEmpty(cached?.Sha256) ? cached : Wait(_api.MetaAsync(ApiPath(rel), ct));
            if (meta == null) throw new CloudException(CloudError.NotFound, $"{rel}: файл не найден на Яндекс Диске");
            if (!string.IsNullOrEmpty(meta.Sha256))
            {
                Remember(rel, meta);
                progress?.Invoke(meta.Size);
                return meta.Sha256.ToLowerInvariant();
            }
            if (i >= 30) throw new CloudException(CloudError.HashPending, $"{rel}: Яндекс Диск ещё не посчитал контрольную сумму");
            Wait(_api.Delay(TimeSpan.FromSeconds(1), ct));
        }
    }
}

/// <summary>Поток чтения, который считает SHA-256 и сообщает о ходе.</summary>
sealed class HashingStream(Stream inner, Action<long>? progress, CancellationToken ct, Action? onEnd = null) : Stream
{
    readonly IncrementalHash _h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    long _done;

    /// <summary>Все данные прочитаны (и отданы на отправку).</summary>
    public bool Finished { get; private set; }

    void End()
    {
        if (Finished) return;
        Finished = true;
        onEnd?.Invoke();
    }

    public string Digest() => Convert.ToHexString(_h.GetHashAndReset()).ToLowerInvariant();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ct.ThrowIfCancellationRequested();
        var n = inner.Read(buffer, offset, count);
        if (n > 0)
        {
            _h.AppendData(buffer, offset, n);
            _done += n;
            progress?.Invoke(_done);
        }
        else End();
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        ct.ThrowIfCancellationRequested();
        var n = await inner.ReadAsync(buffer, token).ConfigureAwait(false);
        if (n > 0)
        {
            _h.AppendData(buffer.Span[..n]);
            _done += n;
            progress?.Invoke(_done);
        }
        else End();
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => _done; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    // HttpClient закрывает поток после отправки, а сумма нужна после этого,
    // поэтому IncrementalHash здесь не освобождается (он не держит неуправляемых ресурсов дольше GC).
}
