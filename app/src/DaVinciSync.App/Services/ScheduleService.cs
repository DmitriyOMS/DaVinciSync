using System.Windows;
using System.Windows.Threading;
using DaVinciSync.Core;
using Microsoft.Win32;

namespace DaVinciSync.App.Services;

/// <summary>
/// Встроенный планировщик. Раз в 30 секунд, при старте программы и после выхода
/// из сна проверяет расписания включённых проектов. Срабатывание, замеченное
/// вовремя, запускается сразу; замеченное поздно (компьютер был выключен, спал,
/// программа была закрыта) — пропущенный запуск, о котором программа спрашивает.
/// </summary>
public sealed class ScheduleService : IDisposable
{
    public sealed record Missed(Project Project, DateTime Due);

    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly Func<IReadOnlyList<Project>> _projects;
    readonly Action<IReadOnlyList<Project>> _runScheduled;
    readonly Func<IReadOnlyList<Missed>, bool> _askMissed;
    bool _afterGap = true;   // первая проверка после старта: всё найденное — пропущено
    bool _asking;

    public ScheduleService(Func<IReadOnlyList<Project>> projects, Action<IReadOnlyList<Project>> runScheduled,
                           Func<IReadOnlyList<Missed>, bool> askMissed)
    {
        _projects = projects;
        _runScheduled = runScheduled;
        _askMissed = askMissed;
        _timer.Tick += (_, _) => Check();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public void Start()
    {
        _timer.Start();
        Check();
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // Сон и гибернация: срабатывание во время сна — пропущенный запуск,
        // спросить о нём сразу после пробуждения.
        if (e.Mode == PowerModes.Resume)
            Application.Current?.Dispatcher.BeginInvoke(() => { _afterGap = true; Check(); });
    }

    static DateTime FromUnix(double t) => DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)).LocalDateTime;
    static double ToUnix(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>Новое или изменённое расписание отсчитывается от текущего момента.</summary>
    public static void ResetMark(string projectId) => App.Db.SetScheduleMark(projectId, ToUnix(DateTime.Now));

    public static DateTime? NextRun(Project p)
    {
        if (!p.Enabled || p.Schedule.Kind == ScheduleKind.Off) return null;
        var mark = App.Db.ScheduleMark(p.Id) is double m ? FromUnix(m) : DateTime.Now;
        return Scheduler.Next(p.Schedule, mark, DateTime.Now);
    }

    public void Check()
    {
        if (_asking) return;   // пока открыт вопрос о пропущенных запусках
        var now = DateTime.Now;
        var onTime = new List<Project>();
        var missed = new List<Missed>();

        foreach (var p in _projects())
        {
            // Выключенный проект и проект без расписания не накапливают пропусков.
            if (!p.Enabled || p.Schedule.Kind == ScheduleKind.Off || Scheduler.Validate(p.Schedule) != null)
            {
                App.Db.SetScheduleMark(p.Id, ToUnix(now));
                continue;
            }
            if (App.Db.ScheduleMark(p.Id) is not double mark)
            {
                App.Db.SetScheduleMark(p.Id, ToUnix(now));
                continue;
            }
            var due = Scheduler.LatestDue(p.Schedule, FromUnix(mark), now);
            if (due == null) continue;

            // Несколько пропущенных срабатываний дают один запуск.
            App.Db.SetScheduleMark(p.Id, ToUnix(now));
            if (_afterGap || Scheduler.IsLate(due.Value, now)) missed.Add(new Missed(p, due.Value));
            else onTime.Add(p);
        }
        _afterGap = false;

        if (onTime.Count > 0) _runScheduled(onTime);
        if (missed.Count == 0) return;

        foreach (var m in missed)
            App.Db.Log(m.Project.Id, "warning", "schedule_missed",
                $"Пропущен запуск по расписанию ({m.Due:dd.MM.yyyy HH:mm})");
        _asking = true;
        bool run;
        try { run = _askMissed(missed); }
        finally { _asking = false; }
        // Пропущенный запуск, выполненный из окна «Пропущенный запуск», идёт по правилам расписания.
        if (run) _runScheduled(missed.Select(m => m.Project).ToList());
        else foreach (var m in missed) App.Db.Log(m.Project.Id, "info", "schedule_missed_skip", "Пропущенный запуск отклонён");
    }

    public void Dispose()
    {
        _timer.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }
}
