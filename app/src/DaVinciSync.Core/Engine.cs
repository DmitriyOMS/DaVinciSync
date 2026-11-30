using System.Text.Json;
using DaVinciSync.Core.Cloud;

namespace DaVinciSync.Core;

public enum RunMode { Manual, Scheduled }

public enum Answer { Yes, YesAll, No, Cancel }

public sealed record DestEntry(string DestPath, double SourceMtime, double DestMtime);

/// <summary>Обратные вызовы интерфейса. Вызываются из фонового потока —
/// реализация сама переносит их в поток окна.</summary>
public interface IEngineUi
{
    Answer ConfirmReplace(string rel, IReadOnlyList<DestEntry> entries);
    Answer ConfirmDestNewer(string rel, IReadOnlyList<DestEntry> entries);
    bool ConfirmThreshold(Source source, int missing, int total);
    void Progress(ProgressEvent e);
    void Notify(string title, string text);
}

public class SilentUi : IEngineUi
{
    public virtual Answer ConfirmReplace(string rel, IReadOnlyList<DestEntry> entries) => Answer.Yes;
    public virtual Answer ConfirmDestNewer(string rel, IReadOnlyList<DestEntry> entries) => Answer.No;
    public virtual bool ConfirmThreshold(Source source, int missing, int total) => false;
    public virtual void Progress(ProgressEvent e) { }
    public virtual void Notify(string title, string text) { }
}

/// <summary>FileBytes — ход внутри файла: Bytes — сколько обработано, Act — "copy" (запись)
/// или "verify" (проверка копии). FileDone с Act = "skip" — файл из плана пропущен.</summary>
public enum ProgressKind { ProjectStarted, Planned, DestSkipped, FileStarted, FileBytes, FileDone, ProjectFinished }

public sealed record ProgressEvent(ProgressKind Kind, string Project, string? Dest = null, string? Rel = null,
                                   long Bytes = 0, int Files = 0, Report? Report = null,
                                   IReadOnlyDictionary<string, int>? FilesPerDest = null, string? Act = null,
                                   IReadOnlyCollection<string>? CloudDests = null, long VerifyBytes = 0);

public sealed class Report
{
    public int Copied, Replaced, MovedToOld, Skipped, Errors;
    public bool Cancelled;
    public List<string> Warnings { get; } = new();
    public List<string> ErrorMessages { get; } = new();
}

public sealed class Engine
{
    public const double MtimeTolerance = 2.0;
    public const int VerifyAttempts = 3;
    public const int OldKeep = 3;
    public const double ThresholdShare = 0.20;
    public const int ThresholdMin = 50;

    readonly Database _db;
    readonly IEngineUi _ui;
    readonly Func<double> _now;
    readonly Func<Destination, IDestStorage?> _storageFactory;
    Dictionary<string, bool>? _thresholdCache;

    /// <summary>Подменяется в тестах для проверки сбоя записи (null — обычная проверка).</summary>
    internal Func<IDestStorage, string, string, bool>? Verify;

    /// <summary>Шаг 2: перечитывает временный файл и сравнивает сумму с источником.</summary>
    bool VerifyWithProgress(IDestStorage st, string tmp, string expected, long size, Action<long> progress, CancellationToken ct)
    {
        if (Verify != null) return Verify(st, tmp, expected);
        try { return st.Hash(tmp, progress, ct) == expected; }
        catch (CloudException e) when (e.Kind == CloudError.HashPending)
        {
            // Облако ещё считает сумму большого файла. Загрузка подтверждена сервером,
            // сверяем размер; сумма будет сверена при следующем запуске.
            return st.Stat(tmp)?.Size == size;
        }
        catch (IOException) when (!ct.IsCancellationRequested) { return false; }
    }

    bool _fileDoneSent;

    /// <summary>Сообщает о ходе внутри файла не чаще пяти раз в секунду.</summary>
    Action<long> BytesReporter(string project, Action a, string phase)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long size = a.Cand?.Info.Size ?? 0;
        return done =>
        {
            if (done < size && sw.ElapsedMilliseconds < 200) return;
            sw.Restart();
            _ui.Progress(new(ProgressKind.FileBytes, project, a.Dest.Path, a.Rel, done, Act: phase));
        };
    }

    public Engine(Database db, IEngineUi? ui = null, Func<double>? now = null,
                  Func<Destination, IDestStorage?>? storageFactory = null)
    {
        _db = db;
        _ui = ui ?? new SilentUi();
        _now = now ?? Clock.UnixNow;
        _storageFactory = storageFactory ?? (d => d.Kind == DestKind.Local ? new LocalStorage(d.Path) : null);
    }

    sealed class CancelProject : Exception { }

    sealed record Candidate(Source Source, string AbsPath, FileRec Info);

    enum Act { Copy, Replace, DestNewer, Delete, Forget, RenameCase, Adopt, Skip }

    sealed class Action(Act act, Destination dest, string rel, string key)
    {
        public Act Act = act;
        public Destination Dest = dest;
        public string Rel = rel;
        public string Key = key;
        public Candidate? Cand;
        public FileRec? DestInfo;
        public Tracked? Tracked;
        public string? ActualRel;
    }

    sealed record Group(string Name, List<Source> Sources);

    // ======================================================================

    public Report Run(Project project, RunMode mode, CancellationToken ct = default)
    {
        var rep = new Report();
        _thresholdCache = new();
        _db.PurgeLog(_now());
        Log(project, "info", "run_start", $"Запуск проекта ({(mode == RunMode.Manual ? "вручную" : "по расписанию")})");
        _ui.Progress(new(ProgressKind.ProjectStarted, project.Name));
        bool yesAllReplace = false, yesAllNewer = false;

        var (groups, available, filesByGroup, dirsByGroup) = ScanSources(project, mode, rep);

        var dests = new List<(Destination D, IDestStorage St)>();
        foreach (var d in project.Destinations.Where(d => d.Enabled))
        {
            var st = _storageFactory(d);
            if (st == null)
            {
                Warn(project, mode, rep, "dest_unavailable", $"Назначение {d.Path}: облака пока не поддерживаются, пропущено.");
                _ui.Progress(new(ProgressKind.DestSkipped, project.Name, d.Path));
                continue;
            }
            st.SetCancellation(ct);
            bool ok;
            try { ok = st.Available(); }
            catch (IOException) { ok = false; }
            if (!ok)
            {
                var why = st.UnavailableReason;
                Warn(project, mode, rep, "dest_unavailable",
                     why == null ? $"Назначение {d.Path} недоступно, копирование туда пропущено."
                                 : $"Назначение {DestName(d)}: {why}. Копирование туда пропущено.",
                     $"destunav:{d.Id}", why ?? "down");
                _ui.Progress(new(ProgressKind.DestSkipped, project.Name, d.Path));
                continue;
            }
            _db.ClearNotified($"destunav:{d.Id}");
            PrepareDest(project, d, st);
            dests.Add((d, st));
        }

        var perFile = new SortedDictionary<string, List<Action>>(StringComparer.Ordinal);
        foreach (var (d, st) in dests)
        {
            foreach (var a in PlanDest(project, mode, d, st, groups, available, filesByGroup, rep))
            {
                if (!perFile.TryGetValue(a.Key, out var list)) perFile[a.Key] = list = new();
                list.Add(a);
            }
            foreach (var (gname, dirs) in dirsByGroup)
                foreach (var rd in dirs)
                    try { st.MakeDirs(gname.Length == 0 ? rd : $"{gname}/{rd}"); } catch (IOException) { }
        }

        var noSpace = CheckSpace(project, mode, dests, perFile, rep);
        var failed = new HashSet<string>(noSpace);

        var counted = perFile.Values.SelectMany(v => v)
            .Where(a => !failed.Contains(a.Dest.Id) && a.Act is Act.Copy or Act.Replace or Act.DestNewer && a.Cand != null).ToList();
        var countedSet = counted.ToHashSet();
        // Проверка копии в облаке не читает файл заново (сумму сообщает облако),
        // поэтому второй проход по объёму есть только у локальных назначений.
        var cloudIds = dests.Where(x => x.St.IsCloud).Select(x => x.D.Id).ToHashSet();
        _ui.Progress(new(ProgressKind.Planned, project.Name,
            Files: counted.Count, Bytes: counted.Sum(a => a.Cand!.Info.Size),
            FilesPerDest: counted.GroupBy(a => a.Dest.Path).ToDictionary(g => g.Key, g => g.Count()),
            CloudDests: dests.Where(x => x.St.IsCloud).Select(x => x.D.Path).ToList(),
            VerifyBytes: counted.Where(a => !cloudIds.Contains(a.Dest.Id)).Sum(a => a.Cand!.Info.Size)));

        var storages = dests.ToDictionary(x => x.D.Id, x => x.St);
        try
        {
            foreach (var (key, all) in perFile)
            {
                if (ct.IsCancellationRequested) throw new CancelProject();
                var acts = all.Where(a => !failed.Contains(a.Dest.Id)).ToList();
                if (acts.Count == 0) continue;

                // один диалог на файл для всех назначений
                var repl = acts.Where(a => a.Act == Act.Replace).ToList();
                var newer = acts.Where(a => a.Act == Act.DestNewer).ToList();
                if (repl.Count > 0 && mode == RunMode.Manual && !yesAllReplace)
                {
                    var ans = _ui.ConfirmReplace(repl[0].Rel, repl.Select(Entry).ToList());
                    if (ans == Answer.Cancel) throw new CancelProject();
                    if (ans == Answer.YesAll) yesAllReplace = true;
                    if (ans == Answer.No) foreach (var a in repl) { a.Act = Act.Skip; rep.Skipped++; }
                }
                if (newer.Count > 0)
                {
                    if (mode == RunMode.Scheduled)
                    {
                        foreach (var a in newer)
                        {
                            Warn(project, mode, rep, "dest_newer", $"{a.Rel}: в назначении {a.Dest.Path} более новая версия, пропущено.",
                                 $"newer:{a.Dest.Id}:{a.Key}", a.DestInfo?.Mtime.ToString("R") ?? "");
                            a.Act = Act.Skip; rep.Skipped++;
                        }
                    }
                    else
                    {
                        var ans = yesAllNewer ? Answer.Yes : _ui.ConfirmDestNewer(newer[0].Rel, newer.Select(Entry).ToList());
                        if (ans == Answer.Cancel) throw new CancelProject();
                        if (ans == Answer.YesAll) yesAllNewer = true;
                        foreach (var a in newer)
                        {
                            if (ans is Answer.Yes or Answer.YesAll) a.Act = Act.Replace;
                            else { a.Act = Act.Skip; rep.Skipped++; }
                        }
                    }
                }

                // пропущенные файлы из плана тоже продвигают общий ход
                foreach (var a in acts.Where(a => a.Act == Act.Skip && countedSet.Contains(a)))
                    _ui.Progress(new(ProgressKind.FileDone, project.Name, a.Dest.Path, a.Rel, a.Cand!.Info.Size, Act: "skip"));

                foreach (var a in acts.Where(a => a.Act != Act.Skip))
                {
                    _fileDoneSent = false;
                    try
                    {
                        Execute(project, mode, a, storages[a.Dest.Id], rep, ct);
                        if (!_fileDoneSent && countedSet.Contains(a))
                            _ui.Progress(new(ProgressKind.FileDone, project.Name, a.Dest.Path, a.Rel, a.Cand!.Info.Size, Act: "skip"));
                    }
                    catch (OperationCanceledException) { throw new CancelProject(); }
                    catch (IOException) when (ct.IsCancellationRequested) { throw new CancelProject(); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        failed.Add(a.Dest.Id);
                        var reason = e is IOException io && LocalStorage.IsNoSpace(io) ? "нет места" : e.Message;
                        Error(project, rep, "dest_failed", $"Назначение {DestName(a.Dest)}: {reason}. Копирование туда прекращено.");
                    }
                }
            }
        }
        catch (CancelProject)
        {
            rep.Cancelled = true;
            Log(project, "warning", "cancelled", "Выполнение проекта остановлено пользователем");
        }

        foreach (var (d, st) in dests) WriteManifest(d, st);
        _db.Backup();
        Log(project, "info", "run_end",
            $"Готово: скопировано {rep.Copied}, заменено {rep.Replaced}, в _OLD {rep.MovedToOld}, пропущено {rep.Skipped}, ошибок {rep.Errors}");
        _ui.Progress(new(ProgressKind.ProjectFinished, project.Name, Report: rep));
        return rep;
    }

    // ======================================================================
    // Сканирование и объединение одноимённых источников
    // ======================================================================

    (Dictionary<string, Group>, Dictionary<string, bool>, Dictionary<string, Dictionary<string, List<Candidate>>>, Dictionary<string, List<string>>)
        ScanSources(Project project, RunMode mode, Report rep)
    {
        var groups = new Dictionary<string, Group>();
        var available = new Dictionary<string, bool>();
        foreach (var s in project.Sources)
        {
            // Папка попадает в назначение в папку со своим именем, отдельный файл — в корень.
            var gname = s.Kind == SourceKind.File ? "" : s.FolderName;
            var gk = gname.ToLowerInvariant();
            if (!groups.TryGetValue(gk, out var g)) groups[gk] = g = new Group(gname, new());
            g.Sources.Add(s);
            if (!s.Enabled) { available[s.Id] = false; continue; }
            // Для файла «недоступен» — нет папки, где он лежит; если папка есть, а файла нет — файл удалён.
            var ok = s.Kind == SourceKind.File
                ? Directory.Exists(Path.GetDirectoryName(s.Path))
                : Directory.Exists(s.Path);
            available[s.Id] = ok;
            if (!ok) Warn(project, mode, rep, "source_unavailable", $"Источник {s.Path} недоступен, пропущен.", $"srcunav:{s.Id}", "down");
            else _db.ClearNotified($"srcunav:{s.Id}");
        }

        var filesByGroup = new Dictionary<string, Dictionary<string, List<Candidate>>>();
        var dirsByGroup = new Dictionary<string, List<string>>();
        foreach (var (gk, g) in groups)
        {
            var files = new Dictionary<string, List<Candidate>>();
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in g.Sources.Where(s => available[s.Id]))
            {
                if (s.Kind == SourceKind.File)
                {
                    var f = new FileInfo(s.Path);
                    if (f.Exists)
                    {
                        var rec = new FileRec(f.Name, f.Length, Paths.Mtime(f));
                        var fk = Paths.Key(f.Name);
                        if (!files.TryGetValue(fk, out var fl)) files[fk] = fl = new();
                        fl.Add(new Candidate(s, s.Path, rec));
                    }
                    continue;
                }
                var (infos, sdirs, errs) = Scanner.Scan(s.Path);
                foreach (var e in errs) Warn(project, mode, rep, "scan_error", $"Не удалось прочитать: {e}");
                foreach (var fi in infos)
                {
                    var k = Paths.Key(fi.Rel);
                    if (!files.TryGetValue(k, out var list)) files[k] = list = new();
                    list.Add(new Candidate(s, Paths.Combine(s.Path, fi.Rel), fi));
                }
                dirs.UnionWith(sdirs);
            }
            filesByGroup[gk] = files;
            dirsByGroup[g.Name] = dirs.OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
        return (groups, available, filesByGroup, dirsByGroup);
    }

    /// <summary>Самая новая версия; при равной дате — источник выше в списке.</summary>
    static Candidate Winner(List<Candidate> cands, List<Source> order)
    {
        var best = cands[0];
        foreach (var c in cands.Skip(1))
        {
            if (c.Info.Mtime > best.Info.Mtime + MtimeTolerance) best = c;
            else if (Math.Abs(c.Info.Mtime - best.Info.Mtime) <= MtimeTolerance
                     && order.IndexOf(c.Source) < order.IndexOf(best.Source)) best = c;
        }
        return best;
    }

    // ======================================================================
    // Подготовка назначения
    // ======================================================================

    void PrepareDest(Project project, Destination d, IDestStorage st)
    {
        if (!_db.HasAnyForDest(d.Id) && st is LocalStorage ls)
        {
            var mpath = ls.Abs(Database.ManifestName);
            if (File.Exists(mpath))
            {
                try
                {
                    var m = JsonSerializer.Deserialize<Database.Manifest>(File.ReadAllText(mpath));
                    if (m != null && m.DestId == d.Id)
                    {
                        _db.ImportManifest(m, project.Sources.Select(s => s.Id).ToHashSet());
                        Log(project, "warning", "db_restored", $"Учёт назначения {d.Path} восстановлен из манифеста.");
                    }
                }
                catch (Exception e) when (e is IOException or JsonException) { }
            }
        }
        _db.MarkDestSeen(d.Id);
        // Источник убран из проекта — его файлы больше не контролируются.
        var dropped = _db.DropTrackedExcept(d.Id, project.Sources.Select(s => s.Id).ToHashSet());
        if (dropped > 0)
            Log(project, "info", "source_forgotten",
                $"{d.Path}: файлы убранных источников ({dropped}) больше не контролируются и остаются на месте.");
        foreach (var (id, op) in _db.PendingFor(d.Id))
        {
            Recover(d, st, id, op);
            Log(project, "warning", "recovered", $"Доведена прерванная замена {op.Target} в {d.Path}.");
        }
    }

    void WriteManifest(Destination d, IDestStorage st)
    {
        if (st is not LocalStorage ls) return;
        try
        {
            var tmp = ls.Abs(Database.ManifestName + ".tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(_db.ExportManifest(d.Id)));
            File.Move(tmp, ls.Abs(Database.ManifestName), overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ======================================================================
    // План действий для одного назначения
    // ======================================================================

    List<Action> PlanDest(Project project, RunMode mode, Destination d, IDestStorage st,
                          Dictionary<string, Group> groups, Dictionary<string, bool> available,
                          Dictionary<string, Dictionary<string, List<Candidate>>> filesByGroup, Report rep)
    {
        var actions = new List<Action>();
        var trackedAll = _db.TrackedForDest(d.Id).ToDictionary(t => t.RelKey);

        foreach (var (gk, g) in groups)
        {
            var files = filesByGroup.GetValueOrDefault(gk) ?? new Dictionary<string, List<Candidate>>();
            var prefixKey = g.Name.Length == 0 ? "" : Paths.Key(g.Name) + "/";
            var groupIds = g.Sources.Select(s => s.Id).ToHashSet();

            // --- файлы, которые есть в источниках ---
            foreach (var (fk, cands) in files)
            {
                var w = Winner(cands, g.Sources);
                var rel = g.Name.Length == 0 ? w.Info.Rel : $"{g.Name}/{w.Info.Rel}";
                var key = prefixKey + fk;
                if (Paths.NameTooLong(rel + "_OLD99"))
                {
                    Warn(project, mode, rep, "name_too_long", $"{rel}: имя слишком длинное, пропущено.");
                    rep.Skipped++;
                    continue;
                }
                trackedAll.TryGetValue(key, out var tr);
                var actual = st.ActualRel(rel);
                var di = actual != null ? st.Stat(actual) : null;

                if (di == null)
                {
                    actions.Add(new(Act.Copy, d, rel, key) { Cand = w, Tracked = tr });
                    continue;
                }
                if (actual != rel && tr != null)
                {
                    actions.Add(new(Act.RenameCase, d, rel, key) { Cand = w, DestInfo = di, Tracked = tr, ActualRel = actual });
                    actual = rel;   // после переименования продолжаем сравнение
                }
                if (st.IsCloud)
                {
                    var ca = PlanCloudFile(d, rel, key, w, di, tr, actual);
                    if (ca != null) actions.Add(ca);
                    continue;
                }
                var diff = w.Info.Mtime - di.Mtime;
                if (Math.Abs(diff) <= MtimeTolerance && w.Info.Size == di.Size)
                {
                    if (tr == null) actions.Add(new(Act.Adopt, d, rel, key) { Cand = w, DestInfo = di, ActualRel = actual });
                    continue;
                }
                if (diff > MtimeTolerance || (Math.Abs(diff) <= MtimeTolerance && w.Info.Size != di.Size))
                {
                    actions.Add(new(Act.Replace, d, rel, key) { Cand = w, DestInfo = di, Tracked = tr, ActualRel = actual });
                    continue;
                }
                // в назначении новее
                if (tr != null && groupIds.Contains(tr.SourceId) && tr.SourceId != w.Source.Id
                    && Math.Abs(tr.SrcMtime - di.Mtime) <= MtimeTolerance)
                    continue;   // объединённая группа: остаётся самая новая версия
                var act = d.Kind == DestKind.Local ? Act.DestNewer : Act.Replace;   // облако: источник главный
                actions.Add(new(act, d, rel, key) { Cand = w, DestInfo = di, Tracked = tr, ActualRel = actual });
            }

            // --- файлы из учёта, которых нет ни в одном доступном источнике группы ---
            var gone = new Dictionary<string, List<Tracked>>();
            var totals = new Dictionary<string, int>();
            foreach (var (k, t) in trackedAll)
            {
                if (!k.StartsWith(prefixKey, StringComparison.Ordinal) || !groupIds.Contains(t.SourceId)) continue;
                totals[t.SourceId] = totals.GetValueOrDefault(t.SourceId) + 1;
                if (files.ContainsKey(k[prefixKey.Length..])) continue;
                if (!available.GetValueOrDefault(t.SourceId)) continue;   // недоступен, выключен или удалён
                if (!gone.TryGetValue(t.SourceId, out var list)) gone[t.SourceId] = list = new();
                list.Add(t);
            }
            foreach (var (sid, list) in gone)
            {
                var total = totals.GetValueOrDefault(sid);
                var src = g.Sources.First(s => s.Id == sid);
                if (total > 0 && (double)list.Count / total > ThresholdShare && list.Count >= ThresholdMin)
                {
                    var allow = mode == RunMode.Manual && ThresholdAnswer(src, list.Count, total);
                    if (!allow)
                    {
                        Warn(project, mode, rep, "threshold",
                             $"Источник {src.Path}: {list.Count} из {total} файлов выглядят удалёнными. Перенос в _OLD отложен.",
                             $"thr:{d.Id}:{sid}", list.Count.ToString());
                        continue;
                    }
                }
                foreach (var t in list)
                {
                    var actual = st.ActualRel(t.RelPath);
                    if (actual == null)
                        actions.Add(new Action(Act.Forget, d, t.RelPath, t.RelKey) { Tracked = t });
                    else
                        actions.Add(new Action(Act.Delete, d, t.RelPath, t.RelKey) { Tracked = t, ActualRel = actual, DestInfo = st.Stat(actual) });
                }
            }
        }
        return actions;
    }

    /// <summary>
    /// Облако не хранит дату изменения, поэтому сверка такая:
    /// источник не менялся с прошлой записи и сумма в облаке совпадает с учётом — ничего;
    /// источник не менялся, но файл в облаке правили — заменить (источник главный, правка уйдёт в _OLD);
    /// источник изменился — заменить; файла нет в учёте — сравнить суммы и принять или заменить.
    /// </summary>
    Action? PlanCloudFile(Destination d, string rel, string key, Candidate w, FileRec di, Tracked? tr, string? actual)
    {
        if (tr != null && Math.Abs(tr.SrcMtime - w.Info.Mtime) <= MtimeTolerance && tr.Size == w.Info.Size)
        {
            if (di.Sha256 == null || string.Equals(di.Sha256, tr.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
            return new(Act.Replace, d, rel, key) { Cand = w, DestInfo = di, Tracked = tr, ActualRel = actual };
        }
        if (tr == null && di.Size == w.Info.Size && di.Sha256 != null
            && string.Equals(SourceHash(w), di.Sha256, StringComparison.OrdinalIgnoreCase))
            return new(Act.Adopt, d, rel, key) { Cand = w, DestInfo = di, ActualRel = actual };
        return new(Act.Replace, d, rel, key) { Cand = w, DestInfo = di, Tracked = tr, ActualRel = actual };
    }

    /// <summary>SHA-256 файла источника; результат кэшируется по пути, размеру и дате.</summary>
    string SourceHash(Candidate c)
    {
        var cached = _db.CachedHash(c.AbsPath, c.Info.Size, c.Info.Mtime);
        if (cached != null) return cached;
        using var fs = Scanner.Opener(c.AbsPath);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
        _db.PutHash(c.AbsPath, c.Info.Size, c.Info.Mtime, digest);
        return digest;
    }

    static string DestName(Destination d) => d.Kind switch
    {
        DestKind.Yandex => $"Яндекс Диск {d.Path}",
        DestKind.OneDrive => $"OneDrive {d.Path}",
        DestKind.GoogleDrive => $"Google Диск {d.Path}",
        _ => d.Path,
    };

    bool ThresholdAnswer(Source src, int missing, int total)
    {
        if (!_thresholdCache!.TryGetValue(src.Id, out var v))
            _thresholdCache[src.Id] = v = _ui.ConfirmThreshold(src, missing, total);
        return v;
    }

    HashSet<string> CheckSpace(Project project, RunMode mode, List<(Destination D, IDestStorage St)> dests,
                               SortedDictionary<string, List<Action>> perFile, Report rep)
    {
        var failed = new HashSet<string>();
        foreach (var (d, st) in dests)
        {
            long need = 0, biggest = 0;
            foreach (var a in perFile.Values.SelectMany(v => v))
                if (a.Dest.Id == d.Id && a.Act is Act.Copy or Act.Replace or Act.DestNewer && a.Cand != null)
                {
                    need += a.Cand.Info.Size;
                    biggest = Math.Max(biggest, a.Cand.Info.Size);
                }
            long free;
            try { free = st.FreeBytes(); } catch (IOException) { continue; }
            if (need + biggest > free)
            {
                failed.Add(d.Id);
                Error(project, rep, "no_space", $"В назначении {d.Path} не хватает места: нужно {need + biggest} байт, свободно {free}.");
            }
        }
        return failed;
    }

    // ======================================================================
    // Выполнение
    // ======================================================================

    void Execute(Project project, RunMode mode, Action a, IDestStorage st, Report rep, CancellationToken ct)
    {
        switch (a.Act)
        {
            case Act.RenameCase:
            {
                var tmp = st.TempRelFor(a.Rel);
                st.Rename(a.ActualRel!, tmp);         // смена только регистра — через промежуточное имя
                st.Rename(tmp, a.Rel);
                if (a.Tracked != null) _db.PutTracked(a.Tracked with { RelPath = a.Rel });
                Log(project, "info", "renamed", $"{a.Rel}: изменён регистр имени");
                return;
            }
            case Act.Adopt:
                _db.PutTracked(new(a.Dest.Id, a.Key, a.Rel, a.Cand!.Source.Id, a.Cand.Info.Mtime, a.Cand.Info.Size,
                                   a.DestInfo?.Sha256?.ToLowerInvariant() ?? st.Hash(a.ActualRel ?? a.Rel)));
                return;
            case Act.Forget:
                _db.DropTracked(a.Dest.Id, a.Key);
                return;
            case Act.Delete:
                MoveToOld(a.Dest, st, a.ActualRel ?? a.Rel, a.Key);
                _db.DropTracked(a.Dest.Id, a.Key);
                rep.MovedToOld++;
                Log(project, "info", "deleted", $"{a.Rel}: удалён в источнике, сохранён как _OLD");
                return;
            case Act.Copy:
            case Act.Replace:
                CopyWithReplace(project, mode, a, st, rep, ct);
                return;
        }
    }

    void CopyWithReplace(Project project, RunMode mode, Action a, IDestStorage st, Report rep, CancellationToken ct)
    {
        var c = a.Cand!;
        _ui.Progress(new(ProgressKind.FileStarted, project.Name, a.Dest.Path, a.Rel, c.Info.Size));
        var idx = a.Rel.LastIndexOf('/');
        if (idx > 0) st.MakeDirs(a.Rel[..idx]);

        // шаги 1–2: запись во временный файл и проверка, до трёх попыток
        string? digest = null, tmp = null;
        long pid = 0;
        for (int attempt = 0; attempt < VerifyAttempts; attempt++)
        {
            tmp = st.TempRelFor(a.Rel);
            pid = _db.Begin(a.Dest.Id, new PendingOp { Step = "write", Tmp = tmp, Target = a.Rel });
            string srcHash;
            try
            {
                srcHash = st.WriteFromSource(c.AbsPath, tmp, c.Info.Size, c.Info.Mtime, ct, BytesReporter(project.Name, a, "copy"));
            }
            catch (LockedException)
            {
                _db.End(pid); rep.Skipped++;
                Warn(project, mode, rep, "locked", $"{a.Rel}: файл занят другой программой, пропущен.",
                     $"locked:{c.Source.Id}:{a.Key}", c.Info.Mtime.ToString("R"));
                return;
            }
            catch (SourceChangedException)
            {
                _db.End(pid); rep.Skipped++;
                Warn(project, mode, rep, "changed", $"{a.Rel}: файл менялся во время копирования, пропущен.");
                return;
            }
            catch (SkipFileException e)
            {
                _db.End(pid); rep.Skipped++;
                Warn(project, mode, rep, "skipped", $"{a.Rel}: {e.Message}, пропущен.", $"skip:{a.Dest.Id}:{a.Key}", c.Info.Mtime.ToString("R"));
                return;
            }
            catch
            {
                _db.End(pid);
                throw;
            }
            var verifyProgress = BytesReporter(project.Name, a, "verify");
            if (VerifyWithProgress(st, tmp, srcHash, c.Info.Size, verifyProgress, ct)) { digest = srcHash; break; }
            st.Delete(tmp);
            _db.End(pid);
        }
        if (digest == null)
        {
            rep.Skipped++;
            Error(project, rep, "verify_failed",
                  $"{a.Rel}: копия в {a.Dest.Path} не совпала с оригиналом после {VerifyAttempts} попыток. " +
                  "Неудачная копия удалена, прежняя версия не тронута.");
            return;
        }

        var target = a.ActualRel ?? a.Rel;
        var op = new PendingOp
        {
            Step = "verified", Tmp = tmp, Target = target, Final = a.Rel, BaseKey = a.Key,
            Tracked = new(a.Dest.Id, a.Key, a.Rel, c.Source.Id, c.Info.Mtime, c.Info.Size, digest),
        };
        _db.UpdatePending(pid, op);

        var hadTarget = a.DestInfo != null && st.Exists(target);
        string? oldRel = null;
        if (hadTarget)
        {
            // шаг 3: актуальную версию — в _OLD
            oldRel = FreeOldName(a.Dest.Id, st, a.Rel);
            st.Rename(target, oldRel);
            op.Step = "old_moved"; op.Old = oldRel; op.ReplacedAt = _now();
            _db.UpdatePending(pid, op);
        }
        // шаг 4: временный файл → актуальное имя
        st.Rename(tmp!, a.Rel);
        op.Step = "target_done";
        _db.UpdatePending(pid, op);
        // шаг 5: зарегистрировать _OLD и удалить лишнюю
        Finish(a.Dest, st, op);
        _db.End(pid);

        if (hadTarget)
        {
            rep.Replaced++;
            Log(project, "info", "replaced", $"{a.Rel} → {a.Dest.Path} (прежняя версия в {oldRel})");
        }
        else
        {
            rep.Copied++;
            Log(project, "info", "copied", $"{a.Rel} → {a.Dest.Path}");
        }
        _fileDoneSent = true;
        _ui.Progress(new(ProgressKind.FileDone, project.Name, a.Dest.Path, a.Rel, c.Info.Size,
                         Act: hadTarget ? "replace" : "copy"));
    }

    // ---- версии _OLD ----------------------------------------------------------

    string FreeOldName(string destId, IDestStorage st, string rel)
    {
        var idx = rel.LastIndexOf('/');
        var parent = idx < 0 ? "" : rel[..idx];
        var name = idx < 0 ? rel : rel[(idx + 1)..];
        var dot = name.LastIndexOf('.');
        string stem, ext;
        if (dot <= 0) { stem = name; ext = ""; }          // нет расширения или имя вида ".gitignore"
        else { stem = name[..dot]; ext = name[dot..]; }
        var known = _db.AllOldPaths(destId).Select(Paths.Key).ToHashSet();
        for (int n = 0; ; n++)
        {
            var cand = $"{stem}{(n == 0 ? "_OLD" : $"_OLD{n}")}{ext}";
            var candRel = parent.Length == 0 ? cand : parent + "/" + cand;
            if (!known.Contains(Paths.Key(candRel)) && st.ActualRel(candRel) == null) return candRel;
        }
    }

    void MoveToOld(Destination d, IDestStorage st, string target, string baseKey)
    {
        var oldRel = FreeOldName(d.Id, st, target);
        var pid = _db.Begin(d.Id, new PendingOp { Step = "delete", Target = target });
        st.Rename(target, oldRel);
        var op = new PendingOp { Step = "target_done", Target = target, Old = oldRel, BaseKey = baseKey, ReplacedAt = _now() };
        _db.UpdatePending(pid, op);
        Finish(d, st, op);
        _db.End(pid);
    }

    /// <summary>Шаг 5: регистрирует новую _OLD, обновляет учёт, удаляет самую
    /// старую версию сверх трёх (по времени замены из базы).</summary>
    void Finish(Destination d, IDestStorage st, PendingOp op)
    {
        if (op.Old != null) _db.AddOld(new(d.Id, op.BaseKey, op.Old, op.ReplacedAt));
        if (op.Tracked != null) _db.PutTracked(op.Tracked);
        var olds = _db.OldsFor(d.Id, op.BaseKey);
        while (olds.Count > OldKeep)
        {
            var oldest = olds[0];
            olds.RemoveAt(0);
            st.Delete(oldest.OldPath);
            _db.DropOld(d.Id, oldest.OldPath);
        }
    }

    // ---- восстановление после сбоя ------------------------------------------

    void Recover(Destination d, IDestStorage st, long pid, PendingOp p)
    {
        switch (p.Step)
        {
            case "write":
            case "delete":
                if (p.Tmp != null) st.Delete(p.Tmp);     // прежняя версия не тронута
                break;
            case "verified":
                if (p.Tmp != null && st.Exists(p.Tmp))
                {
                    if (st.Exists(p.Target))
                    {
                        p.Old = FreeOldName(d.Id, st, p.Final!);
                        st.Rename(p.Target, p.Old);
                        p.ReplacedAt = _now();
                    }
                    st.Rename(p.Tmp, p.Final!);
                    Finish(d, st, p);
                }
                break;
            case "old_moved":
                if (p.Tmp != null && st.Exists(p.Tmp))
                {
                    st.Rename(p.Tmp, p.Final!);
                    Finish(d, st, p);
                }
                else if (p.Old != null && st.Exists(p.Old) && !st.Exists(p.Target))
                {
                    st.Rename(p.Old, p.Target);           // временного файла нет — вернуть как было
                }
                break;
            case "target_done":
                Finish(d, st, p);
                break;
        }
        _db.End(pid);
    }

    // ======================================================================
    // Журнал и уведомления
    // ======================================================================

    static DestEntry Entry(Action a) => new(a.Dest.Path, a.Cand?.Info.Mtime ?? 0, a.DestInfo?.Mtime ?? 0);

    void Log(Project p, string level, string code, string msg) => _db.Log(p.Id, level, code, msg, _now());

    void Warn(Project p, RunMode mode, Report rep, string code, string msg, string? notifyKey = null, string state = "")
    {
        rep.Warnings.Add(msg);
        Log(p, "warning", code, msg);
        if (mode == RunMode.Scheduled && (notifyKey == null || _db.ShouldNotify(notifyKey, state)))
            _ui.Notify($"«{p.Name}»: предупреждение", msg);
    }

    void Error(Project p, Report rep, string code, string msg)
    {
        rep.Errors++;
        rep.ErrorMessages.Add(msg);
        Log(p, "error", code, msg);
        _ui.Notify($"«{p.Name}»: ошибка", msg);
    }
}
