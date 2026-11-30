using DaVinciSync.Core.Cloud;
using Xunit;

namespace DaVinciSync.Core.Tests;

/// <summary>Правила копирования с назначением на Яндекс Диске (поддельный сервер).</summary>
public sealed class YandexTests : IDisposable
{
    const double T0 = 1_700_000_000;
    readonly string _tmp, _src;
    readonly Database _db;
    readonly Project _p;
    readonly FakeYandex _ya = new();
    readonly YandexClient _api;
    double _clock = T0 + 10_000;

    public YandexTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), "dvs-ya-" + Guid.NewGuid().ToString("N"));
        _src = Path.Combine(_tmp, "C", "Работа");
        Directory.CreateDirectory(_src);
        _db = new Database(Path.Combine(_tmp, "state.db"));
        _ya.EnsureDirs("/Архив");
        _api = new YandexClient(new HttpClient(_ya), new StaticToken("tester", "good")) { Delay = (_, _) => Task.CompletedTask };
        _p = new Project
        {
            Name = "Документы",
            Sources = { new Source { Path = _src } },
            Destinations = { new Destination { Path = "/Архив", Kind = DestKind.Yandex, Account = "tester" } },
        };
    }

    public void Dispose()
    {
        _db.Dispose();
        YandexStorage.AcceptTimeout = TimeSpan.FromMinutes(20);
        try { Directory.Delete(_tmp, true); } catch (IOException) { }
    }

    static void Write(string path, string text, double mtime)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, Paths.FromMtime(mtime));
    }

    string S(string name) => Path.Combine(_src, name);

    sealed class RecUi : SilentUi
    {
        public int ReplaceCalls, NewerCalls;
        public List<string> Notes = new();
        public override Answer ConfirmReplace(string rel, IReadOnlyList<DestEntry> e) { ReplaceCalls++; return Answer.Yes; }
        public override Answer ConfirmDestNewer(string rel, IReadOnlyList<DestEntry> e) { NewerCalls++; return Answer.No; }
        public override void Notify(string title, string text) => Notes.Add(text);
    }

    Report Run(RunMode mode = RunMode.Scheduled, IEngineUi? ui = null)
    {
        _clock += 60;
        var e = new Engine(_db, ui ?? new RecUi(), () => _clock, d => new YandexStorage(_api, d.Path));
        return e.Run(_p, mode);
    }

    [Fact]
    public void CopiesIntoFolderNamedAfterSource()
    {
        Write(S("отчёт.docx"), "v1", T0);
        Write(Path.Combine(_src, "Отчёты", "q4.xlsx"), "q", T0);
        var r = Run();
        Assert.Equal(2, r.Copied);
        Assert.Equal(0, r.Errors);
        Assert.Equal(new[] { "Работа/Отчёты/q4.xlsx", "Работа/отчёт.docx" }, _ya.Files("/Архив"));
        Assert.Equal("v1", _ya.Text("/Архив/Работа/отчёт.docx"));
    }

    [Fact]
    public void SecondRunDoesNothingDespiteCloudDates()
    {
        // Яндекс ставит дату загрузки — по дате файл «новее», но сверка идёт по сумме.
        Write(S("a.txt"), "a", T0);
        Run();
        var r = Run(RunMode.Manual);
        Assert.Equal((0, 0, 0, 0), (r.Copied, r.Replaced, r.MovedToOld, r.Skipped));
    }

    [Fact]
    public void ChangedSourceReplacesAndKeepsOld()
    {
        Write(S("отчёт.docx"), "v1", T0);
        Run();
        Write(S("отчёт.docx"), "v2", T0 + 100);
        var ui = new RecUi();
        Assert.Equal(1, Run(RunMode.Manual, ui).Replaced);
        Assert.Equal(1, ui.ReplaceCalls);
        Assert.Equal("v2", _ya.Text("/Архив/Работа/отчёт.docx"));
        Assert.Equal("v1", _ya.Text("/Архив/Работа/отчёт_OLD.docx"));
    }

    [Fact]
    public void CloudEditIsReplacedAndSavedAsOld()
    {
        // Сценарий 7: коллега поправил файл прямо в облаке — источник главный.
        Write(S("план.xlsx"), "из источника", T0);
        Run();
        _ya.PutFile("/Архив/Работа/план.xlsx", "правка коллеги");
        var ui = new RecUi();
        var r = Run(RunMode.Scheduled, ui);
        Assert.Equal(1, r.Replaced);
        Assert.Equal(0, ui.NewerCalls);
        Assert.Equal("из источника", _ya.Text("/Архив/Работа/план.xlsx"));
        Assert.Equal("правка коллеги", _ya.Text("/Архив/Работа/план_OLD.xlsx"));
    }

    [Fact]
    public void ExistingIdenticalFileIsAdoptedWithoutUpload()
    {
        _ya.PutFile("/Архив/Работа/a.txt", "одинаково");
        Write(S("a.txt"), "одинаково", T0);
        var r = Run();
        Assert.Equal((0, 0), (r.Copied, r.Replaced));
        Assert.DoesNotContain(_ya.Log, l => l.Contains("/upload"));
        Assert.Equal((0, 0), (Run().Copied, Run().Replaced));
    }

    [Fact]
    public void DeletedInSourceGoesToOld()
    {
        Write(S("a.txt"), "a", T0);
        Write(S("b.txt"), "b", T0);
        Run();
        File.Delete(S("a.txt"));
        Assert.Equal(1, Run().MovedToOld);
        Assert.Equal(new[] { "Работа/a_OLD.txt", "Работа/b.txt" }, _ya.Files("/Архив"));
    }

    [Fact]
    public void OldRotationKeepsThree()
    {
        for (int v = 1; v <= 5; v++)
        {
            Write(S("f.txt"), "v" + v, T0 + v * 100);
            Run();
        }
        var files = _ya.Files("/Архив");
        Assert.Equal(4, files.Count);   // основной + три _OLD
        Assert.Equal("v5", _ya.Text("/Архив/Работа/f.txt"));
        Assert.DoesNotContain(files, f => f.Contains("~sync"));
    }

    [Fact]
    public void TooManyRequestsAndBrokenUploadAreRetried()
    {
        Write(S("a.txt"), "a", T0);
        _ya.Fail429 = 3;
        _ya.FailUploadNetwork = 2;
        var r = Run();
        Assert.Equal(1, r.Copied);
        Assert.Equal(0, r.Errors);
        Assert.Equal(new[] { "Работа/a.txt" }, _ya.Files("/Архив"));
    }

    [Fact]
    public void ExpiredTokenSkipsDestinationWithReloginMessage()
    {
        Write(S("a.txt"), "a", T0);
        _ya.Token = "другой";
        var ui = new RecUi();
        var r = Run(RunMode.Scheduled, ui);
        Assert.Equal(0, r.Copied);
        Assert.Contains(r.Warnings, w => w.Contains("повторный вход"));
        Assert.Contains(ui.Notes, n => n.Contains("повторный вход"));
    }

    [Fact]
    public void MissingCloudFolderIsReported()
    {
        _p.Destinations[0].Path = "/Нет такой";
        Write(S("a.txt"), "a", T0);
        var r = Run();
        Assert.Contains(r.Warnings, w => w.Contains("не найдена"));
    }

    [Fact]
    public void NoSpaceStopsDestination()
    {
        _ya.Total = 3;
        Write(S("big.bin"), "0123456789", T0);
        var r = Run();
        Assert.Equal(1, r.Errors);
        Assert.Contains(r.ErrorMessages, m => m.Contains("не хватает места"));
    }

    [Fact]
    public void TooBigFileIsSkippedOthersCopied()
    {
        _ya.MaxFile = 5;
        Write(S("big.bin"), "0123456789", T0);
        Write(S("small.txt"), "ok", T0);
        var r = Run();
        Assert.Equal(1, r.Copied);
        Assert.Equal(1, r.Skipped);
        Assert.Contains(r.Warnings, w => w.Contains("больше допустимого"));
    }

    sealed class PlanUi : SilentUi
    {
        public ProgressEvent? Planned;
        public long LastCopyBytes;
        public override void Progress(ProgressEvent e)
        {
            if (e.Kind == ProgressKind.Planned) Planned = e;
            if (e.Kind == ProgressKind.FileBytes && e.Act == "copy") LastCopyBytes = e.Bytes;
        }
    }

    [Fact]
    public void PlanTellsProgressThatCloudHasNoSecondPass()
    {
        // Ход до 50% и скачок на 100%: у облака проверка не перечитывает файл.
        Write(S("a.bin"), new string('x', 3000), T0);
        var ui = new PlanUi();
        Run(RunMode.Scheduled, ui);
        Assert.NotNull(ui.Planned);
        Assert.Equal(3000, ui.Planned!.Bytes);
        Assert.Equal(0, ui.Planned.VerifyBytes);
        Assert.Contains("/Архив", ui.Planned.CloudDests!);
        Assert.Equal(3000, ui.LastCopyBytes);
    }

    [Fact]
    public void SlowCloudChecksumFallsBackToSize()
    {
        // Яндекс считает сумму большого файла не сразу: загрузка не повторяется,
        // файл принимается по размеру, сумма сверяется при следующем запуске.
        Write(S("фильм.mkv"), "кадры", T0);
        _ya.HideSha = true;
        var r = Run();
        Assert.True(r.Errors == 0, string.Join(" | ", r.ErrorMessages));
        Assert.Equal(1, r.Copied);
        Assert.Equal(1, _ya.Log.Count(l => l.Contains("/upload")));
        _ya.HideSha = false;
        var again = Run();
        Assert.Equal((0, 0, 0), (again.Copied, again.Replaced, again.Errors));
    }

    [Fact]
    public void SlowAnswerAfterUploadIsAwaited()
    {
        // Сценарий из ручной проверки: все данные отправлены, Яндекс отвечает спустя время.
        Write(S("фильм.mkv"), "кадры", T0);
        _ya.AcceptDelay = TimeSpan.FromSeconds(1);
        var r = Run();
        Assert.Equal((1, 0), (r.Copied, r.Errors));
        Assert.Equal(1, _ya.Log.Count(l => l.Contains("/upload")));
    }

    [Fact]
    public void NoAnswerButFileLandedCountsAsUploaded()
    {
        YandexStorage.AcceptTimeout = TimeSpan.FromMilliseconds(300);
        Write(S("фильм.mkv"), "кадры", T0);
        _ya.AcceptDelay = TimeSpan.FromSeconds(30);   // ответ так и не придёт вовремя
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = Run();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal((1, 0), (r.Copied, r.Errors));
        Assert.Equal(1, _ya.Log.Count(l => l.Contains("/upload")));
        Assert.Equal(new[] { "Работа/фильм.mkv" }, _ya.Files("/Архив"));
    }

    [Fact]
    public void Accepted202FileAppearsLater()
    {
        Write(S("фильм.mkv"), "кадры", T0);
        _ya.Accept202 = true;
        var r = Run();
        Assert.Equal((1, 0), (r.Copied, r.Errors));
        Assert.Equal(new[] { "Работа/фильм.mkv" }, _ya.Files("/Архив"));
    }

    [Fact]
    public void StopDuringCloudRunEndsPromptly()
    {
        Write(S("a.txt"), "a", T0);
        Write(S("b.txt"), "b", T0);
        using var cts = new CancellationTokenSource();
        _ya.OnUpload = cts.Cancel;   // «Остановить» сразу после первой загрузки
        _clock += 60;
        var e = new Engine(_db, new RecUi(), () => _clock, d => new YandexStorage(_api, d.Path));
        var task = Task.Run(() => e.Run(_p, RunMode.Manual, cts.Token));
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "запуск не остановился");
        Assert.True(task.Result.Cancelled);
        Assert.DoesNotContain(_ya.Files("/Архив"), f => f.Contains("~sync"));   // временный файл убран
    }

    [Fact]
    public void CloudDestinationsValidated()
    {
        var other = new Project
        {
            Name = "Другой",
            Destinations = { new Destination { Path = "/Архив/Внутри", Kind = DestKind.Yandex, Account = "tester" } },
        };
        var errors = ConfigValidator.Validate(new[] { _p, other });
        Assert.Contains(errors, e => e.Message.Contains("вложена"));
        other.Destinations[0].Account = "другой";
        Assert.Empty(ConfigValidator.Validate(new[] { _p, other }));
    }
}
