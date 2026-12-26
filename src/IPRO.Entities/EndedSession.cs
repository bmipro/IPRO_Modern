namespace IPRO.Entities;

// 804 (2026-12-26): a portal session that was signed out. Signing out used to only tell the browser to drop its
// cookie, so a copy of the cookie taken before went on working until it aged out. The session's own random id is
// not kept: SessionKey is its SHA-256. The row is forgotten once no cookie of that session can still be alive.
public class EndedSession
{
    public string SessionKey { get; set; } = string.Empty;
    public DateTime EndsAt { get; set; }
}
