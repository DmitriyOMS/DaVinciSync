using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using DaVinciSync.Core.Cloud;

namespace DaVinciSync.App.Views;

/// <summary>Выбор папки на Яндекс Диске: двойной щелчок — войти в папку.</summary>
public partial class YandexFolderDialog : Window
{
    readonly YandexClient _api;
    string _path = "/";
    int _loadId;

    public string? Result { get; private set; }

    public YandexFolderDialog(Window owner, YandexClient api, string accountTitle)
    {
        InitializeComponent();
        Owner = owner;
        _api = api;
        AccountText.Text = "Аккаунт: " + accountTitle;
        Loaded += async (_, _) => await LoadAsync("/");
    }

    async Task LoadAsync(string path)
    {
        var id = ++_loadId;
        _path = path;
        PathText.Text = path;
        UpButton.IsEnabled = path != "/";
        Folders.ItemsSource = null;
        UpdateChoose();
        StatusText.Text = "Загрузка…";
        StatusText.Visibility = Visibility.Visible;
        try
        {
            var items = await _api.ListAsync("disk:" + path);
            if (id != _loadId) return;
            var dirs = (items ?? new()).Where(i => i.IsDir).Select(i => i.Name)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
            Folders.ItemsSource = dirs;
            UpdateChoose();
            StatusText.Text = dirs.Count == 0 ? "Вложенных папок нет. Можно выбрать эту папку или создать новую." : "";
            StatusText.Visibility = dirs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception e) when (e is CloudException or HttpRequestException)
        {
            if (id != _loadId) return;
            StatusText.Text = "Не удалось открыть папку: " + e.Message;
        }
    }

    static string Join(string parent, string name) => parent == "/" ? "/" + name : parent + "/" + name;

    async void Folders_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Folders.SelectedItem is string name) await LoadAsync(Join(_path, name));
    }

    async void Folders_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Folders.SelectedItem is string name) { e.Handled = true; await LoadAsync(Join(_path, name)); }
        else if (e.Key == Key.Back && _path != "/") { e.Handled = true; Up_Click(sender, e); }
    }

    async void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_path == "/") return;
        var idx = _path.LastIndexOf('/');
        await LoadAsync(idx <= 0 ? "/" : _path[..idx]);
    }

    async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var name = InputDialog.Ask(this, "Новая папка", "Синхронизация");
        if (name == null) return;
        if (name.IndexOfAny(new[] { '/', '\\' }) >= 0) { StatusText.Text = "Имя папки не может содержать / и \\."; StatusText.Visibility = Visibility.Visible; return; }
        try
        {
            await _api.MkdirAsync("disk:" + Join(_path, name));
            await LoadAsync(Join(_path, name));
        }
        catch (Exception ex) when (ex is CloudException or HttpRequestException)
        {
            StatusText.Text = "Не удалось создать папку: " + ex.Message;
            StatusText.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Что будет выбрано: выделенная в списке папка, а если ничего не выделено — открытая.</summary>
    string Target => Folders.SelectedItem is string name ? Join(_path, name) : _path;

    void Folders_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateChoose();

    void UpdateChoose()
    {
        var t = Target;
        ChooseButton.Content = t == "/" ? "Выбрать корень Диска" : $"Выбрать «{t[(t.LastIndexOf('/') + 1)..]}»";
        ChosenText.Text = "Файлы будут копироваться в: " + t;
    }

    void Choose_Click(object sender, RoutedEventArgs e)
    {
        var target = Target;
        if (target == "/")
        {
            var r = MessageDialog.Show(this, "DaVinciSync", DialogIcon.Warning, "Копировать в корень Диска?",
                "Обычно для копий заводят отдельную папку, чтобы они не смешивались с остальными файлами на Диске.",
                new[] { new DialogButton("Отмена", "cancel", IsCancel: true), new DialogButton("Да, в корень", "ok", Primary: true) });
            if (r != "ok") return;
        }
        Result = target;
        DialogResult = true;
    }

    public static string? Pick(Window owner, YandexClient api, string accountTitle)
    {
        var d = new YandexFolderDialog(owner, api, accountTitle);
        return d.ShowDialog() == true ? d.Result : null;
    }
}
