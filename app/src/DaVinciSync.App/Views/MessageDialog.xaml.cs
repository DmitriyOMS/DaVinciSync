using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DaVinciSync.App.Views;

public enum DialogIcon { Sync, Warning, Info, Error, Clock, Folder }

public sealed record DialogButton(string Text, string Result, bool Primary = false, bool Left = false, bool IsCancel = false);

/// <summary>Универсальное диалоговое окно в стиле макетов.</summary>
public partial class MessageDialog : Window
{
    public string Result { get; private set; } = "";

    static readonly Dictionary<DialogIcon, string> Icons = new()
    {
        [DialogIcon.Sync] = "M14,2 A12,12 0 1 1 13.99,2 Z M9,12.5 H19 L16,9.5 M19,15.5 H9 L12,18.5",
        [DialogIcon.Warning] = "M14,3.5 L25.5,24 H2.5 Z M14,11 V17 M14,20.3 V20.7",
        [DialogIcon.Info] = "M14,2.5 A11.5,11.5 0 1 1 13.99,2.5 Z M14,12.5 V19.5 M14,8.6 V9",
        [DialogIcon.Error] = "M14,2.5 A11.5,11.5 0 1 1 13.99,2.5 Z M10,10 L18,18 M18,10 L10,18",
        [DialogIcon.Clock] = "M14,2.5 A11.5,11.5 0 1 1 13.99,2.5 Z M14,8 V14.5 L18,17",
        [DialogIcon.Folder] = "M3,8.5 A2,2 0 0 1 5,6.5 H11 L13.5,9.5 H23 A2,2 0 0 1 25,11.5 V21 A2,2 0 0 1 23,23 H5 A2,2 0 0 1 3,21 Z M11,15.5 H17",
    };

    public MessageDialog(Window? owner, string caption, DialogIcon icon, string title, string body,
                         IEnumerable<DialogButton> buttons, UIElement? detail = null, string? note = null)
    {
        InitializeComponent();
        if (owner != null && owner.IsVisible) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = title;
        Header.Caption = caption;
        IconPath.Data = Geometry.Parse(Icons[icon]);
        TitleText.Text = title;
        BodyText.Text = body;
        if (detail != null) DetailHost.Content = detail;
        if (!string.IsNullOrEmpty(note)) { NoteText.Text = note; NoteText.Visibility = Visibility.Visible; }

        foreach (var b in buttons)
        {
            var btn = new Button
            {
                Content = b.Text,
                Margin = b.Left ? new Thickness(0, 0, 8, 0) : new Thickness(8, 0, 0, 0),
                IsDefault = b.Primary,
                IsCancel = b.IsCancel,
            };
            if (b.Primary) btn.Style = (Style)FindResource("Primary");
            else if (b.Left) btn.Style = (Style)FindResource("Ghost");
            var result = b.Result;
            btn.Click += (_, _) => { Result = result; DialogResult = true; };
            (b.Left ? LeftButtons : RightButtons).Children.Add(btn);
        }
    }

    public static string Show(Window? owner, string caption, DialogIcon icon, string title, string body,
                              IEnumerable<DialogButton> buttons, UIElement? detail = null, string? note = null)
    {
        var d = new MessageDialog(owner, caption, icon, title, body, buttons, detail, note);
        d.ShowDialog();
        return d.Result;   // пустая строка — окно закрыли крестиком
    }

    // ---- готовые блоки для деталей --------------------------------------------

    public static Border Card(UIElement content) => new()
    {
        Style = (Style)Application.Current.FindResource("CardBorder"),
        Padding = new Thickness(16),
        Child = content,
    };

    public static Grid KeyValueGrid(IEnumerable<(string Key, string Value)> rows)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int r = 0;
        foreach (var (k, v) in rows)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var kt = new TextBlock { Text = k, Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, 3, 12, 3), FontSize = 14 };
            var vt = new TextBlock { Text = v, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
            Grid.SetRow(kt, r); Grid.SetRow(vt, r); Grid.SetColumn(vt, 1);
            g.Children.Add(kt); g.Children.Add(vt);
            r++;
        }
        return g;
    }

    public static TextBlock Mono(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.FindResource("MonoText"),
        Margin = new Thickness(0, 0, 0, 10),
    };
}
