using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DaVinciSync.Core;

/// <summary>Файл источника занят другой программой (в него могут писать).</summary>
public sealed class LockedException(string path) : Exception(path) { }

/// <summary>Файл источника изменился во время копирования.</summary>
public sealed class SourceChangedException(string path) : Exception(path) { }

/// <param name="Sha256">Сумма, которую сообщает облако (у локальных файлов — null).</param>
public sealed record FileRec(string Rel, long Size, double Mtime, string? Sha256 = null);

public static class Paths
{
    public const int MaxName = 255;

    /// <summary>Ключ пути: Windows не различает регистр, разделитель — '/'.</summary>
    public static string Key(string rel) => rel.Replace('\\', '/').ToLowerInvariant();

    public static double Mtime(FileSystemInfo fi) =>
        (fi.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;

    public static DateTime FromMtime(double t) => DateTime.UnixEpoch.AddSeconds(t);

    public static bool NameTooLong(string rel) => rel.Split('/').Any(p => p.Length > MaxName);

    public static string Combine(string root, string rel) =>
        Path.Combine(new[] { root }.Concat(rel.Split('/', StringSplitOptions.RemoveEmptyEntries)).ToArray());
}

public static class Scanner
{
    /// <summary>Обход папки без захода в символические ссылки и точки соединения.</summary>
    public static (List<FileRec> Files, List<string> Dirs, List<string> Errors) Scan(string root)
    {
        var files = new List<FileRec>();
        var dirs = new List<string>();
        var errors = new List<string>();
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };
        var stack = new Stack<(DirectoryInfo Dir, string Rel)>();
        stack.Push((new DirectoryInfo(root), ""));
        while (stack.Count > 0)
        {
            var (dir, rel) = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = dir.EnumerateFileSystemInfos("*", opts).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{dir.FullName}: {e.Message}");
                continue;
            }
            foreach (var e in entries)
            {
                if (e.LinkTarget != null) continue;      // ссылка или точка соединения
                var r = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                if (e is DirectoryInfo d)
                {
                    dirs.Add(r);
                    stack.Push((d, r));
                }
                else if (e is FileInfo f)
                {
                    files.Add(new FileRec(r, f.Length, Paths.Mtime(f)));
                }
            }
        }
        return (files, dirs, errors);
    }

    /// <summary>Открывает файл источника с запретом записи для других программ.
    /// Если кто-то уже держит его открытым на запись — LockedException.</summary>
    public static FileStream OpenSource(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        }
        catch (IOException e) when (IsSharingViolation(e))
        {
            throw new LockedException(path);
        }
    }

    static bool IsSharingViolation(IOException e)
    {
        var code = e.HResult & 0xFFFF;
        return code is 32 or 33;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
    }

    /// <summary>Подменяется в тестах.</summary>
    internal static Func<string, FileStream> Opener = OpenSource;
}

public interface IDestStorage
{
    string Root { get; }
    /// <summary>Облако: дату изменения не хранит, сверка идёт по сумме.</summary>
    bool IsCloud => false;
    /// <summary>Почему назначение недоступно (после Available() == false).</summary>
    string? UnavailableReason => null;
    /// <summary>Токен остановки запуска (облако прерывает по нему запросы).</summary>
    void SetCancellation(CancellationToken ct) { }
    bool Available();
    FileRec? Stat(string rel);
    bool Exists(string rel);
    string? ActualRel(string rel);
    void MakeDirs(string rel);
    void Rename(string fromRel, string toRel);
    void Delete(string rel);
    long FreeBytes();
    string TempRelFor(string rel);
    /// <param name="progress">Вызывается по ходу записи: сколько байт уже записано.</param>
    string WriteFromSource(string srcPath, string tmpRel, long srcSize, double srcMtime, CancellationToken ct,
                           Action<long>? progress = null);
    /// <param name="progress">Вызывается по ходу чтения: сколько байт уже прочитано.</param>
    string Hash(string rel, Action<long>? progress = null, CancellationToken ct = default);
}

/// <summary>Локальная или сетевая папка назначения.</summary>
public sealed class LocalStorage(string root) : IDestStorage
{
    const int Chunk = 1 << 20;
    public string Root { get; } = root;

    public string Abs(string rel) => Paths.Combine(Root, rel);

    public bool Available() => Directory.Exists(Root);

    public FileRec? Stat(string rel)
    {
        var fi = new FileInfo(Abs(rel));
        return fi.Exists ? new FileRec(rel, fi.Length, Paths.Mtime(fi)) : null;
    }

    public bool Exists(string rel) => File.Exists(Abs(rel)) || Directory.Exists(Abs(rel));

    /// <summary>Путь с тем регистром последнего компонента, что реально на диске.</summary>
    public string? ActualRel(string rel)
    {
        var idx = rel.LastIndexOf('/');
        var parent = idx < 0 ? "" : rel[..idx];
        var name = idx < 0 ? rel : rel[(idx + 1)..];
        var dir = parent.Length == 0 ? Root : Abs(parent);
        if (!Directory.Exists(dir)) return null;
        string? found = null;
        try
        {
            foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (e.Name == name) { found = e.Name; break; }
                if (found == null && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) found = e.Name;
            }
        }
        catch (IOException) { return null; }
        if (found == null) return null;
        return parent.Length == 0 ? found : parent + "/" + found;
    }

    public void MakeDirs(string rel) => Directory.CreateDirectory(Abs(rel));

    public void Rename(string fromRel, string toRel) => File.Move(Abs(fromRel), Abs(toRel), overwrite: false);

    public void Delete(string rel)
    {
        try { File.Delete(Abs(rel)); } catch (DirectoryNotFoundException) { }
    }

    public long FreeBytes() =>
        GetDiskFreeSpaceEx(Root, out var free, out _, out _) ? (long)free : long.MaxValue;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceEx(string dir, out ulong freeForUser, out ulong total, out ulong totalFree);

    public string TempRelFor(string rel)
    {
        var idx = rel.LastIndexOf('/');
        var name = $"~sync.{Guid.NewGuid():N}.tmp";
        return idx < 0 ? name : rel[..idx] + "/" + name;
    }

    /// <summary>Шаг 1: копирует источник во временный файл, считая sha256 на лету.
    /// Проверяет, что источник не менялся во время чтения.</summary>
    public string WriteFromSource(string srcPath, string tmpRel, long srcSize, double srcMtime, CancellationToken ct,
                                  Action<long>? progress = null)
    {
        var dst = Abs(tmpRel);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[Chunk];
        try
        {
            using (var fin = Scanner.Opener(srcPath))
            using (var fout = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, Chunk))
            {
                int n;
                long done = 0;
                while ((n = fin.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    h.AppendData(buf, 0, n);
                    fout.Write(buf, 0, n);
                    done += n;
                    progress?.Invoke(done);
                }
                fout.Flush(true);
            }
            var fi = new FileInfo(srcPath);
            if (fi.Length != srcSize || Math.Abs(Paths.Mtime(fi) - srcMtime) > 1e-3)
                throw new SourceChangedException(srcPath);
            File.SetLastWriteTimeUtc(dst, Paths.FromMtime(srcMtime));
            return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
        }
        catch
        {
            Delete(tmpRel);
            throw;
        }
    }

    public string Hash(string rel, Action<long>? progress = null, CancellationToken ct = default)
    {
        using var fs = new FileStream(Abs(rel), FileMode.Open, FileAccess.Read, FileShare.Read, Chunk, FileOptions.SequentialScan);
        if (progress == null) return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[Chunk];
        int n;
        long done = 0;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            h.AppendData(buf, 0, n);
            done += n;
            progress(done);
        }
        return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
    }

    public static bool IsNoSpace(IOException e)
    {
        var code = e.HResult & 0xFFFF;
        return code is 39 or 112;   // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL
    }
}
