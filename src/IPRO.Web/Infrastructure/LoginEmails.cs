using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W01-10): one sign-in form takes an adviser's email and a team member's alike
// (AccountController.Login), so an address may belong to one login only. My Team > Add looked in both tables; sign-up
// and the Profile's new login email looked at advisers only, so an adviser could take a team member's address. Both
// rows then answered that name at sign-in: each one's sign-in counted as a wrong password for the other (a lock after
// five), and Forgot password for that address reached the adviser, not the team member. All three ask here now.
public static class LoginEmails
{
    // True when an adviser (other than `exceptAgentId`, the adviser changing their own address) or any team member
    // signs in with this address.
    public static async Task<bool> TakenAsync(IPRODbContext db, string? email, int exceptAgentId = 0)
    {
        var address = (email ?? string.Empty).Trim().ToLowerInvariant();
        if (address.Length == 0) return false;
        return await db.AgentUsers.AnyAsync(a => a.Email == address && a.Id != exceptAgentId)
            || await db.TeamMembers.AnyAsync(t => t.Email == address);
    }
}
