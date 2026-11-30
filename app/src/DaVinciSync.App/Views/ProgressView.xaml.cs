using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DaVinciSync.Core;

namespace DaVinciSync.App.Views;

/// <summary>Закладка «Выполнение»: очередь проектов, ход текущего проекта, ход по
/// назначениям, счётчики. Проекты выполняются строго по очереди; закладка
/// показывает один запуск за раз и переиспользуется для следующего.</summary>
public partial class ProgressView : UserControl, IEngineUi
{
    static readonly CultureInfo Ru = new("ru-RU");

    readonly ObservableCollection<QueueItemVM> _queue = new();
    readonly ObservableCollection<DestProgressVM> _dests = new();
    readonly ObservableCollection<string> _warnings = new();
    RunMode _mode;
    Action<string, Report?> _onProjectDone = (_, _) => { };
    CancellationTokenSource _cts = new();
    bool _stopAll, _finished = true;
    Task? _runTask;
    Task<Report>? _engineTask;

    /// <summary>Очередь обработана.</summary>
    public event Action? Finished;
    /// <summary>Процент для заголовка закладки; null — ничего не выполняется.</summary>
    public event Action<string?>? PercentChanged;
    /// <summary>«Открыть журнал».</summary>
    public event Action? OpenLogRequested;
    public RunMode Mode => _mode;
    public bool Busy => !_finished;

    // ход текущего проекта
    int _filesTotal, _filesDone, _copied, _replaced;
    long _bytesTotal, _bytesDone;
    Stopwatch _sw = new();

    // ход внутри текущего файла: запись и проверка копии
    string _curRel = "", _curDest = "", _phase = "";
    long _curSize, _curCopy, _curVerify;
    // единицы хода: запись + проверка (у облака проверка не читает файл и не считается)
    double _unitsTotal, _unitsDone;
    readonly HashSet<string> _cloudDests = new();
    bool CurIsCloud => _cloudDests.Contains(_curDest);
    // скорость записи за последние секунды
    readonly Queue<(double T, long Bytes)> _speedSamples = new();
    // ожидание после отправки всех данных (запись на диск / приём файла облаком)
    double _flushSince = -1;
    readonly System.Windows.Threading.DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };

    public ProgressView()
    {
        InitializeComponent();
        QueueList.ItemsSource = _queue;
        DestList.ItemsSource = _dests;
        WarningList.ItemsSource = _warnings;
        // Раз в секунду обновлять текст, даже когда событий нет (ожидание ответа облака).
        _tick.Tick += (_, _) => { if (_curRel.Length > 0) RefreshMain(); };
    }

    /// <summary>Окно для вопросов движка: главное окно, если оно открыто.</summary>
    Window? DialogOwner => Window.GetWindow(this) is { IsVisible: true } w ? w : null;

    /// <summary>Начинает новый запуск очереди проектов (предыдущий должен быть завершён).</summary>
    public void Begin(IEnumerable<Project> projects, RunMode mode, Action<string, Report?> onProjectDone)
    {
        if (!_finished) throw new InvalidOperationException("Предыдущий запуск ещё идёт");
        _mode = mode;
        _onProjectDone = onProjectDone;
        _queue.Clear();
        _warnings.Clear();
        foreach (var p in projects) _queue.Add(new QueueItemVM { Name = p.Name, Project = p });
        _stopAll = false;
        _finished = false;
        StopButton.IsEnabled = true;
        IdlePane.Visibility = Visibility.Collapsed;
        RunPane.Visibility = Visibility.Visible;
        _tick.Start();
        _runTask = RunQueueAsync();
    }

    /// <summary>Останавливает выполнение после текущего файла и ждёт завершения.</summary>
    public async Task StopAndWaitAsync()
    {
        RequestStop();
        if (_runTask != null) await _runTask;
    }

    /// <summary>То же синхронно, с ограничением по времени (выключение Windows).</summary>
    public void StopAndWait(TimeSpan timeout)
    {
        RequestStop();
        try { _engineTask?.Wait(timeout); } catch (AggregateException) { }
    }

    void RequestStop()
    {
        _stopAll = true;
        _cts.Cancel();
        StopButton.IsEnabled = false;
        CountsText.Text = "Останавливаю после текущего файла…";
    }

    async Task RunQueueAsync()
    {
        for (int i = 0; i < _queue.Count; i++)
        {
            var item = _queue[i];
            if (_stopAll) { item.State = QueueState.Cancelled; continue; }
            QueueInfo.Text = $"Проект {i + 1} из {_queue.Count} · {(_mode == RunMode.Manual ? "запуск вручную" : "по расписанию")}";
            ResetCurrent(item.Name);
            item.State = QueueState.Running;
            _cts = new CancellationTokenSource();
            var sw = Stopwatch.StartNew();
            Report? rep = null;
            try
            {
                var token = _cts.Token;
                _engineTask = Task.Run(() => new Engine(App.Db, this, storageFactory: Services.CloudAccounts.CreateStorage).Run(item.Project, _mode, token));
                rep = await _engineTask;
                item.Detail = FormatDuration(sw.Elapsed);
                item.State = rep.Cancelled ? QueueState.Cancelled : (rep.Errors > 0 ? QueueState.Failed : QueueState.Done);
                if (rep.Errors > 0) item.Detail = $"ошибок: {rep.Errors}";
                ShowReport(rep);
            }
            catch (Exception ex)
            {
                item.State = QueueState.Failed;
                item.Detail = ex.Message;
                _warnings.Add($"«{item.Name}»: {ex.Message}");
                App.Db.Log(item.Project.Id, "error", "crash", ex.ToString());
            }
            _onProjectDone(item.Project.Id, rep);
        }
        _finished = true;
        _tick.Stop();
        StopButton.IsEnabled = false;
        CurrentFile.Text = "";
        QueueInfo.Text = "Все проекты обработаны · " + DateTime.Now.ToString("HH:mm");
        App.Tray?.SetStatus(null);
        PercentChanged?.Invoke(null);
        Finished?.Invoke();
    }

    void ResetCurrent(string name)
    {
        CurrentName.Text = name;
        _filesTotal = _filesDone = _copied = _replaced = 0;
        _bytesTotal = _bytesDone = 0;
        _curRel = _curDest = _phase = "";
        _curSize = _curCopy = _curVerify = 0;
        _unitsTotal = _unitsDone = 0;
        _cloudDests.Clear();
        _speedSamples.Clear();
        _dests.Clear();
        MainBar.Value = 0;
        PercentText.Text = "0%";
        CountsText.Text = "Подготовка: сверка папок…";
        CurrentFile.Text = "";
        _sw = Stopwatch.StartNew();
        UpdateCounters(0, 0, 0, 0);
    }

    void UpdateCounters(int copied, int replaced, int skipped, int errors)
    {
        CopiedText.Text = copied.ToString(Ru);
        ReplacedText.Text = replaced.ToString(Ru);
        SkippedText.Text = skipped.ToString(Ru);
        ErrorsText.Text = errors.ToString(Ru);
    }

    void ShowReport(Report r)
    {
        UpdateCounters(r.Copied, r.Replaced, r.Skipped, r.Errors);
        MainBar.Value = 100;
        PercentText.Text = r.Cancelled ? "—" : "100%";
        CountsText.Text = r.Cancelled ? "Остановлено"
            : $"Готово: скопировано {r.Copied}, заменено {r.Replaced}, в _OLD {r.MovedToOld}, пропущено {r.Skipped}";
        foreach (var w in r.Warnings.Concat(r.ErrorMessages))
            if (!_warnings.Contains(w)) _warnings.Add(w);
    }

    // ---- IEngineUi (вызывается из фонового потока) -----------------------------

    public void Progress(ProgressEvent e) => Dispatcher.InvokeAsync(() => OnProgress(e));

    void OnProgress(ProgressEvent e)
    {
        switch (e.Kind)
        {
            case ProgressKind.DestSkipped:
                _dests.Add(new DestProgressVM { Name = e.Dest ?? "", Skipped = true });
                break;
            case ProgressKind.Planned:
                _filesTotal = e.Files;
                _bytesTotal = e.Bytes;
                _unitsTotal = e.Bytes + e.VerifyBytes;
                foreach (var c in e.CloudDests ?? Array.Empty<string>()) _cloudDests.Add(c);
                foreach (var (dest, n) in e.FilesPerDest ?? new Dictionary<string, int>())
                    _dests.Add(new DestProgressVM { Name = dest, Total = n });
                RefreshMain();
                break;
            case ProgressKind.FileStarted:
                _curRel = e.Rel ?? "";
                _curDest = e.Dest ?? "";
                _curSize = e.Bytes;
                _curCopy = _curVerify = 0;
                _phase = "copy";
                RefreshMain();
                break;
            case ProgressKind.FileBytes:
                _phase = e.Act ?? "copy";
                if (_phase == "verify") { _curCopy = _curSize; _curVerify = e.Bytes; }
                else { _curCopy = e.Bytes; _curVerify = 0; }
                var cur = _dests.FirstOrDefault(x => x.Name == e.Dest);
                if (cur != null && _curSize > 0)
                    cur.Fraction = CurIsCloud ? (double)_curCopy / _curSize : (_curCopy + _curVerify) / (2.0 * _curSize);
                RefreshMain();
                break;
            case ProgressKind.FileDone:
                _filesDone++;
                _bytesDone += e.Bytes;
                _unitsDone += _cloudDests.Contains(e.Dest ?? "") ? e.Bytes : 2.0 * e.Bytes;
                _curSize = _curCopy = _curVerify = 0;
                _curRel = "";
                if (e.Act == "replace") _replaced++;
                else if (e.Act != "skip") _copied++;
                var d = _dests.FirstOrDefault(x => x.Name == e.Dest);
                if (d != null) { d.Done++; d.Fraction = 0; }
                UpdateCounters(_copied, _replaced, 0, 0);
                RefreshMain();
                break;
        }
    }

    /// <summary>Общий ход считается по байтам: в локальную папку файл записывается и затем
    /// перечитывается для проверки (два прохода по объёму), в облако — только загружается.</summary>
    void RefreshMain()
    {
        double totalUnits = _unitsTotal;
        double doneUnits = _unitsDone + _curCopy + (CurIsCloud ? 0 : _curVerify);
        var pct = totalUnits > 0 ? Math.Min(100, 100 * doneUnits / totalUnits)
                : _filesTotal == 0 ? 100 : 100.0 * _filesDone / _filesTotal;
        // Пока файл не доведён до конца (проверка, переименование), 100% не показываем.
        if (_curRel.Length > 0) pct = Math.Min(pct, 99);
        MainBar.Value = pct;
        PercentText.Text = $"{pct:0}%";

        // скорость записи — за последние 5 секунд
        var now = _sw.Elapsed.TotalSeconds;
        var written = _bytesDone + _curCopy;
        _speedSamples.Enqueue((now, written));
        while (_speedSamples.Count > 2 && now - _speedSamples.Peek().T > 5) _speedSamples.Dequeue();
        var first = _speedSamples.Peek();
        var speed = now - first.T >= 1 ? (written - first.Bytes) / (now - first.T) : 0;

        var parts = new List<string>
        {
            $"{_filesDone} из {_filesTotal} файлов",
            $"{Size(Math.Min(written, _bytesTotal))} из {Size(_bytesTotal)}",
        };
        var flushing = _phase == "copy" && _curSize > 0 && _curCopy >= _curSize;
        if (!flushing) _flushSince = -1;
        else if (_flushSince < 0) _flushSince = now;
        var waited = flushing ? TimeSpan.FromSeconds(now - _flushSince) : TimeSpan.Zero;
        if (_phase == "copy" && speed > 0 && !flushing) parts.Add(Size((long)speed) + "/с");
        if (!flushing && doneUnits > 0 && totalUnits > doneUnits && now > 2)
        {
            var secs = now * (totalUnits - doneUnits) / doneUnits;
            parts.Add("осталось " + FormatDuration(TimeSpan.FromSeconds(secs), approx: true));
        }
        CountsText.Text = string.Join(" · ", parts);

        if (_curRel.Length == 0) CurrentFile.Text = "";
        else if (flushing)
            CurrentFile.Text = CurIsCloud
                ? $"Яндекс Диск принимает файл: {_curRel} · ждём {FormatDuration(waited)}" +
                  (waited.TotalSeconds >= 20 ? ". Большие файлы он проверяет несколько минут" : "")
                : $"Сохранение на диск: {_curRel}…";
        else if (_phase == "verify")
            CurrentFile.Text = $"Проверка копии: {_curRel} — {Pct(_curVerify, _curSize)}";
        else
            CurrentFile.Text = _curSize > 0
                ? $"Копирование: {_curRel} — {Size(_curCopy)} из {Size(_curSize)} ({Pct(_curCopy, _curSize)})"
                : $"Копирование: {_curRel}";
        App.Tray?.SetStatus($"{CurrentName.Text}: {pct:0}%");
        PercentChanged?.Invoke($"{pct:0}%");
    }

    static string Pct(long done, long total) => total <= 0 ? "100%" : $"{100.0 * done / total:0}%";

    public Answer ConfirmReplace(string rel, IReadOnlyList<DestEntry> entries) => Dispatcher.Invoke(() =>
    {
        var detail = new StackPanel();
        detail.Children.Add(MessageDialog.Mono(rel.Replace('/', '\\')));
        detail.Children.Add(MessageDialog.KeyValueGrid(
            new[] { (Key: "Источник", Value: Date(entries[0].SourceMtime)) }
            .Concat(entries.Select(x => (Key: x.DestPath, Value: Date(x.DestMtime))))));
        var old = OldName(rel);
        var r = MessageDialog.Show(DialogOwner, $"Синхронизация · проект «{CurrentName.Text}»", DialogIcon.Sync, "Заменить файл?",
            $"В источнике есть более новая версия. Текущая версия в назначении сохранится рядом как {old}.",
            new[]
            {
                new DialogButton("Отмена", "cancel", Left: true, IsCancel: true),
                new DialogButton("Нет", "no"),
                new DialogButton("Да для всех", "all"),
                new DialogButton("Да", "yes", Primary: true),
            },
            MessageDialog.Card(detail),
            "Ответ действует для всех назначений этого файла. «Да для всех» — до конца текущего запуска.");
        return r switch { "yes" => Answer.Yes, "all" => Answer.YesAll, "no" => Answer.No, _ => Answer.Cancel };
    });

    public Answer ConfirmDestNewer(string rel, IReadOnlyList<DestEntry> entries) => Dispatcher.Invoke(() =>
    {
        var detail = new StackPanel();
        detail.Children.Add(MessageDialog.Mono(rel.Replace('/', '\\')));
        detail.Children.Add(MessageDialog.KeyValueGrid(
            new[] { (Key: "Источник · старее", Value: Date(entries[0].SourceMtime)) }
            .Concat(entries.Select(x => (Key: x.DestPath + " · новее", Value: Date(x.DestMtime))))));
        var r = MessageDialog.Show(DialogOwner, $"Синхронизация · проект «{CurrentName.Text}»", DialogIcon.Warning,
            "В назначении более новая версия",
            $"Файл в назначении изменён позже, чем в источнике. Если заменить его, более новая версия сохранится как {OldName(rel)}.",
            new[]
            {
                new DialogButton("Отмена", "cancel", Left: true, IsCancel: true),
                new DialogButton("Да", "yes"),
                new DialogButton("Да для всех", "all"),
                new DialogButton("Нет, оставить", "no", Primary: true),
            },
            MessageDialog.Card(detail));
        return r switch { "yes" => Answer.Yes, "all" => Answer.YesAll, "no" => Answer.No, _ => Answer.Cancel };
    });

    public bool ConfirmThreshold(Source source, int missing, int total) => Dispatcher.Invoke(() =>
    {
        var r = MessageDialog.Show(DialogOwner, $"Синхронизация · проект «{CurrentName.Text}»", DialogIcon.Folder,
            "Похоже, источник пуст",
            $"В {source.Path} не найдено {missing} из {total} файлов, которые программа раньше скопировала. " +
            "Возможно, флешка подключена под другой буквой или папка ещё не загрузилась.",
            new[]
            {
                new DialogButton("Перенести в _OLD", "move", Left: true),
                new DialogButton("Не переносить", "keep", Primary: true, IsCancel: true),
            },
            note: "Новые и изменённые файлы копируются как обычно. Решение касается только переноса «удалённых» в _OLD.");
        return r == "move";
    });

    public void Notify(string title, string text) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (!_warnings.Contains(text)) _warnings.Add(text);
            App.Tray?.Notify(title, text);   // уведомление Windows (движок шлёт их только по расписанию)
        });

    // ---- кнопки --------------------------------------------------------------

    void Stop_Click(object sender, RoutedEventArgs e) => RequestStop();

    void OpenLog_Click(object sender, RoutedEventArgs e) => OpenLogRequested?.Invoke();

    // ---- форматирование ------------------------------------------------------

    static string Date(double mtime) =>
        mtime <= 0 ? "—" : Paths.FromMtime(mtime).ToLocalTime().ToString("d MMMM yyyy, HH:mm", Ru);

    static string OldName(string rel)
    {
        var name = rel[(rel.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? name + "_OLD" : name[..dot] + "_OLD" + name[dot..];
    }

    public static string Size(long b) => b switch
    {
        < 1024 => $"{b} Б",
        < 1024 * 1024 => $"{b / 1024.0:0.#} КБ",
        < 1024L * 1024 * 1024 => $"{b / 1024.0 / 1024:0.#} МБ",
        _ => $"{b / 1024.0 / 1024 / 1024:0.#} ГБ",
    };

    static string FormatDuration(TimeSpan t, bool approx = false)
    {
        var s = t.TotalSeconds < 60 ? $"{Math.Max(1, (int)t.TotalSeconds)} с"
              : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} мин {t.Seconds} с"
              : $"{(int)t.TotalHours} ч {t.Minutes} мин";
        return approx ? "около " + s : s;
    }
}
