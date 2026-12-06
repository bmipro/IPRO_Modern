using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W01-19): the sign-up page's 4-digit verify code was kept only in the session, which lives in
// the memory of the one instance of the app that showed the page. With a second instance, a form sent to the other one
// found no code and was answered "Your session timed out" on every try. The page now carries the code back itself,
// sealed with Data Protection (whose keys every instance shares), and good for as long as the session was (30 minutes).
public static class RegistrationVerifyCodes
{
    public const string Purpose = "IPRO.Web.Registration.VerifyCode.v1";
    public static readonly TimeSpan ValidFor = TimeSpan.FromMinutes(30);

    // C: the code; T: when the page was shown, in UTC ticks.
    public sealed record Sealed(string C, long T);

    // The sealed code for the page's hidden field, or null when the app has no Data Protection to seal it with.
    public static string? Seal(IDataProtectionProvider? protection, string code, DateTime nowUtc) =>
        protection?.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(new Sealed(code, nowUtc.Ticks)));

    // Review fix (batch 23): a sealed code that made an account is not taken again. The session it replaced was cleared
    // after a sign-up, so one page meant one account; without this, one token and its digits made any number of accounts
    // for 30 minutes. The email cannot be sealed in (it is typed after the page is shown). Kept in this instance's
    // memory, so with two instances a token makes at most one account on each.
    private static readonly ConcurrentDictionary<string, DateTime> Used = new(StringComparer.Ordinal);

    public static void MarkUsed(string? token, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        foreach (var old in Used.Where(u => u.Value <= nowUtc).Select(u => u.Key).ToList()) Used.TryRemove(old, out _);
        Used[UsedKey(token)] = nowUtc + ValidFor + TimeSpan.FromMinutes(5);
    }

    private static bool WasUsed(string token, DateTime nowUtc) => Used.TryGetValue(UsedKey(token), out var until) && until > nowUtc;

    private static string UsedKey(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token.Trim())));

    // The code the page showed, or null when the field is missing, not iPro's, older than ValidFor, or already used.
    public static string? Open(IDataProtectionProvider? protection, string? token, DateTime nowUtc)
    {
        if (protection == null || string.IsNullOrWhiteSpace(token)) return null;
        if (WasUsed(token, nowUtc)) return null;   // Review fix (batch 23)
        try
        {
            var opened = JsonSerializer.Deserialize<Sealed>(protection.CreateProtector(Purpose).Unprotect(token.Trim()));
            if (opened == null || string.IsNullOrWhiteSpace(opened.C)) return null;
            var age = nowUtc - new DateTime(opened.T, DateTimeKind.Utc);
            return age <= ValidFor && age >= TimeSpan.FromMinutes(-5) ? opened.C : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
