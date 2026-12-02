using System;
using AutopilotMonitor.Functions.Services.Maintenance;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// The cadence arithmetic of the maintenance timer (D-460): periods start on their anchors, a timer that fires a little
/// early still lands in the period it was meant for, and a task is due until it succeeded in the current period.
/// </summary>
public class MaintenanceCadenceTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(2, 6, 0, 2, 6)]
    [InlineData(2, 7, 54, 2, 6)]
    [InlineData(2, 7, 56, 2, 8)]   // early fire: inside the tolerance, the next tick's period
    [InlineData(2, 5, 56, 2, 6)]
    [InlineData(2, 5, 54, 2, 4)]   // outside it
    [InlineData(2, 0, 0, 2, 0)]
    public void Every_run_periods_are_the_timer_ticks(int day, int hour, int minute, int startDay, int startHour)
        => Assert.Equal(At(startDay, startHour), MaintenanceCadence.EveryRun.PeriodStart(At(day, hour, minute)));

    [Theory]
    [InlineData(2, 6, 0, 2, 6)]
    [InlineData(2, 5, 58, 2, 6)]
    [InlineData(2, 9, 54, 2, 6)]
    [InlineData(2, 9, 58, 2, 10)]
    [InlineData(2, 1, 0, 1, 22)]
    [InlineData(2, 23, 59, 2, 22)]
    public void Four_hour_periods_start_at_02_06_10_14_18_22(int day, int hour, int minute, int startDay, int startHour)
        => Assert.Equal(At(startDay, startHour), MaintenanceCadence.Every(4, 2).PeriodStart(At(day, hour, minute)));

    [Theory]
    [InlineData(2, 2, 0, 2)]
    [InlineData(2, 1, 57, 2)]
    [InlineData(2, 1, 0, 1)]
    [InlineData(2, 23, 59, 2)]
    public void Daily_periods_start_at_the_anchor_hour(int day, int hour, int minute, int startDay)
        => Assert.Equal(At(startDay, 2), MaintenanceCadence.Daily(2).PeriodStart(At(day, hour, minute)));

    [Fact]
    public void An_on_request_task_has_no_period_is_never_due_and_has_no_next_run()
    {
        Assert.Null(MaintenanceCadence.OnRequest.PeriodStart(At(2, 6)));
        Assert.False(MaintenanceCadence.OnRequest.IsDue(null, At(2, 6)));
        Assert.Null(MaintenanceCadence.OnRequest.NextDue(null, At(2, 6)));
        Assert.False(MaintenanceCadence.OnRequest.Scheduled);
    }

    [Fact]
    public void A_task_is_due_until_it_succeeded_in_the_current_period()
    {
        var daily = MaintenanceCadence.Daily(2);

        Assert.True(daily.IsDue(null, At(2, 2)));
        Assert.True(daily.IsDue(At(1, 2), At(2, 2)));
        Assert.False(daily.IsDue(At(2, 2), At(2, 2)));
        Assert.False(daily.IsDue(At(2, 2), At(2, 22)));
        Assert.True(daily.IsDue(At(2, 2), At(3, 2)));
    }

    [Fact]
    public void The_next_run_is_the_next_tick_while_due_and_the_next_period_once_settled()
    {
        var fourHourly = MaintenanceCadence.Every(4, 2);

        Assert.Equal(At(2, 8), fourHourly.NextDue(null, At(2, 7, 30)));
        Assert.Equal(At(2, 10), fourHourly.NextDue(At(2, 6), At(2, 7, 30)));
        Assert.Equal(At(3, 2), MaintenanceCadence.Daily(2).NextDue(At(2, 2), At(2, 3)));
    }

    [Fact]
    public void The_next_timer_tick_is_the_next_even_hour()
    {
        Assert.Equal(At(2, 8), MaintenanceCadence.NextTimerTick(At(2, 6, 1)));
        Assert.Equal(At(2, 8), MaintenanceCadence.NextTimerTick(At(2, 7, 59)));
        Assert.Equal(At(3, 0), MaintenanceCadence.NextTimerTick(At(2, 23)));
    }

    [Fact]
    public void Cadences_describe_themselves()
    {
        Assert.Equal("on request", MaintenanceCadence.OnRequest.ToString());
        Assert.Equal("every run", MaintenanceCadence.EveryRun.ToString());
        Assert.Equal("daily at 02:00 UTC", MaintenanceCadence.Daily(2).ToString());
        Assert.Equal("every 4 h from 02:00 UTC", MaintenanceCadence.Every(4, 2).ToString());
    }
}
