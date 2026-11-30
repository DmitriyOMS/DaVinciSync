using System.Globalization;

namespace DaVinciSync.Core;

/// <summary>
/// Расчёт срабатываний расписания. Все времена — локальные.
/// «Метка» проекта — момент, до которого срабатывания уже учтены
/// (выполнены, пропущены или отклонены). Несколько срабатываний после
/// метки сливаются в одно — последнее.
/// </summary>
public static class Scheduler
{
    /// <summary>Срабатывание, обнаруженное позже этого срока, считается пропущенным
    /// (компьютер был выключен, спал или программа была закрыта).</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(5);

    static readonly CultureInfo Ru = new("ru-RU");

    public static bool TryParseTime(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Replace('.', ':').Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m)
            || parts[1].Length != 2 || h > 23 || m > 59)
            return false;
        time = new TimeSpan(h, m, 0);
        return true;
    }

    /// <summary>Текст ошибки или null, если расписание задано правильно.</summary>
    public static string? Validate(Schedule s) => s.Kind switch
    {
        ScheduleKind.Off => null,
        ScheduleKind.EveryNHours when s.EveryHours is < 1 or > 168 => "Интервал — от 1 до 168 часов.",
        ScheduleKind.EveryNHours => null,
        _ when !TryParseTime(s.Time, out _) => "Время укажите в виде ЧЧ:ММ, например 22:00.",
        ScheduleKind.Weekdays when s.Weekdays.Count == 0 => "Отметьте хотя бы один день недели.",
        _ => null,
    };

    static bool DayAllowed(Schedule s, DateTime day) =>
        s.Kind == ScheduleKind.Daily || s.Weekdays.Contains(day.DayOfWeek);

    /// <summary>Последнее срабатывание в промежутке (mark, now] или null.</summary>
    public static DateTime? LatestDue(Schedule s, DateTime mark, DateTime now)
    {
        if (Validate(s) != null || now <= mark) return null;
        switch (s.Kind)
        {
            case ScheduleKind.EveryNHours:
            {
                var step = TimeSpan.FromHours(s.EveryHours);
                var n = (long)((now - mark).Ticks / step.Ticks);
                return n >= 1 ? mark + step * n : null;
            }
            case ScheduleKind.Daily:
            case ScheduleKind.Weekdays:
            {
                TryParseTime(s.Time, out var t);
                // Дальше года назад смотреть незачем: всё равно одно срабатывание.
                var stop = mark.Date > now.Date.AddDays(-400) ? mark.Date : now.Date.AddDays(-400);
                for (var day = now.Date; day >= stop; day = day.AddDays(-1))
                {
                    var at = day + t;
                    if (at <= now && at > mark && DayAllowed(s, day)) return at;
                    if (at <= mark) break;
                }
                return null;
            }
            default:
                return null;
        }
    }

    /// <summary>Ближайшее срабатывание после now (для подписи «следующий запуск»).</summary>
    public static DateTime? Next(Schedule s, DateTime mark, DateTime now)
    {
        if (Validate(s) != null) return null;
        switch (s.Kind)
        {
            case ScheduleKind.EveryNHours:
            {
                var step = TimeSpan.FromHours(s.EveryHours);
                if (mark > now) return mark + step;
                var n = (now - mark).Ticks / step.Ticks + 1;
                return mark + step * n;
            }
            case ScheduleKind.Daily:
            case ScheduleKind.Weekdays:
            {
                TryParseTime(s.Time, out var t);
                for (var day = now.Date; day <= now.Date.AddDays(8); day = day.AddDays(1))
                {
                    var at = day + t;
                    if (at > now && DayAllowed(s, day)) return at;
                }
                return null;
            }
            default:
                return null;
        }
    }

    public static bool IsLate(DateTime due, DateTime now) => now - due > LateAfter;

    static readonly DayOfWeek[] WeekOrder =
        { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
          DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };

    public static IReadOnlyList<DayOfWeek> Week => WeekOrder;

    public static string DayShort(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "Пн", DayOfWeek.Tuesday => "Вт", DayOfWeek.Wednesday => "Ср",
        DayOfWeek.Thursday => "Чт", DayOfWeek.Friday => "Пт", DayOfWeek.Saturday => "Сб", _ => "Вс",
    };

    /// <summary>Подпись расписания: «ежедневно в 22:00», «каждые 3 ч», «Пн, Ср, Пт в 09:30».</summary>
    public static string Describe(Schedule s)
    {
        if (Validate(s) != null) return "не задано";
        TryParseTime(s.Time, out var t);
        var time = t.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        return s.Kind switch
        {
            ScheduleKind.EveryNHours => $"каждые {s.EveryHours} ч",
            ScheduleKind.Daily => $"ежедневно в {time}",
            ScheduleKind.Weekdays => string.Join(", ", WeekOrder.Where(s.Weekdays.Contains).Select(DayShort)) + $" в {time}",
            _ => "выключено",
        };
    }

    public static string FormatWhen(DateTime at, DateTime now)
    {
        var time = at.ToString("HH:mm", Ru);
        if (at.Date == now.Date) return $"сегодня в {time}";
        if (at.Date == now.Date.AddDays(1)) return $"завтра в {time}";
        if (at.Date == now.Date.AddDays(-1)) return $"вчера в {time}";
        return at.ToString("d MMMM, HH:mm", Ru);
    }
}
