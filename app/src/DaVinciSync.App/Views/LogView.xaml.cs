using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DaVinciSync.Core;

namespace DaVinciSync.App.Views;

/// <summary>Закладка «Журнал».</summary>
public partial class LogView : UserControl
{
    public sealed record Row(string Time, string Level, Brush LevelBrush, string Message);

    static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xA9, 0x48, 0x2F));
    static readonly Brush Err = new SolidColorBrush(Color.FromRgb(0xB0, 0x2A, 0x2A));
    static readonly Brush Info = new SolidColorBrush(Color.FromRgb(0x5E, 0x5D, 0x59));

    public LogView()
    {
        InitializeComponent();
    }

    /// <summary>Перечитывает журнал (при открытии закладки и по кнопке).</summary>
    public void Load()
    {
        var ru = new CultureInfo("ru-RU");
        Entries.ItemsSource = App.Db.LogEntries()
            .OrderByDescending(e => e.Ts)
            .Take(5000)
            .Select(e => new Row(
                Paths.FromMtime(e.Ts).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", ru),
                e.Level switch { "error" => "Ошибка", "warning" => "Внимание", _ => "Инфо" },
                e.Level switch { "error" => Err, "warning" => Warn, _ => Info },
                e.Message))
            .ToList();
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => Load();
}
