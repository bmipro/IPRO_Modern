namespace IPRO.Web.Models;

public class PollResultsBlockData
{
    public string Title { get; set; } = string.Empty;
    public int TotalResponded { get; set; }
    // 683 (batch 18 review, W03-10): the answers that count toward the ten-answer floor (the emailed clients' when
    // anyone was emailed) and whether the live site hides the block, so the adviser's preview note tells the truth.
    public int FloorCount { get; set; }
    public bool HiddenOnLiveSite { get; set; }
    public List<PollResultsQuestion> Questions { get; set; } = new();
}

public class PollResultsQuestion
{
    public string Text { get; set; } = string.Empty;
    public List<PollResultsOption> Options { get; set; } = new();
}

public class PollResultsOption
{
    public string Text { get; set; } = string.Empty;
    public int Count { get; set; }
    public int Percent { get; set; }
}
