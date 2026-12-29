using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 730 (decision 74, 2026-12-20): writes a new adviser's first pages from their answers, in the background. It never
// touches a page: what the AI proposes is held on the draft row (FirstPagesDraft) until the adviser uses it. Whatever
// goes wrong, the draft ends as Failed and the adviser keeps the pages they have; nothing is retried, so one account
// costs at most one call.
[Hangfire.AutomaticRetry(Attempts = 0)]
public class FirstPagesJob
{
    private readonly IPRODbContext _db;
    private readonly IAiSuggestionService _ai;
    private readonly ILogger<FirstPagesJob> _logger;

    public FirstPagesJob(IPRODbContext db, IAiSuggestionService ai, ILogger<FirstPagesJob> logger)
    {
        _db = db;
        _ai = ai;
        _logger = logger;
    }

    public async Task WriteAsync(int draftId)
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.Id == draftId);
        if (draft == null || draft.Status != FirstPagesStatus.Writing) return;
        try
        {
            draft.Status = await ProposeAsync(draft) ? FirstPagesStatus.Ready : FirstPagesStatus.Failed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The first pages for adviser {AgentId} could not be written; they keep the pages they have.", draft.AgentUserId);
            draft.Status = FirstPagesStatus.Failed;
        }
        draft.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    private async Task<bool> ProposeAsync(FirstPagesDraft draft)
    {
        var agentId = draft.AgentUserId;
        var agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId);
        if (agent == null) return false;
        // 811: the moment the pages are read. Wording saved on a page after this was not seen by the AI, so the review
        // warns before Use this replaces it (FirstPagesProposedPage.WrittenAt).
        var readAt = DateTime.UtcNow;
        var pages = await _db.WebsitePages.AsNoTracking().Include(p => p.Blocks)
            .Where(p => _db.AgentWebsites.Any(w => w.Id == p.AgentWebsiteId && w.AgentUserId == agentId))
            .ToListAsync();
        var blocks = FirstPagesWriter.BlocksOf(pages);
        if (blocks.Count == 0) return false;

        // The account's AI switch and its drafts a day are kept in one place; an account with AI off sends nothing.
        var now = DateTime.UtcNow;
        var allowance = await AiDraftAllowance.TryTakeAsync(_db, agentId, now);
        if (!allowance.Allowed) return false;

        var facts = new FirstPagesWriter.Facts(agent.CompanyName, agent.City, agent.Province, draft.Answers());
        var answer = await _ai.DraftFirstPagesAsync(FirstPagesWriter.SystemPrompt, FirstPagesWriter.UserMessage(facts, blocks));
        var proposal = FirstPagesWriter.Keep(answer.Reason, facts, blocks);
        if (proposal.Count == 0)
        {
            var failure = answer.Failure != AiFailure.None ? answer.Failure : AiFailure.MayBeBilled;
            await AiDraftAllowance.FailedAsync(_db, agentId, failure, answer.InputTokens, answer.OutputTokens, DateTime.UtcNow, allowance.Day);
            return false;
        }
        await AiDraftAllowance.FinishAsync(_db, agentId, answer.InputTokens, answer.OutputTokens, DateTime.UtcNow, allowance.Day);
        var read = pages.SelectMany(p => p.Blocks).GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var page in proposal)
        {
            page.WrittenAt = readAt;
            foreach (var block in page.Blocks)
            {
                if (read.TryGetValue(block.BlockId, out var was)) block.Was = FirstPagesProposedBlock.Wording(was.Heading, was.Subheading, was.Body);
            }
        }
        draft.Set(proposal);
        return true;
    }
}
