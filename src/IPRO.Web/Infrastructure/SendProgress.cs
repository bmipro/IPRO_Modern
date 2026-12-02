namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W05-03; the owner's decision of 2026-12-01, entry 11): "Send now" answers at once.
//
// The newsletter, e-letter and e-card pages used to mail the whole list while the browser waited. A large list could
// hang for minutes, and past about four minutes Azure cuts the page off with an error although the mailing carries
// on, which reads as a failure and invites a second press. Now the press only records the send as due now and the
// minutely dispatch job sends it (the same road a scheduled send has always taken: claimed first, resumed after a
// pause, held for a suspended account). The page says at once that the send has started and to how many; the result
// appears on the send's own page, which asks a small status address every few seconds while a send is under way
// (wwwroot/js/send-progress.js) and draws itself again when one finishes.
//
// The words are here, once, so the three pages say the same thing.
public static class SendProgress
{
    // What the status address calls a send that is still going, and one that has ended.
    public const string Waiting = "waiting";
    public const string Done = "done";

    // How many of the newest sends a status request looks at.
    public const int MostWatched = 20;

    // Shown in a send's row until the first status answer arrives.
    public const string UnderWay = "Being sent now. This line updates by itself.";

    // True for a send the dispatch job has taken or will take within the minute: one that is being sent, or one that
    // is waiting and already due. A send scheduled for later is not under way.
    public static bool IsUnderWay(string? status, DateTime scheduledAtUtc, DateTime nowUtc) =>
        string.Equals(status, "Sending", StringComparison.Ordinal)
        || (string.Equals(status, "Scheduled", StringComparison.Ordinal) && scheduledAtUtc <= nowUtc.AddMinutes(1));

    // A card or a letter with the same text to exactly the same clients, made again within this many minutes, is a
    // second press of the button and is refused (the newsletter's rule is NewsLetterService.RepeatMinutes).
    public const int RepeatMinutes = 10;

    public static string Repeat(string what) =>
        $"This {what} was already sent or scheduled for the same clients in the last {RepeatMinutes} minutes. Nothing new was sent.";

    // Said at once after "Send now". Nothing has been sent yet when this is read.
    public static string Started(string what, int count, string one, string many) =>
        $"The {what} is being sent to {count} {(count == 1 ? one : many)}. This page shows the result as it completes, usually within a minute or two.";

    // One send's line while it is under way: sent, failed and still to go, counted from its recipient rows.
    // paused: the mail service asked for a wait part-way; the rest go out by themselves on a later pass.
    public static string Line(int sent, int failed, int stillToGo, bool paused)
    {
        var total = sent + failed + stillToGo;
        if (total == 0 || (sent == 0 && failed == 0 && !paused))
            return "Waiting for its turn. Sending usually begins within a minute.";
        var line = $"{sent} of {total} sent so far";
        if (failed > 0) line += $", {failed} could not be sent";
        line += stillToGo > 0 ? $", {stillToGo} still to go." : ".";
        if (paused && stillToGo > 0) line += " Sending is paused for the mail service's limit and carries on by itself.";
        return line;
    }
}
