using DaVinciSync.Core;
using Xunit;

namespace DaVinciSync.Core.Tests;

/// <summary>Тесты ядра по правилам плана (перенесены из Python-прототипа).</summary>
public sealed class EngineTests : IDisposable
{
    const double T0 = 1_700_000_000;
    readonly string _tmp;
    readonly string _src, _dst;
    Database _db;
    readonly Project _p;
    double _clock = T0 + 10_000;

    public EngineTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), "dvs-" + Guid.NewGuid().ToString("N"));
        _src = Path.Combine(_tmp, "C", "Работа");
        _dst = Path.Combine(_tmp, "NAS", "Архив");
        Directory.CreateDirectory(_src);
        Directory.CreateDirectory(_dst);
        _db = new Database(Path.Combine(_tmp, "state.db"));
        _p = new Project
        {
            Name = "Документы",
            Sources = { new Source { Path = _src } },
            Destinations = { new Destination { Path = _dst } },
        };
    }

    public void Dispose()
    {
        _db.Dispose();
        Scanner.Opener = Scanner.OpenSource;
        try { Directory.Delete(_tmp, true); } catch (IOException) { }
    }

    // ---- помощники ----------------------------------------------------------

    static void Write(string path, string text, double mtime)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, Paths.FromMtime(mtime));
    }

    static string Read(string path) => File.ReadAllText(path);

    string D(params string[] parts) => Path.Combine(new[] { _dst, "Работа" }.Concat(parts).ToArray());
    string S(params string[] parts) => Path.Combine(new[] { _src }.Concat(parts).ToArray());

    List<string> Ls() => Directory.EnumerateFiles(_dst, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_dst, f).Replace('\\', '/'))
        .Where(f => f != Database.ManifestName).OrderBy(x => x, StringComparer.Ordinal).ToList();

    Report Run(RunMode mode = RunMode.Scheduled, IEngineUi? ui = null, Action<Engine>? tweak = null)
    {
        _clock += 60;
        var e = new Engine(_db, ui ?? new RecUi(), () => _clock);
        tweak?.Invoke(e);
        return e.Run(_p, mode);
    }

    sealed class RecUi(Answer replace = Answer.Yes, Answer newer = Answer.No, bool threshold = false) : SilentUi
    {
        public int ReplaceCalls, NewerCalls, ThresholdCalls, LastReplaceEntries;
        public List<string> Notes = new();
        public override Answer ConfirmReplace(string rel, IReadOnlyList<DestEntry> e) { ReplaceCalls++; LastReplaceEntries = e.Count; return replace; }
        public override Answer ConfirmDestNewer(string rel, IReadOnlyList<DestEntry> e) { NewerCalls++; return newer; }
        public override bool ConfirmThreshold(Source s, int m, int t) { ThresholdCalls++; return threshold; }
        public override void Notify(string title, string text) => Notes.Add(text);
    }

    // ---- базовое ------------------------------------------------------------

    [Fact]
    public void CopiesIntoFolderNamedAfterSource()
    {
        Write(S("отчёт.docx"), "v1", T0);
        Write(S("Отчёты", "q4.xlsx"), "q", T0);
        Directory.CreateDirectory(S("Пустая"));
        var r = Run();
        Assert.Equal(2, r.Copied);
        Assert.Equal(new[] { "Работа/Отчёты/q4.xlsx", "Работа/отчёт.docx" }, Ls());
        Assert.True(Directory.Exists(D("Пустая")));
        Assert.True(Math.Abs(Paths.Mtime(new FileInfo(D("отчёт.docx"))) - T0) < 1e-3);
    }

    [Fact]
    public void SecondRunDoesNothing()
    {
        Write(S("a.txt"), "a", T0);
        Run();
        var r = Run();
        Assert.Equal((0, 0, 0), (r.Copied, r.Replaced, r.MovedToOld));
    }

    [Fact]
    public void NewerSourceReplacesAndKeepsOld()
    {
        Write(S("отчёт.docx"), "v1", T0);
        Run();
        Write(S("отчёт.docx"), "v2", T0 + 100);
        Assert.Equal(1, Run().Replaced);
        Assert.Equal("v2", Read(D("отчёт.docx")));
        Assert.Equal("v1", Read(D("отчёт_OLD.docx")));
    }

    [Fact]
    public void OldRotationKeepsThreeEarliestReplacedDropped()
    {
        for (int i = 0; i < 6; i++) { Write(S("a.txt"), $"v{i}", T0 + i * 100); Run(); }
        var olds = Directory.GetFiles(D()).Where(f => Path.GetFileName(f).Contains("_OLD")).ToList();
        Assert.Equal(3, olds.Count);
        Assert.Equal(new[] { "v2", "v3", "v4" }, olds.Select(Read).OrderBy(x => x));
        Assert.Equal("v5", Read(D("a.txt")));
        Assert.Empty(Directory.GetFiles(D(), "~sync.*"));
    }

    [Fact]
    public void OldNameTakenByUserFile()
    {
        Write(S("Счёт.xlsx"), "v1", T0);
        Write(S("Счёт_OLD.xlsx"), "пользовательский", T0);
        Run();
        Write(S("Счёт.xlsx"), "v2", T0 + 100);
        Run();
        Assert.Equal("пользовательский", Read(D("Счёт_OLD.xlsx")));
        Assert.Equal("v1", Read(D("Счёт_OLD1.xlsx")));
        var r = Run();
        Assert.Equal((0, 0), (r.Copied, r.Replaced));
    }

    // ---- удаления -----------------------------------------------------------

    [Fact]
    public void DeletedInSourceGoesToOld_AndOwnOldNotReprocessed()
    {
        Write(S("a.txt"), "a", T0);
        Run();
        File.Delete(S("a.txt"));
        Assert.Equal(1, Run().MovedToOld);
        Assert.Equal(new[] { "Работа/a_OLD.txt" }, Ls());
        Assert.Equal(0, Run().MovedToOld);
        Assert.Equal(new[] { "Работа/a_OLD.txt" }, Ls());
    }

    [Fact]
    public void ForeignFilesUntouched_SamePathAdoptedAfterCompare()
    {
        Write(D("чужой.txt"), "x", T0);
        Write(D("a.txt"), "старый бэкап", T0);
        Write(S("a.txt"), "новый", T0 + 100);
        var r = Run();
        Assert.Equal(1, r.Replaced);
        Assert.Contains("Работа/чужой.txt", Ls());
        Assert.Equal("старый бэкап", Read(D("a_OLD.txt")));
        File.Delete(S("a.txt"));
        Assert.Equal(1, Run().MovedToOld);
    }

    [Fact]
    public void EmptySourceThresholdDefersDeletesButCopiesNew()
    {
        for (int i = 0; i < 60; i++) Write(S($"f{i}.txt"), i.ToString(), T0);
        Run();
        for (int i = 0; i < 60; i++) File.Delete(S($"f{i}.txt"));
        Write(S("новый.txt"), "n", T0 + 50);
        var ui = new RecUi();
        var r = Run(ui: ui);
        Assert.Equal((0, 1), (r.MovedToOld, r.Copied));
        Assert.Contains(ui.Notes, n => n.Contains("отложен"));
        var ui2 = new RecUi(threshold: true);
        r = Run(RunMode.Manual, ui2);
        Assert.Equal(1, ui2.ThresholdCalls);
        Assert.Equal(60, r.MovedToOld);
    }

    [Fact]
    public void UnavailableOrDisabledSourceFilesUntouched()
    {
        Write(S("a.txt"), "a", T0);
        Run();
        _p.Sources[0].Enabled = false;
        Assert.Equal(0, Run().MovedToOld);
        Assert.Equal(new[] { "Работа/a.txt" }, Ls());
    }

    // ---- диалоги ------------------------------------------------------------

    [Fact]
    public void DestNewerScheduledSkipsAndNotifies()
    {
        Write(S("a.txt"), "a", T0);
        Run();
        Write(D("a.txt"), "правка", T0 + 500);
        var ui = new RecUi();
        Assert.Equal(1, Run(ui: ui).Skipped);
        Assert.NotEmpty(ui.Notes);
        Assert.Equal("правка", Read(D("a.txt")));
    }

    [Fact]
    public void DestNewerManualYesKeepsNewerAsOld()
    {
        Write(S("a.txt"), "a", T0);
        Run();
        Write(D("a.txt"), "правка", T0 + 500);
        var ui = new RecUi(newer: Answer.Yes);
        Run(RunMode.Manual, ui);
        Assert.Equal(1, ui.NewerCalls);
        Assert.Equal("a", Read(D("a.txt")));
        Assert.Equal("правка", Read(D("a_OLD.txt")));
    }

    [Fact]
    public void ReplaceDialogOncePerFileForAllDestinations()
    {
        var dst2 = Path.Combine(_tmp, "Второе");
        Directory.CreateDirectory(dst2);
        _p.Destinations.Add(new Destination { Path = dst2 });
        Write(S("a.txt"), "v1", T0);
        Run();
        Write(S("a.txt"), "v2", T0 + 100);
        var ui = new RecUi();
        var r = Run(RunMode.Manual, ui);
        Assert.Equal((1, 2, 2), (ui.ReplaceCalls, ui.LastReplaceEntries, r.Replaced));
    }

    [Fact]
    public void YesAllLastsOnlyCurrentRun()
    {
        foreach (var n in "abc") Write(S($"{n}.txt"), "1", T0);
        Run();
        foreach (var n in "abc") Write(S($"{n}.txt"), "2", T0 + 100);
        var ui = new RecUi(Answer.YesAll);
        Run(RunMode.Manual, ui);
        Assert.Equal(1, ui.ReplaceCalls);
        foreach (var n in "abc") Write(S($"{n}.txt"), "3", T0 + 200);
        var ui2 = new RecUi(Answer.YesAll);
        Run(RunMode.Manual, ui2);
        Assert.Equal(1, ui2.ReplaceCalls);
    }

    [Fact]
    public void CancelStopsProject()
    {
        foreach (var n in "abc") Write(S($"{n}.txt"), "1", T0);
        Run();
        foreach (var n in "abc") Write(S($"{n}.txt"), "2", T0 + 100);
        var r = Run(RunMode.Manual, new RecUi(Answer.Cancel));
        Assert.True(r.Cancelled);
        Assert.Equal(0, r.Replaced);
    }

    // ---- объединение одноимённых источников --------------------------------

    string AddMerged()
    {
        var src2 = Path.Combine(_tmp, "D", "Работа");
        Directory.CreateDirectory(src2);
        _p.Sources.Add(new Source { Path = src2 });
        return src2;
    }

    [Fact]
    public void MergeNewestWinsWithoutSeesaw()
    {
        var src2 = AddMerged();
        Write(S("a.txt"), "из C", T0);
        Write(Path.Combine(src2, "a.txt"), "из D", T0 + 100);
        Write(S("только_C.txt"), "c", T0);
        Run();
        Assert.Equal("из D", Read(D("a.txt")));
        Assert.True(File.Exists(D("только_C.txt")));
        var r = Run();
        Assert.Equal((0, 0, 0), (r.Copied, r.Replaced, r.MovedToOld));
    }

    [Fact]
    public void MergeNewestDeletedInOneSourceStays()
    {
        var src2 = AddMerged();
        Write(S("a.txt"), "старее", T0);
        Write(Path.Combine(src2, "a.txt"), "новее", T0 + 100);
        Run();
        File.Delete(Path.Combine(src2, "a.txt"));
        var ui = new RecUi();
        var r = Run(RunMode.Manual, ui);
        Assert.Equal((0, 0, 0), (ui.NewerCalls, r.Replaced, r.MovedToOld));
        Assert.Equal("новее", Read(D("a.txt")));
    }

    // ---- отдельные файлы — в корень назначения ------------------------------

    [Fact]
    public void FileSourcesGoToDestinationRoot()
    {
        var docs = Path.Combine(_tmp, "Docs");
        Write(Path.Combine(docs, "смета.xlsx"), "1", T0);
        Write(Path.Combine(docs, "договор.pdf"), "d", T0);
        Write(S("a.txt"), "a", T0);
        _p.Sources.Add(new Source { Path = Path.Combine(docs, "смета.xlsx"), Kind = SourceKind.File });
        _p.Sources.Add(new Source { Path = Path.Combine(docs, "договор.pdf"), Kind = SourceKind.File });
        Assert.Equal(3, Run().Copied);
        Assert.Equal(new[] { "договор.pdf", "смета.xlsx", "Работа/a.txt" }.OrderBy(x => x, StringComparer.Ordinal), Ls());

        Write(Path.Combine(docs, "смета.xlsx"), "2", T0 + 100);
        Assert.Equal(1, Run().Replaced);
        Assert.Equal("1", Read(Path.Combine(_dst, "смета_OLD.xlsx")));

        File.Delete(Path.Combine(docs, "договор.pdf"));
        var r = Run();
        Assert.Equal(1, r.MovedToOld);                      // удалённый файл — в _OLD
        Assert.True(File.Exists(Path.Combine(_dst, "Работа", "a.txt")));   // папки не затронуты
    }

    [Fact]
    public void FileSourceInMissingFolderIsUnavailableNotDeleted()
    {
        var docs = Path.Combine(_tmp, "Флешка");
        Write(Path.Combine(docs, "x.txt"), "x", T0);
        _p.Sources.Add(new Source { Path = Path.Combine(docs, "x.txt"), Kind = SourceKind.File });
        Run();
        Directory.Delete(docs, true);
        Assert.Equal(0, Run().MovedToOld);
        Assert.True(File.Exists(Path.Combine(_dst, "x.txt")));
    }

    [Fact]
    public void ValidatorRejectsFileAndFolderWithSameName()
    {
        var f = Path.Combine(_tmp, "Другое", "Работа");
        Write(f, "x", T0);
        _p.Sources.Add(new Source { Path = f, Kind = SourceKind.File });
        Assert.Contains(ConfigValidator.Validate(new[] { _p }), e => e.Message.Contains("под одним именем"));
    }

    // ---- сбои и особые случаи ----------------------------------------------

    [Fact]
    public void VerifyFailureRemovesCopyKeepsPrevious()
    {
        Write(S("a.txt"), "v1", T0);
        Run();
        Write(S("a.txt"), "v2", T0 + 100);
        var ui = new RecUi();
        var r = Run(ui: ui, tweak: e => e.Verify = (_, _, _) => false);
        Assert.Equal(1, r.Errors);
        Assert.NotEmpty(ui.Notes);
        Assert.Equal(new[] { "Работа/a.txt" }, Ls());
        Assert.Equal("v1", Read(D("a.txt")));
    }

    [Fact]
    public void LockedSourceFileIsSkipped()
    {
        Write(S("занят.pst"), "x", T0);
        Write(S("ok.txt"), "y", T0);
        using (var hold = new FileStream(S("занят.pst"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var r = Run();
            Assert.Equal((1, 1), (r.Copied, r.Skipped));
        }
        Assert.Equal(new[] { "Работа/ok.txt" }, Ls());
    }

    [Fact]
    public void FileChangedDuringCopyIsSkipped()
    {
        Write(S("log.txt"), "x", T0);
        Scanner.Opener = path =>
        {
            var fs = Scanner.OpenSource(path);
            File.SetLastWriteTimeUtc(path, Paths.FromMtime(T0 + 5));
            return fs;
        };
        var r = Run();
        Assert.Equal((0, 1), (r.Copied, r.Skipped));
        Assert.Empty(Ls());
    }

    [Fact]
    public void CaseOnlyRename()
    {
        Write(S("Report.txt"), "r", T0);
        Run();
        File.Move(S("Report.txt"), S("tmp.txt"));
        File.Move(S("tmp.txt"), S("report.txt"));
        var r = Run();
        Assert.Equal(new[] { "Работа/report.txt" }, Ls());
        Assert.Equal((0, 0, 0), (r.Copied, r.Replaced, r.MovedToOld));
    }

    [Fact]
    public void DatabaseRestoredFromManifest()
    {
        Write(S("a.txt"), "a", T0);
        Run();
        _db.Dispose();
        var dbPath = Path.Combine(_tmp, "state.db");
        File.Delete(dbPath);
        File.Delete(dbPath + ".bak");
        _db = new Database(dbPath);
        File.Delete(S("a.txt"));
        Assert.Equal(1, Run().MovedToOld);
    }

    sealed class ProgressUi : SilentUi
    {
        public readonly List<ProgressEvent> Events = new();
        public override void Progress(ProgressEvent e) { lock (Events) Events.Add(e); }
    }

    [Fact]
    public void BigFileReportsProgressInsideFile()
    {
        // Большой файл: ход виден во время записи и проверки, а не только в конце.
        var path = S("фильм.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[5 * 1024 * 1024 + 123]);
        File.SetLastWriteTimeUtc(path, Paths.FromMtime(T0));
        var ui = new ProgressUi();
        Assert.Equal(1, Run(ui: ui).Copied);

        var bytes = ui.Events.Where(e => e.Kind == ProgressKind.FileBytes).ToList();
        Assert.Contains(bytes, e => e.Act == "copy");
        Assert.Contains(bytes, e => e.Act == "verify");
        Assert.Contains(bytes, e => e.Act == "copy" && e.Bytes == 5 * 1024 * 1024 + 123);
        var kinds = ui.Events.Select(e => e.Kind).ToList();
        Assert.True(kinds.IndexOf(ProgressKind.FileBytes) < kinds.IndexOf(ProgressKind.FileDone));
    }

    [Fact]
    public void SkippedPlannedFileStillCompletesProgress()
    {
        Write(S("a.txt"), "старый", T0);
        Run();
        Write(D("a.txt"), "правка в назначении", T0 + 500);   // в назначении новее
        Write(S("a.txt"), "новый", T0 + 100);
        var ui = new ProgressUi();
        Run(RunMode.Scheduled, ui);
        var planned = ui.Events.Single(e => e.Kind == ProgressKind.Planned);
        Assert.Equal(planned.Files, ui.Events.Count(e => e.Kind == ProgressKind.FileDone));
    }

    [Fact]
    public void RemovedSourceDoesNotTriggerManifestRestore()
    {
        // Сценарий из ручной проверки: источник убрали из проекта, добавили другой.
        Write(S("a.txt"), "a", T0);
        Run();
        var old = _p.Sources[0];
        _p.Sources.Clear();
        _db.ForgetSource(old.Id);
        var other = Path.Combine(_tmp, "S", "Фильм.mkv");
        Write(other, "m", T0);
        _p.Sources.Add(new Source { Path = other, Kind = SourceKind.File });

        Assert.Equal(1, Run().Copied);
        Assert.DoesNotContain(_db.LogEntries(), e => e.Code == "db_restored");
        // файлы убранного источника остаются в назначении, но больше не в учёте
        Assert.True(File.Exists(D("a.txt")));
        Assert.DoesNotContain(_db.TrackedForDest(_p.Destinations[0].Id), t => t.SourceId == old.Id);
    }

    [Fact]
    public void StaleRecordsOfRemovedSourceAreDroppedOnRun()
    {
        // Учёт остался от убранного источника (старая версия программы его не чистила).
        Write(S("a.txt"), "a", T0);
        Run();
        var old = _p.Sources[0];
        _p.Sources.Clear();
        var other = Path.Combine(_tmp, "S", "Фильм.mkv");
        Write(other, "m", T0);
        _p.Sources.Add(new Source { Path = other, Kind = SourceKind.File });

        var r = Run();
        Assert.Equal(1, r.Copied);
        Assert.Equal(0, r.MovedToOld);
        Assert.True(File.Exists(D("a.txt")));   // файл остался на месте
        var destId = _p.Destinations[0].Id;
        Assert.DoesNotContain(_db.TrackedForDest(destId), t => t.SourceId == old.Id);
        Assert.DoesNotContain(old.Id, File.ReadAllText(Path.Combine(_dst, Database.ManifestName)));
    }

    [Fact]
    public void UnavailableDestinationOthersContinue()
    {
        _p.Destinations.Insert(0, new Destination { Path = Path.Combine(_tmp, "выключенный NAS") });
        Write(S("a.txt"), "a", T0);
        var ui = new RecUi();
        Assert.Equal(1, Run(ui: ui).Copied);
        Assert.NotEmpty(ui.Notes);
    }

    [Fact]
    public void LogPurgedAfter30Days()
    {
        _db.Log(_p.Id, "info", "x", "старое", _clock - 31 * 86400);
        _db.Log(_p.Id, "info", "x", "свежее", _clock);
        Run();
        var msgs = _db.LogEntries(_p.Id).Select(e => e.Message).ToList();
        Assert.DoesNotContain("старое", msgs);
        Assert.Contains("свежее", msgs);
    }

    // ---- проверка настройки -------------------------------------------------

    [Fact]
    public void ValidatorRejectsDangerousConfigs()
    {
        var a = Path.Combine(_tmp, "Работа2");
        Directory.CreateDirectory(Path.Combine(a, "Backup"));
        Directory.CreateDirectory(Path.Combine(a, "Проект"));
        var p1 = new Project
        {
            Name = "A",
            Sources = { new Source { Path = a }, new Source { Path = Path.Combine(a, "Проект") } },
            Destinations = { new Destination { Path = Path.Combine(a, "Backup") } },
        };
        var p2 = new Project { Name = "B", Destinations = { new Destination { Path = Path.Combine(a, "Backup") } } };
        var msgs = string.Join(" ", ConfigValidator.Validate(new[] { p1, p2 }).Select(e => e.Message));
        Assert.Contains("вложены", msgs);
        Assert.Contains("внутри источника", msgs);
        Assert.Contains("использует и проект", msgs);
        Assert.Empty(ConfigValidator.Validate(new[] { _p }));
    }

    [Fact]
    public void DuplicateProjectClearsDestinations()
    {
        var c = _p.Duplicate("копия");
        Assert.Empty(c.Destinations);
        Assert.NotEqual(_p.Id, c.Id);
        Assert.NotEqual(_p.Sources[0].Id, c.Sources[0].Id);
    }

    [Fact]
    public void SettingsSaveLoadWithBackup()
    {
        var path = Path.Combine(_tmp, "settings.json");
        SettingsStore.Save(path, new AppSettings { Projects = { _p } });
        SettingsStore.Save(path, new AppSettings { Projects = { _p } });
        File.WriteAllText(path, "{испорчено");
        var s = SettingsStore.Load(path);
        Assert.Single(s.Projects);
        Assert.Equal(_p.Id, s.Projects[0].Id);
    }
}
