using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// Phase 1 of the launch runway (2026-08-27): H8 — the SendGrid webhook swallowed unsubscribes and
// spam complaints, the one event class with legal weight (its tests went with the webhook in batch 32, X06-13); M8 — ADMIN-7's revalidation shipped in
// Admin only, so deactivating an AGENT left their 8-hour sliding session alive, including through
// an erasure. Every defect test here was observed RED against the pre-fix code.
public class ConsentAndSessionTests
{
    // ---- M8: an agent's session dies with their account ---------------------------------------

    [Fact]
    public async Task M8_a_deactivated_agents_live_session_is_rejected()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, active: false);

        var verdict = await IPRO.Web.Infrastructure.AgentCookieRevalidator.EvaluateAsync(db, agentId.ToString(), null);

        // Pre-fix IPRO.Web had no ValidatePrincipal at all: the 8-hour sliding cookie kept full
        // portal access until it expired, no matter what the database said.
        Assert.Equal(IPRO.Web.Infrastructure.AgentCookieRevalidator.Verdict.Reject, verdict);
    }

    [Fact]
    public async Task M8_a_deleted_agents_live_session_is_rejected()
    {
        // The erasure case the register calls out by name: rows shredded, cookie still walking
        // around the portal.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var verdict = await IPRO.Web.Infrastructure.AgentCookieRevalidator.EvaluateAsync(db, "999999999", null);
        Assert.Equal(IPRO.Web.Infrastructure.AgentCookieRevalidator.Verdict.Reject, verdict);
    }

    [Fact]
    public async Task M8_an_active_agent_keeps_working()
    {
        // The revalidator runs on EVERY authenticated request. If it were wrong in this direction
        // it would sign the whole customer base out.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, active: true);

        var verdict = await IPRO.Web.Infrastructure.AgentCookieRevalidator.EvaluateAsync(db, agentId.ToString(), null);
        Assert.Equal(IPRO.Web.Infrastructure.AgentCookieRevalidator.Verdict.Ok, verdict);
    }

    [Fact]
    public async Task M8_a_deactivated_team_member_loses_access_even_though_the_agent_is_fine()
    {
        // A team member signs in as themselves and acts AS the agent: NameIdentifier is the
        // AGENT's id, with a TeamMemberId marker claim. Checking only the agent would leave a
        // revoked assistant with a live session on a perfectly healthy account.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, active: true);
        var member = new TeamMember
        {
            AgentUserId = agentId,
            FullName = "Revoked Assistant",
            Email = $"tm-{Guid.NewGuid():N}"[..12] + "@example.test",
            IsActive = false
        };
        db.Add(member);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var verdict = await IPRO.Web.Infrastructure.AgentCookieRevalidator.EvaluateAsync(
            db, agentId.ToString(), member.Id.ToString());
        Assert.Equal(IPRO.Web.Infrastructure.AgentCookieRevalidator.Verdict.Reject, verdict);
    }

    [Fact]
    public async Task M8_an_active_team_member_keeps_working()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, active: true);
        var member = new TeamMember
        {
            AgentUserId = agentId,
            FullName = "Working Assistant",
            Email = $"tm-{Guid.NewGuid():N}"[..12] + "@example.test",
            IsActive = true
        };
        db.Add(member);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var verdict = await IPRO.Web.Infrastructure.AgentCookieRevalidator.EvaluateAsync(
            db, agentId.ToString(), member.Id.ToString());
        Assert.Equal(IPRO.Web.Infrastructure.AgentCookieRevalidator.Verdict.Ok, verdict);
    }

    [Fact]
    public async Task M8_a_team_member_of_a_deactivated_agent_is_rejected()
    {
        // Deactivating the agent must take their whole team with them.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, active: false);
        var member = new TeamMember
        {
            AgentUserId = agentId,
            FullName = "Orphan Assistant",
            Email = $"tm-{Guid.NewGuid():N}"[..12] + "@example.test",
            IsActive = true
        };
        db.Add(member);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var verdict = await IPRO.Web.Infrastructure.AgentCookieRevalidator.EvaluateAsync(
            db, agentId.ToString(), member.Id.ToString());
        Assert.Equal(IPRO.Web.Infrastructure.AgentCookieRevalidator.Verdict.Reject, verdict);
    }

    [Fact]
    public async Task M8_a_team_member_belonging_to_another_agent_is_rejected()
    {
        // Defensive: the marker claim must not be usable to ride someone else's session.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, active: true);
        var otherAgentId = await SeedAgentAsync(db, active: true);
        var member = new TeamMember
        {
            AgentUserId = otherAgentId,
            FullName = "Wrong Owner",
            Email = $"tm-{Guid.NewGuid():N}"[..12] + "@example.test",
            IsActive = true
        };
        db.Add(member);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var verdict = await IPRO.Web.Infrastructure.AgentCookieRevalidator.EvaluateAsync(
            db, agentId.ToString(), member.Id.ToString());
        Assert.Equal(IPRO.Web.Infrastructure.AgentCookieRevalidator.Verdict.Reject, verdict);
    }

    [Fact]
    public void M8_the_agent_cookie_is_actually_wired_to_the_revalidator()
    {
        // The C1 lesson again: EvaluateAsync could be perfect and every test above green while
        // production never calls it. This walks Program.cs and fails if the agent cookie stops
        // pointing at the revalidator, or the revalidator stops being registered for injection.
        var dir = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir != null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir.FullName, "src"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var program = System.IO.File.ReadAllText(
            System.IO.Path.Combine(dir!.FullName, "src", "IPRO.Web", "Program.cs"));

        Assert.Contains("o.EventsType = typeof(IPRO.Web.Infrastructure.AgentCookieRevalidator);", program);
        Assert.Contains("AddScoped<IPRO.Web.Infrastructure.AgentCookieRevalidator>();", program);
    }

    // ------------------------------------------------------------------------------ plumbing --

    private static async Task<int> SeedAgentAsync(IPRODbContext db, bool active)
    {
        var rule = new BillingRule { PackageName = $"CS-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"cs-{Guid.NewGuid():N}"[..20],
            Email = $"cs-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Consent", LastName = "Session",
            DomainName = $"cs-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario",
            IsActive = active,
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agent.Id;
    }
}
