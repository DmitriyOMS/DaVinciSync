using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DaVinciSync.App.Services;
using DaVinciSync.App.Views;
using DaVinciSync.Core;
using DaVinciSync.Core.Cloud;
using Microsoft.Win32;

namespace DaVinciSync.App;

public partial class MainWindow : Window
{
    readonly ObservableCollection<ProjectVM> _projects = new();
    AppSettings _settings = new();
    bool _loading, _exiting, _trayHintShown;
    readonly RunCoordinator _runs;
    readonly ScheduleService _scheduler;
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(1) };

    ProjectVM? Current => ProjectList.SelectedItem as ProjectVM;
    public RunCoordinator Runs => _runs;

    public MainWindow()
    {
        InitializeComponent();
        LoadSettings();
        ProjectList.ItemsSource = _projects;
        if (_projects.Count > 0) ProjectList.SelectedIndex = 0;

        // Ход выполнения — на закладке «Выполнение»; ручной запуск сразу её открывает,
        // запуск по расписанию идёт в фоне (окно не перехватывает фокус).
        _runs = new RunCoordinator(Progress, OnProjectDone);
        _runs.Started += mode => { if (mode == RunMode.Manual) { ShowMain(); Tabs.SelectedItem = RunTab; } };
        Progress.PercentChanged += pct =>
        {
            RunBadge.Visibility = pct == null ? Visibility.Collapsed : Visibility.Visible;
            RunBadgeText.Text = pct ?? "";
        };
        Progress.OpenLogRequested += () => Tabs.SelectedItem = LogTab;
        SettingsPane.Attach(() => _settings, Save,
            login => _projects.Sum(p => p.Destinations.Count(x => x.Kind == DestKind.Yandex && x.Account == login)));
        _scheduler = new ScheduleService(() => _projects.Select(p => p.ToModel()).ToList(), RunScheduled, AskMissed);
        _clock.Tick += (_, _) => RefreshScheduleTexts();
        RefreshPanes();
    }

    /// <summary>Запуск фоновой работы: автозапуск, расписание, проверка пропущенных запусков.</summary>
    public void StartBackground()
    {
        try { Autostart.Set(_settings.StartWithWindows); }
        catch (Exception ex) { App.Db.Log(null, "warning", "autostart", "Не удалось обновить автозапуск: " + ex.Message); }
        _scheduler.Start();
        _clock.Start();
        RefreshScheduleTexts();
    }

    // ---- окно и трей -----------------------------------------------------------

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            var action = _settings.CloseAction;
            if (action == CloseAction.Ask)
            {
                // Флажок помнит последний выбор; «ОК» — свернуть в трей или выйти, по флажку.
                var toTray = new CheckBox { Content = "Сворачивать в трей", IsChecked = _settings.CloseToTray, Margin = new Thickness(0, 4, 0, 0) };
                var r = MessageDialog.Show(this, "DaVinciSync", DialogIcon.Info, "Закрыть окно?",
                    "В трее программа продолжит работать: проекты по расписанию будут выполняться. " +
                    "Без флажка программа завершится, и расписание не сработает, пока её снова не запустят.",
                    new[]
                    {
                        new DialogButton("Отмена", "cancel", IsCancel: true),
                        new DialogButton("ОК", "ok", Primary: true),
                    },
                    toTray,
                    "Чтобы не спрашивать, выберите действие в «Настройках».");
                if (r != "ok") { base.OnClosing(e); return; }
                var tray = toTray.IsChecked == true;
                action = tray ? CloseAction.Tray : CloseAction.Exit;
                if (_settings.CloseToTray != tray)
                {
                    _settings.CloseToTray = tray;
                    Save();
                }
            }
            if (action == CloseAction.Exit)
            {
                Dispatcher.BeginInvoke(ExitApp);   // после выхода из обработчика закрытия
            }
            else
            {
                // Трей: окно скрывается, расписание продолжает работать.
                Hide();
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    App.Tray?.Notify("DaVinciSync работает в трее",
                        "Проекты по расписанию будут выполняться. Чтобы выйти, щёлкните значок правой кнопкой → «Выйти».", warning: false);
                }
            }
        }
        base.OnClosing(e);
    }

    public void ShowMain()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Щелчок по значку: открывает окно; если идёт запуск — сразу на «Выполнении».</summary>
    public void OnTrayClick()
    {
        ShowMain();
        if (_runs.Busy) Tabs.SelectedItem = RunTab;
    }

    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;   // выбор в списках внутри закладок
        if (Tabs.SelectedItem == LogTab) LogPane.Load();
        else if (Tabs.SelectedItem == SettingsTab) SettingsPane.Load();
    }

    public void RunAllFromTray() => RunAll_Click(this, new RoutedEventArgs());

    /// <summary>Выход: текущая операция корректно прерывается, без порчи файлов.</summary>
    public async void ExitApp()
    {
        if (_exiting) return;
        if (_runs.Busy)
        {
            var r = MessageDialog.Show(IsVisible ? this : null, "DaVinciSync", DialogIcon.Warning, "Идёт копирование",
                "Если выйти сейчас, программа остановится после текущего файла. Уже записанные файлы не пострадают, остальные скопируются при следующем запуске.",
                new[] { new DialogButton("Отмена", "cancel", IsCancel: true), new DialogButton("Остановить и выйти", "exit", Primary: true) });
            if (r != "exit") return;
        }
        _exiting = true;
        _scheduler.Dispose();
        _clock.Stop();
        if (_runs.Busy)
        {
            // Ждём остановки не дольше 15 секунд: прерванная запись безопасна —
            // прежняя версия не тронута, а незаконченное доводится при следующем запуске.
            try
            {
                await BusyDialog.RunAsync<bool>(this, "Остановка копирования",
                    "Программа завершает текущую операцию и закроется сама.",
                    async ct =>
                    {
                        await Task.WhenAny(_runs.StopAllAsync(), Task.Delay(TimeSpan.FromSeconds(15), ct));
                        return true;
                    });
            }
            catch (OperationCanceledException) { }
            if (_runs.Busy) App.Db.Log(null, "warning", "exit_forced", "Выход до завершения операции: незаконченное будет доведено при следующем запуске.");
        }
        Application.Current.Shutdown();
    }

    /// <summary>Выход из Windows или выключение: остановить синхронно, с ограничением по времени.</summary>
    public void StopForSessionEnd()
    {
        _exiting = true;
        _scheduler.Dispose();
        _runs.StopAll(TimeSpan.FromSeconds(20));
    }

    // ---- настройки -----------------------------------------------------------

    void LoadSettings()
    {
        _loading = true;
        _settings = SettingsStore.Load(App.SettingsPath);
        foreach (var p in _settings.Projects) _projects.Add(Hook(ProjectVM.From(p)));
        _loading = false;
    }

    ProjectVM Hook(ProjectVM vm)
    {
        vm.Changed = Save;
        foreach (var e in vm.Sources.Concat(vm.Destinations)) e.Changed = Save;
        vm.Sources.CollectionChanged += OnEntriesChanged;
        vm.Destinations.CollectionChanged += OnEntriesChanged;
        return vm;
    }

    void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null) foreach (EntryVM x in e.NewItems) x.Changed = Save;
        Save();
        RefreshPanes();
    }

    void Save()
    {
        if (_loading) return;
        _settings.Projects = _projects.Select(p => p.ToModel()).ToList();
        SettingsStore.Save(App.SettingsPath, _settings);
        RefreshScheduleTexts();
        ShowValidation();
    }

    // ---- отображение -----------------------------------------------------------

    void RefreshPanes()
    {
        var p = Current;
        ProjectPane.DataContext = p;
        ProjectPane.Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
        EmptyPane.Visibility = p == null ? Visibility.Visible : Visibility.Collapsed;
        NoSources.Visibility = p?.Sources.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        NoDests.Visibility = p?.Destinations.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (p != null) RefreshScheduleText(p);
        ShowValidation();
    }

    void RefreshScheduleTexts()
    {
        foreach (var p in _projects) RefreshScheduleText(p);
    }

    static void RefreshScheduleText(ProjectVM p)
    {
        if (p.Schedule.Kind == ScheduleKind.Off) { p.ScheduleText = "Выключено — проект запускается только вручную."; return; }
        var text = Scheduler.Describe(p.Schedule);
        text = char.ToUpper(text[0]) + text[1..];
        if (!p.Enabled) { p.ScheduleText = text + " · проект выключен, по расписанию не запускается"; return; }
        var next = ScheduleService.NextRun(p.ToModel());
        p.ScheduleText = next == null ? text : $"{text} · следующий запуск {Scheduler.FormatWhen(next.Value, DateTime.Now)}";
    }

    List<ConfigError> ShowValidation()
    {
        var errors = ConfigValidator.Validate(_projects.Select(p => p.ToModel()));
        var mine = Current == null ? new List<ConfigError>() : errors.Where(e => e.Project == Current.Name).ToList();
        ErrorBanner.Visibility = mine.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = "Проект нельзя запустить, пока не исправлена настройка:\n• " + string.Join("\n• ", mine.Select(e => e.Message));
        return errors;
    }

    void ProjectList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshPanes();

    // ---- проекты --------------------------------------------------------------

    void NewProject_Click(object sender, RoutedEventArgs e)
    {
        var name = InputDialog.Ask(this, "Новый проект", UniqueName("Новый проект"));
        if (name == null) return;
        var vm = Hook(new ProjectVM { Name = name });
        _projects.Add(vm);
        ProjectList.SelectedItem = vm;
        Save();
    }

    void CopyProject_Click(object sender, RoutedEventArgs e)
    {
        if (Current == null) return;
        var copy = Hook(ProjectVM.From(Current.ToModel().Duplicate(UniqueName(Current.Name + " (копия)"))));
        _projects.Add(copy);
        ProjectList.SelectedItem = copy;
        Save();
        MessageDialog.Show(this, "DaVinciSync", DialogIcon.Info, "Проект скопирован",
            "Источники перенесены в копию, а назначения нужно выбрать заново: два проекта не могут писать в одну папку.",
            new[] { new DialogButton("Понятно", "ok", Primary: true) });
    }

    void EditSchedule_Click(object sender, RoutedEventArgs e)
    {
        var p = Current;
        if (p == null) return;
        var s = ScheduleDialog.Ask(this, p.Name, p.Schedule);
        if (s == null) return;
        ScheduleService.ResetMark(p.Id);   // новое расписание отсчитывается от текущего момента
        p.Schedule = s;
        App.Db.Log(p.Id, "info", "schedule_set", "Расписание: " + Scheduler.Describe(s));
        RefreshScheduleText(p);
    }

    void RenameProject_Click(object sender, RoutedEventArgs e)
    {
        if (Current == null) return;
        var name = InputDialog.Ask(this, "Переименовать проект", Current.Name);
        if (name != null) Current.Name = name;
    }

    void DeleteProject_Click(object sender, RoutedEventArgs e)
    {
        var p = Current;
        if (p == null) return;
        var r = MessageDialog.Show(this, "DaVinciSync", DialogIcon.Warning, $"Удалить проект «{p.Name}»?",
            $"Будут удалены настройки проекта: источников — {p.Sources.Count}, назначений — {p.Destinations.Count}, расписание.\n\n" +
            "Файлы в папках и в облаках, включая копии _OLD, останутся на месте.",
            new[] { new DialogButton("Отмена", "cancel", IsCancel: true), new DialogButton("Удалить проект", "delete", Primary: true) });
        if (r != "delete") return;
        foreach (var s in p.Sources) App.Db.ForgetSource(s.Id);
        App.Db.ForgetScheduleMark(p.Id);
        _projects.Remove(p);
        if (_projects.Count > 0) ProjectList.SelectedIndex = 0;
        Save();
        RefreshPanes();
    }

    string UniqueName(string baseName)
    {
        var name = baseName;
        for (int i = 2; _projects.Any(p => p.Name == name); i++) name = $"{baseName} {i}";
        return name;
    }

    // ---- источники и назначения ------------------------------------------------

    string? PickFolder(string title)
    {
        var d = new OpenFolderDialog { Title = title, Multiselect = false };
        return d.ShowDialog(this) == true ? d.FolderName : null;
    }

    void AddSource_Click(object sender, RoutedEventArgs e)
    {
        if (Current == null) return;
        var path = PickFolder("Папка-источник");
        if (path == null) return;
        var entry = new EntryVM { Path = path };
        Current.Sources.Add(entry);
        if (!AcceptOrRollback(Current.Sources, entry)) return;

        var sameName = Current.Sources.Where(s => s.SourceKind == SourceKind.Folder).Count(s => string.Equals(new Source { Path = s.Path }.FolderName,
                                                  new Source { Path = path }.FolderName, StringComparison.OrdinalIgnoreCase));
        if (sameName > 1)
            MessageDialog.Show(this, "DaVinciSync", DialogIcon.Info, "Папки объединятся",
                "В проекте уже есть источник с таким же именем папки. В назначении они объединятся в одну папку: " +
                "из одинаковых файлов основным станет самый новый, остальные сохранятся как _OLD.",
                new[] { new DialogButton("Понятно", "ok", Primary: true) });
    }

    void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (Current == null) return;
        var d = new OpenFileDialog { Title = "Файлы для копирования в корень назначения", Multiselect = true, CheckFileExists = true };
        if (d.ShowDialog(this) != true) return;
        foreach (var file in d.FileNames)
        {
            if (Current.Sources.Any(s => string.Equals(s.Path, file, StringComparison.OrdinalIgnoreCase))) continue;
            var entry = new EntryVM { Path = file, SourceKind = SourceKind.File };
            Current.Sources.Add(entry);
            if (!AcceptOrRollback(Current.Sources, entry)) break;
        }
    }

    void AddDest_Click(object sender, RoutedEventArgs e)
    {
        if (Current == null) return;
        var path = PickFolder("Папка назначения");
        if (path == null) return;

        // Папка приложения «Яндекс Диск» на компьютере — это не облако: файл сначала
        // ляжет на диск компьютера, а в облако его потом выгрузит приложение Яндекса.
        if (path.Split('\\').Any(p => p.Equals("Yandex.Disk", StringComparison.OrdinalIgnoreCase)
                                      || p.Equals("YandexDisk", StringComparison.OrdinalIgnoreCase)))
        {
            var r = MessageDialog.Show(this, "DaVinciSync", DialogIcon.Info, "Это папка на компьютере",
                $"{path} — папка синхронизации приложения «Яндекс Диск» на этом компьютере. Файлы сначала займут место здесь, " +
                "а в облако их потом выгрузит приложение Яндекса; программа не узнает, дошли ли они.\n\n" +
                "Чтобы писать прямо в облако, добавьте назначение через «Облако ▾ → Яндекс Диск…».",
                new[]
                {
                    new DialogButton("Всё равно как папку", "local", Left: true),
                    new DialogButton("Отмена", "cancel", IsCancel: true),
                    new DialogButton("Прямо в облако…", "cloud", Primary: true),
                });
            if (r == "cloud") { AddYandex_Click(sender, e); return; }
            if (r != "local") return;
        }

        int foreign = 0;
        try { foreign = Directory.EnumerateFileSystemEntries(path).Count(x => !x.EndsWith(Database.ManifestName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (foreign > 0)
        {
            var r = MessageDialog.Show(this, $"Синхронизация · проект «{Current.Name}»", DialogIcon.Info,
                "Папка назначения не пустая",
                $"В {path} уже есть файлы и папки ({foreign}), которые программа не создавала. Они останутся на месте.\n\n" +
                "Если файл лежит по тому же пути, что и файл источника, программа сравнит версии. При замене прежняя версия сохранится как _OLD.",
                new[] { new DialogButton("Отмена", "cancel", IsCancel: true), new DialogButton("Продолжить", "ok", Primary: true) });
            if (r != "ok") return;
        }
        var entry = new EntryVM { Path = path };
        Current.Destinations.Add(entry);
        AcceptOrRollback(Current.Destinations, entry);
    }

    // ---- облако ----------------------------------------------------------------

    void Cloud_Click(object sender, RoutedEventArgs e)
    {
        CloudButton.ContextMenu.PlacementTarget = CloudButton;
        CloudButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        CloudButton.ContextMenu.IsOpen = true;
    }

    async void AddYandex_Click(object sender, RoutedEventArgs e)
    {
        var p = Current;
        if (p == null) return;
        if (!YandexAppDialog.Ensure(this)) return;

        var acc = await ChooseYandexAccountAsync();
        if (acc == null) return;

        var path = YandexFolderDialog.Pick(this, CloudAccounts.Yandex(acc.Login), $"{acc.DisplayName} ({acc.Login})");
        if (path == null) return;
        if (p.Destinations.Any(d => d.Kind == DestKind.Yandex && d.Account == acc.Login
                                    && string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)))
            return;
        var entry = new EntryVM { Path = path, Kind = DestKind.Yandex, Account = acc.Login };
        p.Destinations.Add(entry);
        if (AcceptOrRollback(p.Destinations, entry))
            App.Db.Log(p.Id, "info", "dest_added", $"Добавлено назначение: Яндекс Диск {path} ({acc.Login})");
    }

    /// <summary>Подключённый аккаунт Яндекса или вход в новый.</summary>
    async Task<CloudAccount?> ChooseYandexAccountAsync()
    {
        var accounts = CloudAccounts.All("yandex");
        if (accounts.Count > 0)
        {
            var buttons = new List<DialogButton> { new("Другой аккаунт…", "new", Left: true) };
            buttons.AddRange(accounts.Take(3).Select((a, i) => new DialogButton(a.Login, "acc" + i, Primary: i == 0)));
            var r = MessageDialog.Show(this, "DaVinciSync · Яндекс Диск", DialogIcon.Folder, "Какой аккаунт использовать?",
                "Выберите подключённый аккаунт Яндекса или войдите в другой.", buttons);
            if (r.StartsWith("acc")) return accounts[int.Parse(r[3..])];
            if (r != "new") return null;
        }
        return await SignInYandexAsync();
    }

    async Task<CloudAccount?> SignInYandexAsync()
    {
        var app = CloudAccounts.YandexApp;
        if (app == null) return null;
        try
        {
            var acc = await BusyDialog.RunAsync(this, "Вход в Яндекс",
                "В браузере открылась страница Яндекса. Войдите в аккаунт и разрешите доступ — программа продолжит сама.",
                ct => YandexAuth.SignInAsync(app, ct));
            CloudAccounts.Upsert(acc);
            App.Db.Log(null, "info", "cloud_login", $"Подключён аккаунт Яндекса {acc.Login}");
            Activate();
            return acc;
        }
        catch (OperationCanceledException)
        {
            App.Db.Log(null, "info", "cloud_login_cancelled", "Вход в Яндекс отменён");
            return null;
        }
        catch (Exception ex) when (ex is CloudException or HttpRequestException or System.Text.Json.JsonException)
        {
            App.Db.Log(null, "error", "cloud_login_failed", "Вход в Яндекс не удался: " + ex.Message);
            Activate();
            var r = MessageDialog.Show(this, "DaVinciSync · Яндекс Диск", DialogIcon.Error, "Не удалось войти в Яндекс", ex.Message,
                new[] { new DialogButton("Данные приложения…", "app", Left: true), new DialogButton("Понятно", "ok", Primary: true) });
            if (r == "app") new YandexAppDialog(this).ShowDialog();
            return null;
        }
    }

    /// <summary>Добавленная запись не должна создавать опасную конфигурацию.</summary>
    bool AcceptOrRollback(ObservableCollection<EntryVM> list, EntryVM entry)
    {
        var errors = ConfigValidator.Validate(_projects.Select(p => p.ToModel()))
            .Where(x => x.Message.Contains(entry.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count == 0) return true;
        list.Remove(entry);
        MessageDialog.Show(this, "DaVinciSync", DialogIcon.Warning, "Так настроить нельзя",
            string.Join("\n", errors.Select(x => x.Message)),
            new[] { new DialogButton("Понятно", "ok", Primary: true) });
        return false;
    }

    void RemoveEntry_Click(object sender, RoutedEventArgs e)
    {
        if (Current == null || (sender as FrameworkElement)?.Tag is not EntryVM entry) return;
        if (Current.Sources.Remove(entry))
            App.Db.ForgetSource(entry.Id);   // его папка в назначении остаётся, программа её больше не трогает
        else
            Current.Destinations.Remove(entry);
    }

    // ---- запуск ---------------------------------------------------------------

    void RunProject_Click(object sender, RoutedEventArgs e)
    {
        var p = Current;
        if (p == null) return;
        if (!p.Enabled)
        {
            var r = MessageDialog.Show(this, "DaVinciSync", DialogIcon.Info, "Запустить выключенный проект?",
                $"Проект «{p.Name}» выключен: он не запускается по расписанию и через «Запустить все». Запустить его один раз сейчас?",
                new[] { new DialogButton("Отмена", "cancel", IsCancel: true), new DialogButton("Запустить", "run", Primary: true) });
            if (r != "run") return;
        }
        StartRun(new[] { p });
    }

    void RunAll_Click(object sender, RoutedEventArgs e)
    {
        var list = _projects.Where(p => p.Enabled).ToList();
        if (list.Count == 0)
        {
            MessageDialog.Show(this, "DaVinciSync", DialogIcon.Info, "Нет включённых проектов",
                "«Запустить все» запускает только проекты с галочкой.",
                new[] { new DialogButton("Понятно", "ok", Primary: true) });
            return;
        }
        StartRun(list);
    }

    void StartRun(IEnumerable<ProjectVM> vms)
    {
        var list = vms.ToList();
        var errors = ConfigValidator.Validate(_projects.Select(p => p.ToModel()));
        var bad = list.Where(p => errors.Any(x => x.Project == p.Name)).ToList();
        if (bad.Count > 0)
        {
            MessageDialog.Show(this, "DaVinciSync", DialogIcon.Warning, "Есть ошибки настройки",
                "Эти проекты не будут запущены, пока не исправлена настройка: " + string.Join(", ", bad.Select(b => $"«{b.Name}»")) + ".",
                new[] { new DialogButton("Понятно", "ok", Primary: true) });
            list = list.Except(bad).ToList();
            if (list.Count == 0) return;
        }
        if (!_runs.Enqueue(list.Select(p => p.ToModel()), RunMode.Manual))
            MessageDialog.Show(this, "DaVinciSync", DialogIcon.Clock, "Запуск поставлен в очередь",
                "Сейчас выполняется другой запуск. Проекты всегда выполняются по очереди: этот начнётся сразу после него.",
                new[] { new DialogButton("Понятно", "ok", Primary: true) });
    }

    void OnProjectDone(string id, Report? rep)
    {
        var vm = _projects.FirstOrDefault(p => p.Id == id);
        if (vm == null) return;
        var when = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        vm.LastResult = rep == null ? $"{when} · ошибка"
            : rep.Cancelled ? $"{when} · остановлен"
            : $"{when} · скопировано {rep.Copied}, заменено {rep.Replaced}, в _OLD {rep.MovedToOld}, пропущено {rep.Skipped}, ошибок {rep.Errors}";
        RefreshScheduleText(vm);
    }

    // ---- расписание ------------------------------------------------------------

    /// <summary>Запуск по расписанию: без диалогов; проекты с ошибкой настройки пропускаются.</summary>
    void RunScheduled(IReadOnlyList<Project> projects)
    {
        var errors = ConfigValidator.Validate(_projects.Select(p => p.ToModel()));
        var ok = new List<Project>();
        foreach (var p in projects)
        {
            var mine = errors.Where(x => x.Project == p.Name).ToList();
            if (mine.Count == 0) { ok.Add(p); continue; }
            var msg = "Запуск по расписанию пропущен: ошибка настройки. " + string.Join(" ", mine.Select(x => x.Message));
            App.Db.Log(p.Id, "error", "schedule_config", msg);
            App.Tray?.Notify($"«{p.Name}»: ошибка", msg);
        }
        if (ok.Count > 0) _runs.Enqueue(ok, RunMode.Scheduled);
    }

    /// <summary>Окно «Пропущенный запуск». True — выполнить.</summary>
    bool AskMissed(IReadOnlyList<ScheduleService.Missed> missed)
    {
        var now = DateTime.Now;
        var grid = MessageDialog.KeyValueGrid(missed.Select(m => (Key: m.Project.Name, Value: "по расписанию " + Scheduler.FormatWhen(m.Due, now))));
        var d = new MessageDialog(IsVisible ? this : null, "DaVinciSync · расписание", DialogIcon.Clock,
            missed.Count == 1 ? "Пропущенный запуск" : "Пропущенные запуски",
            "Пока компьютер был выключен, спал или программа была закрыта, по расписанию должны были выполниться проекты:",
            new[] { new DialogButton("Пропустить", "skip", IsCancel: true), new DialogButton("Выполнить", "run", Primary: true) },
            MessageDialog.Card(grid),
            "Пропущенный запуск идёт по правилам расписания: без вопросов, более новые файлы в назначении пропускаются.");
        if (!IsVisible) d.Topmost = true;
        d.ShowDialog();
        return d.Result == "run";
    }
}
