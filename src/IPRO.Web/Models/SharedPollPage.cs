namespace IPRO.Web.Models;

// 685 part B: what the page behind a poll's share link shows (PollVoteController.Open).
public class SharedPollPage
{
    // "invalid" (no such link, or it was turned off), "form" (the questions) or "voted" (thanks, and the results when they may show).
    public string State { get; set; } = "invalid";
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Intro { get; set; } = string.Empty;
    public string Business { get; set; } = string.Empty;
    public List<PollVoteQuestion> Questions { get; set; } = new();
    public string Message { get; set; } = string.Empty;
    public bool MessageIsError { get; set; }
    public PollResultsBlockData? Results { get; set; }
    public string? AgentSiteUrl { get; set; }
}

public class SharedPollVote
{
    public List<PollAnswerInput>? Answers { get; set; }
}
