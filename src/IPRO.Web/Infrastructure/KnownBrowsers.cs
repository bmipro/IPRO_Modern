using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPRO.DataAccess;
using Microsoft.AspNetCore.DataProtection;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, D02-04; the owner 2026-12-01): "this browser has signed in to this account before".
//
// Five wrong passwords lock a sign-in for 15 minutes, whoever typed them (583), so anyone who knew an adviser's
// sign-in name could keep them out without end. A sign-in that works now leaves a mark in the browser, one cookie
// per account, and while the account is locked a browser carrying a good mark for it may still try the password,
// under five tries of its own (SignInLockout counts them against the mark, never against the account). Every other
// browser is locked out as before, and two-step sign-in still comes after the password where it is on.
//
// The mark:
//   - is sealed and signed with the app's own keys (Data Protection, its own purpose), so nobody can make or alter
//     one; HttpOnly, Secure, SameSite=Lax;
//   - holds no secret: which account, a random id (the name its five tries are counted under), a fingerprint of the
//     password hash (as the session and the two-step device cookie already hold), and when it ends;
//   - is for ONE account and one browser; an adviser and their assistant on one computer each have their own;
//   - ends after RememberFor (90 days) and is renewed at each sign-in that works: the end date moves on, the id
//     stays. One browser has ONE id, and so one count of tries during a lock, however often it signs in; a new id is
//     made only for a browser that carries no good mark (its first sign-in, or after a password change). Were each
//     sign-in to make a new id, someone copying the browser's cookies on several days would hold several good marks,
//     each with five tries of its own;
//   - dies with the password: a mark made under an earlier password is no mark (someone who knew the old password
//     and signed in with it is a stranger again once it is changed).
// What it does not do: help on a new device, in a private window, or after the browser's data was cleared.
//
// Static, and its services taken from the request, so the sign-in controllers keep their constructors; a request
// with no services (a controller under test) simply has no mark and sets none.
public static class KnownBrowsers
{
    public const string CookiePrefix = "IPRO.Known.";
    public const string Purpose = "IPRO.Web.SignIn.KnownBrowser.v1";
    public static readonly TimeSpan RememberFor = TimeSpan.FromDays(90);

    // K: the kind of account; I: its id; M: the mark's own random id; P: the password fingerprint; E: the end (ticks, UTC).
    private sealed record Mark(string K, int I, string M, string P, long E);

    // One cookie per account, so an adviser and their assistant on one computer do not overwrite each other's. The
    // name is the first 12 hex characters of a SHA-256 of "<kind>:<id>". That is NOT a secret: account ids are small
    // numbers, so someone who can read the browser's cookies can work the name back to a kind and an id by trying
    // them. It gives away an account's number and nothing else (no name, no email, no way in): the mark itself is
    // sealed, and it is only ever of use together with the password.
    public static string CookieName(SignInAccount account) =>
        CookiePrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{account.Kind}:{account.Id}")))[..12].ToLowerInvariant();

    // After a sign-in that worked: this browser is known for the account, for RememberFor from now.
    //
    // 683 (D02-04, the review of batch 12): a browser that already carries a good mark for this account under this
    // password KEEPS its id; only the end date is renewed. A new id at every sign-in left every earlier mark good
    // until its own 90 days ended, each counted apart, so copies of one browser's cookies taken on several days were
    // several allowances of five tries. A new id is made only when there is no good mark to renew.
    public static void Remember(HttpContext? http, SignInAccount account, string? passwordHash)
    {
        try
        {
            var protector = Protector(http);
            if (http == null || protector == null) return;
            var expires = DateTime.UtcNow + RememberFor;
            var id = MarkId(http, account, passwordHash) ?? Guid.NewGuid().ToString("N");
            var mark = new Mark(account.Kind.ToString(), account.Id, id, TwoStepGate.Fingerprint(passwordHash), expires.Ticks);
            http.Response.Cookies.Append(CookieName(account), protector.Protect(JsonSerializer.Serialize(mark)), new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                IsEssential = true,
                Path = "/",
                Expires = new DateTimeOffset(expires, TimeSpan.Zero)
            });
        }
        catch (Exception ex)
        {
            // The sign-in has already worked; a mark that could not be set must not undo it.
            Logger(http)?.LogWarning(ex, "The known-browser mark for {Kind} {Id} could not be set", account.Kind, account.Id);
        }
    }

    // The id of this browser's mark for the account, or null when it has none that is good: none sent, not ours,
    // for another account, past its end, or made under an earlier password.
    public static string? MarkId(HttpContext? http, SignInAccount account, string? passwordHash)
    {
        try
        {
            var raw = http?.Request.Cookies[CookieName(account)];
            if (string.IsNullOrEmpty(raw)) return null;
            var protector = Protector(http);
            if (protector == null) return null;
            var mark = JsonSerializer.Deserialize<Mark>(protector.Unprotect(raw));
            if (mark == null
                || !string.Equals(mark.K, account.Kind.ToString(), StringComparison.Ordinal) || mark.I != account.Id
                || string.IsNullOrEmpty(mark.M) || mark.M.Length != 32 || !mark.M.All(char.IsAsciiLetterOrDigit)
                || new DateTime(mark.E, DateTimeKind.Utc) <= DateTime.UtcNow)
                return null;
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(mark.P ?? string.Empty), Encoding.ASCII.GetBytes(TwoStepGate.Fingerprint(passwordHash)))
                ? mark.M
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or ArgumentException)
        {
            return null;   // not a mark of ours (or the keys that sealed it are gone): an unknown browser
        }
    }

    // What SignInLockout's check takes: for each of the accounts a typed name found, this browser's mark, if it has
    // one. Null when it has none at all (the usual case, and every stranger's).
    public static IReadOnlyDictionary<SignInAccount, string>? Marks(HttpContext? http, IEnumerable<(SignInAccount Account, string? PasswordHash)> accounts)
    {
        Dictionary<SignInAccount, string>? marks = null;
        foreach (var (account, passwordHash) in accounts)
        {
            var id = MarkId(http, account, passwordHash);
            if (id != null) (marks ??= new Dictionary<SignInAccount, string>())[account] = id;
        }
        return marks;
    }

    public static IReadOnlyDictionary<SignInAccount, string>? Marks(HttpContext? http, SignInAccount account, string? passwordHash) =>
        Marks(http, new[] { (account, passwordHash) });

    private static IDataProtector? Protector(HttpContext? http) =>
        (http?.RequestServices?.GetService(typeof(IDataProtectionProvider)) as IDataProtectionProvider)?.CreateProtector(Purpose);

    private static ILogger? Logger(HttpContext? http) =>
        (http?.RequestServices?.GetService(typeof(ILoggerFactory)) as ILoggerFactory)?.CreateLogger(typeof(KnownBrowsers).FullName!);
}
