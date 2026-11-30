using DaVinciSync.Core;
using Xunit;

namespace DaVinciSync.Core.Tests;

/// <summary>Расписание: срабатывания, пропуски, слияние нескольких пропусков.</summary>
public sealed class SchedulerTests
{
    // 2026-11-30 — понедельник
    static readonly DateTime Mon = new(2026, 11, 30);

    static Schedule Daily(string time) => new() { Kind = ScheduleKind.Daily, Time = time };

    [Theory]
    [InlineData("22:00", 22, 0)]
    [InlineData("9:05", 9, 5)]
    [InlineData("07.30", 7, 30)]
    public void ParsesTime(string text, int h, int m)
    {
        Assert.True(Scheduler.TryParseTime(text, out var t));
        Assert.Equal(new TimeSpan(h, m, 0), t);
    }

    [Theory]
    [InlineData("")]
    [InlineData("24:00")]
    [InlineData("12:60")]
    [InlineData("12:5")]
    [InlineData("полдень")]
    public void RejectsBadTime(string text) => Assert.False(Scheduler.TryParseTime(text, out _));

    [Fact]
    public void ValidatesSchedule()
    {
        Assert.Null(Scheduler.Validate(new Schedule()));
        Assert.NotNull(Scheduler.Validate(new Schedule { Kind = ScheduleKind.EveryNHours, EveryHours = 0 }));
        Assert.NotNull(Scheduler.Validate(Daily("25:00")));
        Assert.NotNull(Scheduler.Validate(new Schedule { Kind = ScheduleKind.Weekdays, Time = "10:00" }));
        Assert.Null(Scheduler.Validate(Daily("22:00")));
    }

    [Fact]
    public void OffNeverFires() =>
        Assert.Null(Scheduler.LatestDue(new Schedule(), Mon, Mon.AddDays(10)));

    [Fact]
    public void DailyFiresOncePassed()
    {
        var s = Daily("22:00");
        Assert.Null(Scheduler.LatestDue(s, Mon.AddHours(21), Mon.AddHours(21.9)));
        Assert.Equal(Mon.AddHours(22), Scheduler.LatestDue(s, Mon.AddHours(21), Mon.AddHours(22).AddSeconds(30)));
        // после отметки о выполнении повторно не срабатывает
        Assert.Null(Scheduler.LatestDue(s, Mon.AddHours(22).AddSeconds(30), Mon.AddHours(23)));
    }

    [Fact]
    public void SeveralMissedGiveOneLatest()
    {
        // программа была закрыта трое суток — одно срабатывание, последнее
        var due = Scheduler.LatestDue(Daily("22:00"), Mon.AddHours(12), Mon.AddDays(3).AddHours(9));
        Assert.Equal(Mon.AddDays(2).AddHours(22), due);
        Assert.True(Scheduler.IsLate(due!.Value, Mon.AddDays(3).AddHours(9)));
    }

    [Fact]
    public void WeekdaysSkipOtherDays()
    {
        var s = new Schedule { Kind = ScheduleKind.Weekdays, Time = "09:00", Weekdays = { DayOfWeek.Wednesday, DayOfWeek.Friday } };
        // понедельник и вторник — нет срабатываний
        Assert.Null(Scheduler.LatestDue(s, Mon, Mon.AddDays(1).AddHours(23)));
        Assert.Equal(Mon.AddDays(2).AddHours(9), Scheduler.LatestDue(s, Mon, Mon.AddDays(2).AddHours(10)));
        Assert.Equal(Mon.AddDays(2).AddHours(9), Scheduler.Next(s, Mon, Mon.AddHours(8)));
        Assert.Equal(Mon.AddDays(4).AddHours(9), Scheduler.Next(s, Mon, Mon.AddDays(2).AddHours(9)));
    }

    [Fact]
    public void EveryNHoursCountsFromMark()
    {
        var s = new Schedule { Kind = ScheduleKind.EveryNHours, EveryHours = 3 };
        var mark = Mon.AddHours(10);
        Assert.Null(Scheduler.LatestDue(s, mark, mark.AddHours(2.9)));
        Assert.Equal(mark.AddHours(3), Scheduler.LatestDue(s, mark, mark.AddHours(3)));
        Assert.Equal(mark.AddHours(9), Scheduler.LatestDue(s, mark, mark.AddHours(10)));
        Assert.Equal(mark.AddHours(12), Scheduler.Next(s, mark, mark.AddHours(10)));
    }

    [Fact]
    public void OnTimeVsLate()
    {
        var due = Mon.AddHours(22);
        Assert.False(Scheduler.IsLate(due, due.AddMinutes(1)));
        Assert.True(Scheduler.IsLate(due, due.AddMinutes(30)));
    }

    [Fact]
    public void Describes()
    {
        Assert.Equal("ежедневно в 22:00", Scheduler.Describe(Daily("22:00")));
        Assert.Equal("каждые 3 ч", Scheduler.Describe(new Schedule { Kind = ScheduleKind.EveryNHours, EveryHours = 3 }));
        Assert.Equal("Пн, Пт в 09:30", Scheduler.Describe(new Schedule
            { Kind = ScheduleKind.Weekdays, Time = "9:30", Weekdays = { DayOfWeek.Friday, DayOfWeek.Monday } }));
    }

    [Fact]
    public void MarksPersist()
    {
        var path = Path.Combine(Path.GetTempPath(), "dvs-sched-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var db = new Database(path))
            {
                Assert.Null(db.ScheduleMark("p1"));
                db.SetScheduleMark("p1", 123.5);
                db.SetScheduleMark("p1", 456.25);
            }
            using (var db = new Database(path))
                Assert.Equal(456.25, db.ScheduleMark("p1"));
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }
}
