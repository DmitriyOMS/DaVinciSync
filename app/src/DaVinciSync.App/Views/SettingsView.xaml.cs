using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using DaVinciSync.App.Services;
using DaVinciSync.Core;

namespace DaVinciSync.App.Views;

/// <summary>Закладка «Настройки». Изменения применяются и сохраняются сразу.</summary>
public partial class SettingsView : UserControl
{
    Func<AppSettings> _settings = () => new AppSettings();
    Action _save = () => { };
    Func<string, int> _destsUsingAccount = _ => 0;
    bool _loading;

    public SettingsView()
    {
        InitializeComponent();
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = $"Версия {v?.ToString(3)} · данные: {App.DataDir}";
    }

    /// <param name="destsUsingAccount">Сколько назначений проектов пишут в аккаунт (по логину).</param>
    public void Attach(Func<AppSettings> settings, Action save, Func<string, int> destsUsingAccount)
    {
        _settings = settings;
        _save = save;
        _destsUsingAccount = destsUsingAccount;
        Load();
    }

    Window? DialogOwner => Window.GetWindow(this);

    /// <summary>Перечитывает значения (при открытии закладки).</summary>
    public void Load()
    {
        _loading = true;
        var s = _settings();
        AutostartBox.IsChecked = s.StartWithWindows;
        CloseBox.SelectedIndex = (int)s.CloseAction;
        _loading = false;
        RefreshAccounts();
    }

    void RefreshAccounts()
    {
        var accounts = CloudAccounts.All("yandex");
        AccountList.ItemsSource = accounts;
        NoAccounts.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        YandexAppText.Text = CloudAccounts.YandexApp is { } app
            ? $"Приложение Яндекса: подключено (ClientID {app.ClientId[..Math.Min(8, app.ClientId.Length)]}…)"
            : "Приложение Яндекса: не настроено";
    }

    void Autostart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var on = AutostartBox.IsChecked == true;
        try
        {
            Autostart.Set(on);
            _settings().StartWithWindows = on;
            _save();
        }
        catch (Exception ex)
        {
            _loading = true;
            AutostartBox.IsChecked = !on;
            _loading = false;
            MessageDialog.Show(DialogOwner, "DaVinciSync", DialogIcon.Error, "Не удалось изменить автозапуск", ex.Message,
                new[] { new DialogButton("Понятно", "ok", Primary: true) });
        }
    }

    void Close_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CloseBox.SelectedIndex < 0) return;
        _settings().CloseAction = (CloseAction)CloseBox.SelectedIndex;
        _save();
    }

    void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CloudAccount acc) return;
        var used = _destsUsingAccount(acc.Login);
        var r = MessageDialog.Show(DialogOwner, "DaVinciSync", DialogIcon.Warning, $"Выйти из аккаунта {acc.Login}?",
            used > 0
                ? $"В этот аккаунт пишут назначения проектов ({used}). Пока вы снова не войдёте, копирование туда будет пропускаться с отметкой в журнале."
                : "Программа забудет доступ к этому аккаунту. Файлы на Яндекс Диске останутся.",
            new[] { new DialogButton("Отмена", "cancel", IsCancel: true), new DialogButton("Выйти", "out", Primary: true) });
        if (r != "out") return;
        CloudAccounts.Remove(acc.Provider, acc.Login);
        App.Db.Log(null, "info", "cloud_logout", $"Отключён аккаунт Яндекса {acc.Login}");
        RefreshAccounts();
    }

    void YandexApp_Click(object sender, RoutedEventArgs e)
    {
        if (DialogOwner is { } w) new YandexAppDialog(w).ShowDialog();
        RefreshAccounts();
    }
}
