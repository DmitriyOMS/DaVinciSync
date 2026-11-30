using System.Windows;
using System.Windows.Controls;
using DaVinciSync.Core;

namespace DaVinciSync.App.Views;

public partial class ScheduleDialog : Window
{
    readonly Dictionary<DayOfWeek, CheckBox> _days = new();
    public Schedule Result { get; private set; } = new();

    public ScheduleDialog(Window owner, string projectName, Schedule current)
    {
        InitializeComponent();
        Owner = owner;
        ProjectText.Text = $"Проект «{projectName}»";

        foreach (var d in Scheduler.Week)
        {
            var cb = new CheckBox { Content = Scheduler.DayShort(d), Margin = new Thickness(0, 0, 14, 0),
                                    IsChecked = current.Weekdays.Contains(d) };
            _days[d] = cb;
            DaysPanel.Children.Add(cb);
        }
        if (current.EveryHours > 0) HoursBox.Text = current.EveryHours.ToString();
        if (Scheduler.TryParseTime(current.Time, out var t))
            DailyTime.Text = WeekTime.Text = t.ToString(@"hh\:mm");

        (current.Kind switch
        {
            ScheduleKind.EveryNHours => HoursRadio,
            ScheduleKind.Daily => DailyRadio,
            ScheduleKind.Weekdays => WeekRadio,
            _ => OffRadio,
        }).IsChecked = true;
        UpdateEnabled();
    }

    void Kind_Changed(object sender, RoutedEventArgs e) => UpdateEnabled();

    void UpdateEnabled()
    {
        if (HoursBox == null) return;   // вызов во время InitializeComponent
        HoursBox.IsEnabled = HoursRadio.IsChecked == true;
        DailyTime.IsEnabled = DailyRadio.IsChecked == true;
        WeekTime.IsEnabled = DaysPanel.IsEnabled = WeekRadio.IsChecked == true;
        ErrorBox.Visibility = Visibility.Collapsed;
    }

    Schedule Build()
    {
        var s = new Schedule();
        if (HoursRadio.IsChecked == true)
        {
            s.Kind = ScheduleKind.EveryNHours;
            s.EveryHours = int.TryParse(HoursBox.Text.Trim(), out var h) ? h : 0;
        }
        else if (DailyRadio.IsChecked == true)
        {
            s.Kind = ScheduleKind.Daily;
            s.Time = DailyTime.Text.Trim();
        }
        else if (WeekRadio.IsChecked == true)
        {
            s.Kind = ScheduleKind.Weekdays;
            s.Time = WeekTime.Text.Trim();
            s.Weekdays = _days.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        }
        if (Scheduler.TryParseTime(s.Time, out var t)) s.Time = t.ToString(@"hh\:mm");
        return s;
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        var s = Build();
        var error = Scheduler.Validate(s);
        if (error != null)
        {
            ErrorText.Text = error;
            ErrorBox.Visibility = Visibility.Visible;
            return;
        }
        Result = s;
        DialogResult = true;
    }

    public static Schedule? Ask(Window owner, string projectName, Schedule current)
    {
        var d = new ScheduleDialog(owner, projectName, current);
        return d.ShowDialog() == true ? d.Result : null;
    }
}
