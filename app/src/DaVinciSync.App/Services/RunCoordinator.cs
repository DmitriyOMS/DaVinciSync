using DaVinciSync.App.Views;
using DaVinciSync.Core;

namespace DaVinciSync.App.Services;

/// <summary>
/// Очередь запусков. Проекты всегда выполняются строго по очереди: новый запуск
/// (ручной или по расписанию), пришедший во время выполнения, ждёт его конца.
/// Если проект уже ждёт запуска по расписанию, повторное срабатывание не добавляет
/// второй запуск — несколько срабатываний дают один.
/// Ход показывает закладка «Выполнение» главного окна.
/// </summary>
public sealed class RunCoordinator
{
    sealed record Batch(List<Project> Projects, RunMode Mode);

    readonly Queue<Batch> _pending = new();
    readonly ProgressView _view;
    readonly Action<string, Report?> _onProjectDone;

    /// <summary>Начался запуск (ручной — главное окно переключается на «Выполнение»).</summary>
    public event Action<RunMode>? Started;

    public bool Busy => _view.Busy;

    public RunCoordinator(ProgressView view, Action<string, Report?> onProjectDone)
    {
        _view = view;
        _onProjectDone = onProjectDone;
        _view.Finished += StartNext;
    }

    /// <summary>Возвращает false, если запуск поставлен в очередь за текущим.</summary>
    public bool Enqueue(IEnumerable<Project> projects, RunMode mode)
    {
        var list = projects.ToList();
        if (mode == RunMode.Scheduled)
            list = list.Where(p => !_pending.Any(b => b.Mode == RunMode.Scheduled && b.Projects.Any(x => x.Id == p.Id))).ToList();
        if (list.Count == 0) return !Busy;

        _pending.Enqueue(new Batch(list, mode));
        if (Busy) return false;
        StartNext();
        return true;
    }

    void StartNext()
    {
        if (_pending.Count == 0 || Busy) return;
        var batch = _pending.Dequeue();
        _view.Begin(batch.Projects, batch.Mode, _onProjectDone);
        Started?.Invoke(batch.Mode);
    }

    /// <summary>Отменяет ожидающие запуски и останавливает текущий.</summary>
    public async Task StopAllAsync()
    {
        _pending.Clear();
        if (Busy) await _view.StopAndWaitAsync();
    }

    public void StopAll(TimeSpan timeout)
    {
        _pending.Clear();
        if (Busy) _view.StopAndWait(timeout);
    }
}
