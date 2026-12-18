using System.Diagnostics;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using Xunit;

namespace IPRO.IntegrationTests;

// The booking batch of 2026-12-18: days off as a stretch (778), the calendars' colour keys and the hour in a meeting's
// box (772), and the refusal time of a sign-in that once came back early (771).
public class BookingBatch778Tests
{
    [Fact]
    public void A_line_of_days_off_is_one_date_or_a_stretch_from_a_first_to_a_last_day()
    {
        Assert.Equal(new[] { "2026-12-25" }, BookingController.DaysOffOn("2026-12-25"));
        Assert.Equal(new[] { "2026-12-30", "2026-12-31", "2027-01-01", "2027-01-02" }, BookingController.DaysOffOn("2026-12-30 to 2027-01-02"));
        Assert.Equal(new[] { "2026-12-25" }, BookingController.DaysOffOn("2026-12-25 to 2026-12-25"));
        Assert.Equal(new[] { "2026-12-24", "2026-12-25" }, BookingController.DaysOffOn("2026-12-24  to  2026-12-25"));

        Assert.Null(BookingController.DaysOffOn("Christmas"));
        Assert.Null(BookingController.DaysOffOn("2026-12-25 to"));
        Assert.Null(BookingController.DaysOffOn("2026-12-25 to New Year"));
        Assert.Null(BookingController.DaysOffOn("2027-01-02 to 2026-12-24"));                  // the wrong way round
        Assert.Null(BookingController.DaysOffOn("2026-12-24 to 2026-12-26 to 2026-12-28"));
        Assert.Null(BookingController.DaysOffOn("2026-01-01 to 2029-01-01"));                  // longer than the list may be
        Assert.Equal(BookingSettings.MaxDaysOff, BookingController.DaysOffOn("2026-01-01 to " + new System.DateTime(2026, 1, 1).AddDays(BookingSettings.MaxDaysOff - 1).ToString("yyyy-MM-dd"))!.Count);

        // what is saved is still one date a line, which is all the free-time search reads
        var saved = string.Join("\n", BookingController.DaysOffOn("2026-12-24 to 2026-12-26")!);
        Assert.Equal(3, BookingTimes.ParseDaysOff(saved).Count);
        Assert.Contains(new System.DateTime(2026, 12, 25), BookingTimes.ParseDaysOff(saved));

        var screen = Lock583.Read(@"src\IPRO.Web\Views\Booking\Index.cshtml");
        Assert.Contains("For a stretch, write the first and last day on one line: 2026-12-24 to 2027-01-02.", screen);
        Assert.Contains("if (DaysOffOn(line) is { } days) daysOff.AddRange(days);", Lock583.Read(@"src\IPRO.Web\Controllers\BookingController.cs"));
    }

    // 772: bg-danger, bg-warning, bg-primary and bg-success are repainted by the portal's colour scheme, so all four dots of
    // the key were one colour. The dots have their own classes and colours now, on both calendars.
    [Fact]
    public void The_calendars_colour_keys_have_their_own_colours_and_a_meetings_box_shows_its_hour()
    {
        var calendar = Lock583.Read(@"src\IPRO.Web\Views\Clients\Calendar.cshtml");
        Assert.DoesNotContain("legend-dot bg-", calendar);
        foreach (var rule in new[]
                 {
                     ".legend-dot.is-overdue { background: #dc3545; }", ".legend-dot.is-due-today { background: #f59e0b; }",
                     ".legend-dot.is-upcoming { background: #2563eb; }", ".legend-dot.is-completed { background: #198754; }"
                 })
            Assert.Contains(rule, calendar);
        Assert.Contains("@if (!IPRO.Utility.GoogleCalendarService.IsDateOnly(item.DueAt)) { <span class=\"calendar-time\">@item.DueAt.ToString(\"h:mm tt\")</span> }", calendar);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(calendar, "overflow-wrap: anywhere;").Count);

        var marketing = Lock583.Read(@"src\IPRO.Web\Views\MarketingCalendar\Index.cshtml");
        Assert.DoesNotContain("legend-dot bg-", marketing);
        foreach (var rule in new[] { ".legend-dot.is-newsletter { background: #0dcaf0; }", ".legend-dot.is-social { background: #2563eb; }", ".legend-dot.is-campaign { background: #f59e0b; }" })
            Assert.Contains(rule, marketing);
    }

    // 771: the wait is measured on the precise clock, and one Task.Delay can end a few milliseconds early on it.
    [Fact]
    public async Task A_refused_sign_in_never_answers_before_its_full_time()
    {
        for (var i = 0; i < 4; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await SignInLockout.PadAsync(started);
            Assert.True(Stopwatch.GetElapsedTime(started) >= SignInLockout.PadFailure);
        }

        var late = Stopwatch.GetTimestamp() - (long)(Stopwatch.Frequency * 2.0);   // already past the time: no wait at all
        var watch = Stopwatch.StartNew();
        await SignInLockout.PadAsync(late);
        Assert.True(watch.Elapsed < System.TimeSpan.FromMilliseconds(200));
    }
}
