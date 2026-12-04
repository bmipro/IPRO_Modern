using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Identity;

namespace IPRO.Business.Services;

public class AgentService : IAgentService
{
    private readonly IUnitOfWork _uow;
    private readonly IPasswordHasher<AgentUser> _hasher;

    public AgentService(IUnitOfWork uow, IPasswordHasher<AgentUser> hasher)
    {
        _uow = uow;
        _hasher = hasher;
    }

    public Task<AgentUser?> GetByIdAsync(int id) =>
        _uow.AgentUsers.GetByIdAsync(id);

    public Task<AgentUser?> GetByUsernameAsync(string username) =>
        _uow.AgentUsers.FirstOrDefaultAsync(u => u.UserName == username);

    public Task<AgentUser?> GetByDomainAsync(string domain) =>
        _uow.AgentUsers.FirstOrDefaultAsync(u => u.DomainName == domain);

    public async Task<AgentUser?> FindForSignInAsync(string username)
    {
        username = username?.Trim() ?? "";
        if (username.Length == 0) return null;
        var normalizedEmail = username.ToLowerInvariant();
        // 583: the database's comparison also takes "jose" with an accent for "jose"; the sign-in lock counts a name
        // that is no account by its letters (SignInLockout.SameName), so an account is found the same way.
        var byName = await GetByUsernameAsync(username);
        var user = byName != null && SignInLockout.SameName(byName.UserName, username) ? byName : null;
        if (user == null)
        {
            var byEmail = await _uow.AgentUsers.FirstOrDefaultAsync(u => u.Email == normalizedEmail);
            user = byEmail != null && SignInLockout.SameName(byEmail.Email, username) ? byEmail : null;
        }
        return user == null || !user.IsActive ? null : user;
    }

    public bool PasswordMatches(AgentUser user, string password) =>
        !string.IsNullOrEmpty(password)
        // 683 (D02-06): SuccessRehashNeeded is a RIGHT password whose stored hash is older than today's settings;
        // asking for Success alone would lock everyone out the day those settings move. The hash is not renewed
        // here: the sign-in stamps are made from it, so a new one would end the account's other sign-ins.
        && _hasher.VerifyHashedPassword(user, user.PasswordHash, password) != PasswordVerificationResult.Failed;

    public async Task<AgentUser> RegisterAsync(AgentUser user, string plainPassword)
    {
        user.PasswordHash = _hasher.HashPassword(user, plainPassword);
        user.CreatedAt = DateTime.UtcNow;
        await _uow.AgentUsers.AddAsync(user);
        await _uow.SaveChangesAsync();
        return user;
    }

    // 593 (review): a row this context already holds (every read here tracks it) is saved by change tracking,
    // which writes only the columns that changed. Update() wrote EVERY column, so a request that read the
    // row before a password reset -- a profile save, a colour, a photo, a sign-in's last-login time -- put
    // the old password hash back after it, undoing the reset and the sign-out of other browsers it brings.
    // Only a row from outside this context (none today) is still attached whole.
    public async Task UpdateAsync(AgentUser user)
    {
        if (_uow.Context.Entry(user).State == Microsoft.EntityFrameworkCore.EntityState.Detached) _uow.AgentUsers.Update(user);
        await _uow.SaveChangesAsync();
    }

    public async Task ChangePasswordAsync(int id, string plainPassword)
    {
        var user = await _uow.AgentUsers.GetByIdAsync(id);
        if (user == null) return;

        user.PasswordHash = _hasher.HashPassword(user, plainPassword);
        user.MustChangePassword = false;
        user.PasswordChangedAt = DateTime.UtcNow;
        // 683 (audit 2026-11-26, W01-08): a reset link asked for before this change would still set a password over
        // the one just chosen, for up to an hour; a new password ends it, as a used link does.
        user.PasswordResetToken = null;
        user.PasswordResetTokenExpiresAt = null;
        await _uow.SaveChangesAsync();   // tracked: these columns only (593, UpdateAsync)
        // 583: a new password unlocks sign-in at once.
        await SignInLockout.ClearAsync(_uow.Context, new SignInAccount(SignInAccountKind.Adviser, id), DateTime.UtcNow);
    }

    public async Task<PasswordResetIssued?> InitiatePasswordResetAsync(string email)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        var user = await _uow.AgentUsers.FirstOrDefaultAsync(u => u.Email == normalizedEmail);
        if (user == null || !user.IsActive) return null;

        // 683 (audit 2026-11-26, W01-02): the limit on this page was per visitor only, and every request
        // replaced the link. A stranger who knows an adviser's address (it is on their website) could send
        // that inbox an email a minute, each one killing the link in the one before, so the adviser could
        // never finish a reset (their only way out of a sign-in lock), and use up the platform's hourly
        // email allowance for everyone. Now an account gets one of these emails a minute and five an hour
        // (null here: the page answers as it does for an address it does not know).
        var now = DateTime.UtcNow;
        if (!await AdviserSendAllowances.TryTakeAsync(_uow.Context, user.Id, AdviserSendAllowances.PasswordReset,
                PasswordResetAtMostEvery, PasswordResetsAnHour, TimeSpan.FromHours(1), now))
            return null;

        // 683 (audit 2026-11-26, D03-04): the row held the token as it is emailed, so whoever could read
        // the database could reset any adviser's password. It now holds the SHA-256 only
        // (AccountLinkTokens) and the token goes back to the caller for the email, nowhere else. A stored
        // hash cannot be emailed again, so each email that is allowed out carries a NEW link and the one
        // before it stops working (W01-02 kept the same link); the limit above still holds that to one a
        // minute and five an hour, and a request it refuses changes nothing, so the newest email in the
        // inbox always opens a working page.
        var token = AccountLinkTokens.New();
        user.PasswordResetToken = AccountLinkTokens.Hash(token);
        user.PasswordResetTokenExpiresAt = now.AddHours(1);
        await _uow.SaveChangesAsync();   // tracked: the token's two columns only (593, UpdateAsync)
        return new PasswordResetIssued(user, token);
    }

    public static readonly TimeSpan PasswordResetAtMostEvery = TimeSpan.FromMinutes(1);
    public const int PasswordResetsAnHour = 5;

    public async Task<AgentUser?> GetByValidPasswordResetTokenAsync(string token)
    {
        // 683 (audit 2026-11-26, D03-04): the row holds the token's SHA-256, so the token from the link is
        // hashed and the hashes compared; no token (or nothing that could be one) matches no row.
        if (AccountLinkTokens.ForLookup(token) is not { } forms) return null;
        var hash = forms.Hash;
        var earlier = forms.Earlier;
        var user = await _uow.AgentUsers.FirstOrDefaultAsync(u => u.PasswordResetToken == hash || u.PasswordResetToken == earlier);
        if (user == null || user.PasswordResetTokenExpiresAt == null || user.PasswordResetTokenExpiresAt <= DateTime.UtcNow)
        {
            return null;
        }
        return user;
    }

    public async Task<bool> ResetPasswordByTokenAsync(string token, string newPassword)
    {
        var user = await GetByValidPasswordResetTokenAsync(token);
        if (user == null) return false;

        user.PasswordHash = _hasher.HashPassword(user, newPassword);
        user.MustChangePassword = false;
        user.PasswordChangedAt = DateTime.UtcNow;
        user.PasswordResetToken = null;
        user.PasswordResetTokenExpiresAt = null;
        await _uow.SaveChangesAsync();   // tracked: these columns only (593, UpdateAsync)
        // 583: the forgot-password reset is the honest person's way out of a sign-in lock.
        await SignInLockout.ClearAsync(_uow.Context, new SignInAccount(SignInAccountKind.Adviser, user.Id), DateTime.UtcNow);
        return true;
    }

    public async Task DeactivateAsync(int id)
    {
        var user = await _uow.AgentUsers.GetByIdAsync(id);
        if (user != null)
        {
            user.IsActive = false;
            await _uow.SaveChangesAsync();   // tracked: this column only (593, UpdateAsync)
        }
    }

    public Task<bool> UsernameExistsAsync(string username) =>
        _uow.AgentUsers.ExistsAsync(u => u.UserName == username);

    public Task<bool> EmailExistsAsync(string email)
    {
        email = email.Trim().ToLowerInvariant();
        return _uow.AgentUsers.ExistsAsync(u => u.Email == email);
    }

    public Task<bool> DomainExistsAsync(string domain) =>
        _uow.AgentUsers.ExistsAsync(u => u.DomainName == domain);

    public async Task UpdateLastLoginAsync(int id)
    {
        var user = await _uow.AgentUsers.GetByIdAsync(id);
        if (user != null)
        {
            user.LastLoginAt = DateTime.UtcNow;
            await _uow.SaveChangesAsync();   // tracked: this column only (593, UpdateAsync)
        }
    }

    public Task<IEnumerable<AgentUser>> GetAllAsync() => _uow.AgentUsers.GetAllAsync();

    public Task<IEnumerable<AgentUser>> GetActiveAsync() =>
        _uow.AgentUsers.FindAsync(u => u.IsActive);
}
