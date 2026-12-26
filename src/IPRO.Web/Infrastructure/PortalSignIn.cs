using System.Security.Claims;
using IPRO.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace IPRO.Web.Infrastructure;

// The adviser portal's session cookie, made in one place: by the sign-in page, the forgot-password reset,
// registration, the second step of two-step sign-in (593), and again whenever the session's own account
// changes (profile, colour, password). Its claims were written out in AccountController until 593 needed
// them in TwoStepController too.
public static class PortalSignIn
{
    // 593 (review): a fingerprint of the password hash the session was made with. AgentCookieRevalidator
    // ends a session whose password has changed since: a new password (Forgot password, Change Password,
    // a temporary one from SuperAdmin or the account owner) signs out every other browser, as the lock and
    // two-step emails tell people to do when it was not them.
    public const string PasswordClaimType = "PasswordStamp";

    // "Remember me": a week that survives closing the browser; otherwise 8 hours. The week is from signing in:
    // the cookie is not renewed as it is used (AllowRefresh), or a remembered session would never end.
    public static AuthenticationProperties Session(bool rememberMe)
    {
        var props = new AuthenticationProperties { IsPersistent = rememberMe, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(rememberMe ? 168 : 8), AllowRefresh = rememberMe ? false : null };
        // Decision 46 (2026-12-06): these properties are a sign-in, not a cookie made again for a session already open
        // (SessionClaims). A parameter is not written into the cookie.
        props.Parameters[NewSignInParameter] = rememberMe;
        return props;
    }

    // Decision 46 (2026-12-06): the 8 hours above begin again each time the portal is used, so a session in use never
    // ended. Now every session carries the time it was signed in (SignedInAtClaimType: seconds since 1970, UTC) and
    // whether "Remember me" was ticked (RememberedClaimType), and AgentCookieRevalidator ends it SessionLimit after
    // that time, or RememberedLimit with "Remember me", however active it is.
    public const string SignedInAtClaimType = "SignedInAt";
    public const string RememberedClaimType = "Remembered";
    public static readonly TimeSpan SessionLimit = TimeSpan.FromHours(24);
    public static readonly TimeSpan RememberedLimit = TimeSpan.FromHours(168);
    private const string NewSignInParameter = "ipro.new-sign-in";

    // When the session was signed in, as its cookie says; null for a cookie made before decision 46.
    public static DateTimeOffset? SignedInAt(ClaimsPrincipal? user) =>
        long.TryParse(user?.FindFirstValue(SignedInAtClaimType), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
        && seconds <= MostSeconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    private const long MostSeconds = 253402300799;   // the last second DateTimeOffset holds

    public static bool Remembered(ClaimsPrincipal? user) => user?.HasClaim(RememberedClaimType, "true") == true;

    // True once a session that began at `signedInAt` is over: 24 hours after it, or 7 days with "Remember me".
    public static bool Ended(DateTimeOffset signedInAt, bool remembered, DateTimeOffset now) =>
        now - signedInAt >= (remembered ? RememberedLimit : SessionLimit);

    // The two claims of decision 46 for the cookie being made. A sign-in (Session) is stamped now. A cookie made again
    // for the same person's open session (profile, colour, password, two-step set-up) keeps the time and the
    // "Remember me" of that session, or saving the profile once a day would begin the 24 hours again. Anything else (a
    // session from before decision 46, another person's) begins now, without "Remember me".
    private static IEnumerable<Claim> SessionClaims(HttpContext http, AuthenticationProperties props, string adviserId, string? teamMemberId)
    {
        var began = DateTimeOffset.UtcNow;
        var remembered = false;
        // 804: the session's own random id, so signing out can end it on the server (EndedSessions). A cookie made
        // again for the same open session keeps its id, as it keeps its sign-in time.
        var sessionId = IPRO.DataAccess.EndedSessions.NewId();
        if (props.Parameters.TryGetValue(NewSignInParameter, out var asked) && asked is bool rememberMe)
        {
            remembered = rememberMe;
        }
        else if (http.User is { Identity.IsAuthenticated: true } open
                 && string.Equals(open.FindFirstValue(ClaimTypes.NameIdentifier), adviserId, StringComparison.Ordinal)
                 && string.Equals(open.FindFirstValue("TeamMemberId"), teamMemberId, StringComparison.Ordinal)
                 && SignedInAt(open) is { } openSince)
        {
            began = openSince;
            remembered = Remembered(open);
            if (open.FindFirstValue(IPRO.DataAccess.EndedSessions.ClaimType) is { Length: > 0 } openId) sessionId = openId;
        }
        yield return new Claim(SignedInAtClaimType, began.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (remembered) yield return new Claim(RememberedClaimType, "true");
        yield return new Claim(IPRO.DataAccess.EndedSessions.ClaimType, sessionId);
    }

    // A session from before decision 46, given the two claims from what its cookie says (AgentCookieRevalidator).
    public static ClaimsPrincipal WithSessionStamp(ClaimsPrincipal user, DateTimeOffset signedInAt, bool remembered)
    {
        var stamped = new ClaimsPrincipal(user.Identities.Select(i => i.Clone()));
        if (stamped.Identities.FirstOrDefault() is { } identity)
        {
            identity.AddClaim(new Claim(SignedInAtClaimType, signedInAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (remembered) identity.AddClaim(new Claim(RememberedClaimType, "true"));
        }
        return stamped;
    }

    // `twoStepStamp`: the account's two-step stamp when the session passed the second step (or came from a
    // session that had); null when two-step is off. AgentCookieRevalidator compares it on every request.
    public static Task AdviserAsync(HttpContext http, AgentUser user, AuthenticationProperties props, string? twoStepStamp)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.UserName),
            new(ClaimTypes.Email, user.Email),
            new("FullName", $"{user.FirstName} {user.LastName}"),
            new("PackageId", user.PackageId.ToString()),
            new("MustChangePassword", user.MustChangePassword ? "true" : "false"),
            new("PortalAccentColor", user.PortalAccentColor ?? ""),
            new(PasswordClaimType, TwoStepGate.Fingerprint(user.PasswordHash))
        };
        claims.AddRange(SessionClaims(http, props, user.Id.ToString(), null));   // Decision 46 (2026-12-06)
        if (!string.IsNullOrEmpty(twoStepStamp)) claims.Add(new Claim(TwoStepGate.ClaimType, twoStepStamp));
        return http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)), props);
    }

    // A team member authenticates with their OWN credentials but acts AS the owning agent:
    // ClaimTypes.NameIdentifier is the agent's id, so every controller in the portal works
    // unchanged. The TeamMemberId marker claim is what keeps Billing and Team management
    // owner-only (middleware in Program.cs) and routes ChangePassword at the member's own row.
    public static Task TeamMemberAsync(HttpContext http, TeamMember member, AgentUser owner, AuthenticationProperties props, string? twoStepStamp)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, owner.Id.ToString()),
            new(ClaimTypes.Name, owner.UserName),
            new(ClaimTypes.Email, member.Email),
            new("FullName", member.FullName),
            new("PackageId", owner.PackageId.ToString()),
            new("MustChangePassword", member.MustChangePassword ? "true" : "false"),
            new("PortalAccentColor", owner.PortalAccentColor ?? ""),
            new("TeamMemberId", member.Id.ToString()),
            new(PasswordClaimType, TwoStepGate.Fingerprint(member.PasswordHash))
        };
        claims.AddRange(SessionClaims(http, props, owner.Id.ToString(), member.Id.ToString()));   // Decision 46 (2026-12-06)
        if (!string.IsNullOrEmpty(twoStepStamp)) claims.Add(new Claim(TwoStepGate.ClaimType, twoStepStamp));
        return http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)), props);
    }
}
