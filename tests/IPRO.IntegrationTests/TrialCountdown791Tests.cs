using System;
using System.IO;
using IPRO.Web.Infrastructure;
using Xunit;

namespace IPRO.IntegrationTests;

// 791 (the owner, 2026-12-21): "we should have a count down that says howmany days are left on th etrial". The end
// date was on Billing only. The days are the adviser's own days (their time zone), and every portal screen says them.
public class TrialCountdown791Tests
{
    private const string Toronto = "America/Toronto";

    [Fact]
    public void The_days_left_are_counted_in_the_advisers_own_days()
    {
        // Ends 31 December 23:00 in Toronto (04:00 UTC on 1 January). It is 22 December, 10:00 in Toronto.
        var ends = new DateTime(2027, 1, 1, 4, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 12, 22, 15, 0, 0, DateTimeKind.Utc);
        var notice = TrialCountdown.Describe(ends, Toronto, now)!;
        Assert.Equal(9, notice.DaysLeft);
        Assert.False(notice.Ended);
        Assert.False(notice.Soon);
        Assert.Equal("Your free trial ends in 9 days, on December 31.", notice.Sentence);
        Assert.Equal("Free trial: 9 days left", notice.Short);
    }

    [Fact]
    public void The_last_days_the_last_day_and_the_days_after_each_have_their_own_words()
    {
        var ends = new DateTime(2027, 1, 1, 4, 0, 0, DateTimeKind.Utc);

        var three = TrialCountdown.Describe(ends, Toronto, new DateTime(2026, 12, 28, 15, 0, 0, DateTimeKind.Utc))!;
        Assert.Equal(3, three.DaysLeft);
        Assert.True(three.Soon);

        var tomorrow = TrialCountdown.Describe(ends, Toronto, new DateTime(2026, 12, 30, 15, 0, 0, DateTimeKind.Utc))!;
        Assert.Equal("Your free trial ends tomorrow, December 31.", tomorrow.Sentence);
        Assert.Equal("Free trial: 1 day left", tomorrow.Short);

        var today = TrialCountdown.Describe(ends, Toronto, new DateTime(2026, 12, 31, 15, 0, 0, DateTimeKind.Utc))!;
        Assert.Equal(0, today.DaysLeft);
        Assert.False(today.Ended);
        Assert.Equal("Your free trial ends today.", today.Sentence);

        var after = TrialCountdown.Describe(ends, Toronto, new DateTime(2027, 1, 1, 15, 0, 0, DateTimeKind.Utc))!;
        Assert.True(after.Ended);
        Assert.Equal("Your free trial ended on December 31.", after.Sentence);
        Assert.Equal("Free trial ended", after.Short);
    }

    [Fact]
    public void No_trial_and_a_trial_long_over_say_nothing()
    {
        var now = new DateTime(2026, 12, 22, 15, 0, 0, DateTimeKind.Utc);
        Assert.Null(TrialCountdown.Describe(null, Toronto, now));
        Assert.Null(TrialCountdown.Describe(now.AddDays(-TrialCountdown.SilentAfterDays - 1), Toronto, now));
        Assert.NotNull(TrialCountdown.Describe(now.AddDays(-2), Toronto, now));
    }

    [Fact]
    public void Every_portal_screen_draws_it_and_a_subscriber_is_never_shown_it()
    {
        var src = Src();
        var layout = File.ReadAllText(Path.Combine(src, "IPRO.Web", "Views", "Shared", "_Layout.cshtml"));
        Assert.Contains("Component.InvokeAsync(\"TrialCountdown\")", layout);

        var helper = File.ReadAllText(Path.Combine(src, "IPRO.Web", "Infrastructure", "TrialCountdown.cs"));
        Assert.Contains("b.Status == BillingStatus.Active", helper);
        Assert.Contains("b.PaidThroughAt > nowUtc", helper);            // cancelled but paid through: not on a trial
        Assert.Contains("AsNoTracking()", helper);                        // it only reads (701, 6)

        var component = File.ReadAllText(Path.Combine(src, "IPRO.Web", "ViewComponents", "TrialCountdownViewComponent.cs"));
        Assert.Contains("OwnerOnlyAreas.IsTeamMember", component);        // billing is the owner's alone
        Assert.Contains("\"/portal/Billing\"", component);                // Billing says it itself

        var view = File.ReadAllText(Path.Combine(src, "IPRO.Web", "Views", "Shared", "Components", "TrialCountdown", "Default.cshtml"));
        Assert.Contains("href=\"/Billing\"", view);
        Assert.Contains("@Model.Sentence", view);

        var dashboard = File.ReadAllText(Path.Combine(src, "IPRO.Web", "Views", "Dashboard", "Index.cshtml"));
        Assert.Contains("@trial.Short", dashboard);
    }

    private static string Src()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, "src");
    }
}
