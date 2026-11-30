using System.IO;
using System.Windows;
using System.Windows.Threading;
using DaVinciSync.App.Services;
using DaVinciSync.Core;

namespace DaVinciSync.App;

public partial class App : Application
{
    /// <summary>Папка данных. DAVINCISYNC_DATA задаёт другую — для проверки, не трогая рабочие проекты.</summary>
    public static string DataDir { get; } = Environment.GetEnvironmentVariable("DAVINCISYNC_DATA") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DaVinciSync");

    static string InstanceSuffix => Environment.GetEnvironmentVariable("DAVINCISYNC_DATA") is { Length: > 0 } ? ".Test" : "";

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static string DbPath => Path.Combine(DataDir, "state.db");

    public static Database Db { get; private set; } = null!;
    public static Tray? Tray { get; private set; }

    const string MutexName = @"Local\DaVinciSync.SingleInstance";
    const string ShowEventName = @"Local\DaVinciSync.ShowWindow";

    static Mutex? _single;
    static bool _owner;
    EventWaitHandle? _showEvent;
    MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Одновременно может работать только один экземпляр программы.
        // Повторный запуск просто открывает окно уже работающей программы.
        _single = new Mutex(true, MutexName + InstanceSuffix, out var first);
        _owner = first;
        if (!first)
        {
            try { if (EventWaitHandle.TryOpenExisting(ShowEventName + InstanceSuffix, out var ev)) ev.Set(); } catch { }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        Directory.CreateDirectory(DataDir);
        Db = new Database(DbPath);
        Db.PurgeLog(Clock.UnixNow());

        base.OnStartup(e);

        _main = new MainWindow();
        MainWindow = _main;

        Tray = new Tray();
        Tray.Clicked += () => _main.OnTrayClick();
        Tray.OpenRequested += () => _main.ShowMain();
        Tray.RunAllRequested += () => _main.RunAllFromTray();
        Tray.ExitRequested += () => _main.ExitApp();

        ListenForSecondInstance();

        // При автозапуске с Windows программа стартует свёрнутой в трей.
        if (!e.Args.Contains(Autostart.TrayArg, StringComparer.OrdinalIgnoreCase)) _main.Show();

        // Проверка пропущенных запусков — после того как окно (или трей) появилось.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _main.StartBackground());
    }

    void ListenForSecondInstance()
    {
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName + InstanceSuffix);
        var t = new Thread(() =>
        {
            while (true)
            {
                try { _showEvent.WaitOne(); }
                catch (ObjectDisposedException) { return; }
                Dispatcher.BeginInvoke(() => _main?.ShowMain());
            }
        }) { IsBackground = true, Name = "SecondInstanceListener" };
        t.Start();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Выход из Windows или выключение: текущая операция корректно прерывается.
        try { _main?.StopForSessionEnd(); } catch { }
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Tray?.Dispose();
        Db?.Dispose();
        if (_owner) _single?.ReleaseMutex();
        base.OnExit(e);
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try { Db?.Log(null, "error", "crash", e.Exception.ToString()); } catch { }
        MessageBox.Show("Произошла ошибка:\n\n" + e.Exception.Message, "DaVinciSync",
                        MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
