using System;
using System.Collections.Generic;
using System.Linq;
using IPRO.DataAccess;
using IPRO.Entities;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 658 (decision 71): online self-booking, for website visitors and clients.
public class SelfBooking658Tests
{
    private const string Eastern = AgentLocalTime.DefaultTimeZone;
    // Monday 2027-02-08, 7 a.m. in Toronto.
    private static readonly DateTime Now = new(2027, 2, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Monday = new(2027, 2, 8);
    private static readonly DateTime Wednesday = new(2027, 2, 10);

    private static BookingSettings Settings(string hours = "3=09:00-12:00") => new() { WeeklyHours = hours, GapMinutes = 0 };

    private static List<string> Free(BookingSettings settings, int minutes, DateTime day, BusyTime[]? busy = null, DateTime[]? meetings = null, DateTime? now = null, string zone = Eastern) =>
        BookingTimes.Free(settings, minutes, day, day, busy ?? Array.Empty<BusyTime>(), meetings ?? Array.Empty<DateTime>(), zone, now ?? Now)
            .Select(t => t.ToString("HH:mm")).ToList();

    private static DateTime At(DateTime day, int hour, int minute = 0) => day.AddHours(hour).AddMinutes(minute);

    [Fact]
    public void Hours_are_read_joined_and_written_back_and_what_cannot_be_read_offers_nothing()
    {
        Assert.Equal("1=09:00-12:00;3=08:00-24:00", BookingHours.Format(BookingHours.Parse("3=10:00-24:00,08:00-10:00; 1=09:00-11:00,10:30-12:00")));
        Assert.Equal(BookingSettings.DefaultHours, BookingHours.Format(BookingHours.Parse(BookingSettings.DefaultHours)));
        foreach (var bad in new[] { null, "", "nonsense", "7=09:00-10:00", "3=12:00-09:00", "3=9-10", "3=25:00-26:00", "=09:00-10:00" })
            Assert.Empty(BookingHours.Parse(bad));
    }

    [Fact]
    public void A_time_is_offered_only_when_the_whole_meeting_fits_the_open_hours()
    {
        Assert.Equal(new[] { "09:00", "09:30", "10:00", "10:30", "11:00" }, Free(Settings(), 60, Wednesday));
        Assert.Equal(new[] { "09:00", "09:30", "10:00", "10:30" }, Free(Settings(), 90, Wednesday));
        Assert.Equal(12, Free(Settings(), 15, Wednesday).Count);
        Assert.Empty(Free(Settings(), 60, Wednesday.AddDays(1)));   // a closed day
        Assert.Empty(Free(Settings("3=09:00-09:30"), 60, Wednesday));
        var off = Settings();
        off.DaysOff = "2027-02-10\n";
        Assert.Empty(Free(off, 60, Wednesday));
    }

    [Fact]
    public void Nothing_that_touches_a_taken_time_is_offered_and_the_gap_counts_on_both_sides()
    {
        var taken = new[] { new BusyTime(At(Wednesday, 10), At(Wednesday, 10, 30)) };
        Assert.Equal(new[] { "09:00", "09:30", "10:30", "11:00", "11:30" }, Free(Settings(), 30, Wednesday, taken));
        var gap = Settings();
        gap.GapMinutes = 15;
        Assert.Equal(new[] { "09:00", "11:00", "11:30" }, Free(gap, 30, Wednesday, taken));
        // An event that began the day before, or lasts all day.
        Assert.Empty(Free(Settings(), 30, Wednesday, new[] { new BusyTime(Wednesday.AddDays(-1), Wednesday.AddDays(1)) }));
        // No offered meeting ever overlaps a taken time, whatever its length.
        foreach (var minutes in MeetingType.Lengths)
            foreach (var start in BookingTimes.Free(gap, minutes, Wednesday, Wednesday, taken, Array.Empty<DateTime>(), Eastern, Now))
                Assert.False(start < taken[0].End && taken[0].Start < start.AddMinutes(minutes));
    }

    [Fact]
    public void Notice_days_ahead_and_the_most_in_a_day_are_kept()
    {
        var settings = Settings("1=09:00-12:00;2=06:00-12:00;3=09:00-12:00");
        Assert.Empty(Free(settings, 60, Monday));                                                 // less than 24 hours away
        Assert.Equal("07:00", Free(settings, 60, Monday.AddDays(1))[0]);                          // exactly 24 hours away
        settings.DaysAhead = 1;
        Assert.Empty(Free(settings, 60, Wednesday));
        settings.DaysAhead = 60;
        settings.MaxPerDay = 2;
        Assert.NotEmpty(Free(settings, 60, Wednesday, meetings: new[] { At(Wednesday, 15) }));
        Assert.Empty(Free(settings, 60, Wednesday, meetings: new[] { At(Wednesday, 15), At(Wednesday, 16) }));
        settings.NoticeHours = 0;
        Assert.Empty(Free(settings, 60, Monday.AddDays(-7)));                                     // never in the past
    }

    [Fact]
    public void The_hours_the_clocks_skip_or_repeat_are_not_offered()
    {
        var night = Settings("0=00:00-05:00");
        // 2027-03-14: 2:00 a.m. becomes 3:00 in Toronto. 2027-11-07: 1:00 to 2:00 a.m. happens twice.
        var spring = Free(night, 30, new DateTime(2027, 3, 14), now: new DateTime(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc));
        Assert.DoesNotContain(spring, t => t.StartsWith("02"));
        Assert.Contains("03:30", spring);
        Assert.DoesNotContain("00:00", spring);   // midnight means "no time" in iPro
        var autumn = Free(night, 30, new DateTime(2027, 11, 7), now: new DateTime(2027, 11, 1, 12, 0, 0, DateTimeKind.Utc));
        Assert.DoesNotContain(autumn, t => t.StartsWith("01"));
        Assert.Contains("02:30", autumn);
        // Saskatchewan changes nothing.
        Assert.Contains("02:00", Free(night, 30, new DateTime(2027, 3, 14), now: new DateTime(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc), zone: AgentLocalTime.SaskatchewanTimeZone));
    }
}
