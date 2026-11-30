using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DaVinciSync.Core;

namespace DaVinciSync.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Запись списка (источник или назначение) с чекбоксом.</summary>
public sealed class EntryVM : Observable
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DestKind Kind { get; init; } = DestKind.Local;
    public SourceKind SourceKind { get; init; } = SourceKind.Folder;
    /// <summary>Аккаунт облака (логин) — у облачного назначения.</summary>
    public string Account { get; init; } = "";

    string _path = "";
    public string Path { get => _path; set => Set(ref _path, value); }

    bool _enabled = true;
    public bool Enabled { get => _enabled; set { if (Set(ref _enabled, value)) Changed?.Invoke(); } }

    public string KindLabel => Kind switch
    {
        DestKind.Yandex => Account.Length > 0 ? $"Яндекс Диск · {Account}" : "Яндекс Диск",
        DestKind.OneDrive => "OneDrive",
        DestKind.GoogleDrive => "Google Диск",
        _ when SourceKind == SourceKind.File => "Файл → в корень",
        _ => Path.StartsWith(@"\\") ? "Сетевая папка" : "Папка",
    };

    public Action? Changed;
}

public sealed class ProjectVM : Observable
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    string _name = "";
    public string Name { get => _name; set { if (Set(ref _name, value)) Changed?.Invoke(); } }

    bool _enabled = true;
    public bool Enabled { get => _enabled; set { if (Set(ref _enabled, value)) Changed?.Invoke(); } }

    Schedule _schedule = new();
    public Schedule Schedule { get => _schedule; set { _schedule = value; Changed?.Invoke(); } }

    string _scheduleText = "";
    /// <summary>«ежедневно в 22:00 · следующий запуск завтра в 22:00».</summary>
    public string ScheduleText { get => _scheduleText; set => Set(ref _scheduleText, value); }

    public ObservableCollection<EntryVM> Sources { get; } = new();
    public ObservableCollection<EntryVM> Destinations { get; } = new();

    string _lastResult = "Ещё не запускался";
    public string LastResult { get => _lastResult; set => Set(ref _lastResult, value); }

    public Action? Changed;

    public static ProjectVM From(Project p)
    {
        var vm = new ProjectVM { Id = p.Id, _name = p.Name, _enabled = p.Enabled, _schedule = p.Schedule };
        foreach (var s in p.Sources) vm.Sources.Add(new EntryVM { Id = s.Id, Path = s.Path, Enabled = s.Enabled, SourceKind = s.Kind });
        foreach (var d in p.Destinations) vm.Destinations.Add(new EntryVM { Id = d.Id, Path = d.Path, Enabled = d.Enabled, Kind = d.Kind, Account = d.Account });
        return vm;
    }

    public Project ToModel() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        Schedule = Schedule,
        Sources = Sources.Select(s => new Source { Id = s.Id, Path = s.Path, Enabled = s.Enabled, Kind = s.SourceKind }).ToList(),
        Destinations = Destinations.Select(d => new Destination { Id = d.Id, Path = d.Path, Enabled = d.Enabled, Kind = d.Kind, Account = d.Account }).ToList(),
    };
}

// ---- окно выполнения ----------------------------------------------------------

public enum QueueState { Queued, Running, Done, Cancelled, Failed }

public sealed class QueueItemVM : Observable
{
    public required string Name { get; init; }
    public required Project Project { get; init; }

    QueueState _state = QueueState.Queued;
    public QueueState State { get => _state; set { if (Set(ref _state, value)) { Raise(nameof(StatusText)); Raise(nameof(IsRunning)); Raise(nameof(IsDone)); Raise(nameof(IsQueued)); } } }

    string _detail = "";
    public string Detail { get => _detail; set { if (Set(ref _detail, value)) Raise(nameof(StatusText)); } }

    public bool IsRunning => State == QueueState.Running;
    public bool IsDone => State is QueueState.Done or QueueState.Cancelled or QueueState.Failed;
    public bool IsQueued => State == QueueState.Queued;

    public string StatusText => State switch
    {
        QueueState.Queued => "В очереди",
        QueueState.Running => "Выполняется" + (Detail.Length > 0 ? " · " + Detail : ""),
        QueueState.Done => "Готово" + (Detail.Length > 0 ? " · " + Detail : ""),
        QueueState.Cancelled => "Остановлено",
        _ => "Ошибка" + (Detail.Length > 0 ? " · " + Detail : ""),
    };
}

public sealed class DestProgressVM : Observable
{
    public required string Name { get; init; }

    int _done, _total;
    public int Done { get => _done; set { if (Set(ref _done, value)) { Raise(nameof(Percent)); Raise(nameof(CountText)); } } }

    double _fraction;
    /// <summary>Доля текущего файла (0…1), чтобы полоса двигалась и внутри большого файла.</summary>
    public double Fraction { get => _fraction; set { if (Set(ref _fraction, value)) Raise(nameof(Percent)); } }
    public int Total { get => _total; set { if (Set(ref _total, value)) { Raise(nameof(Percent)); Raise(nameof(CountText)); } } }

    bool _skipped;
    public bool Skipped { get => _skipped; set { if (Set(ref _skipped, value)) { Raise(nameof(CountText)); Raise(nameof(IsActive)); } } }

    public bool IsActive => !Skipped;
    public double Percent => Total == 0 ? 100 : Math.Min(100, 100.0 * (Done + Fraction) / Total);
    public string CountText => Skipped ? "в журнале" : $"{Done} из {Total}";
}
