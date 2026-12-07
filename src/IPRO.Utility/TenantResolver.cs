using Microsoft.AspNetCore.Http;

namespace IPRO.Utility;

// 683 (audit 2026-11-26, U01-17): NOTHING USES THIS. The portal registers it and no class asks for it; which
// adviser's site a request is for is decided by the public website's own host lookup, and SuperAdmin is a separate
// app. It is kept only until its registration in IPRO.Web/Program.cs is removed with it (that file belongs to
// another change). Do not build on it: this comment used to call it "the heart of the multi-tenancy system".
public interface ITenantResolver
{
    string? GetCurrentDomain(HttpContext context);
    bool IsAdminDomain(HttpContext context);
}

public class DomainTenantResolver : ITenantResolver
{
    private readonly string _adminDomain;

    public DomainTenantResolver(string adminDomain)
    {
        _adminDomain = (adminDomain ?? string.Empty).Trim().ToLowerInvariant();
    }

    public string? GetCurrentDomain(HttpContext context)
    {
        var host = context.Request.Host.Host.ToLowerInvariant();
        return host == _adminDomain ? null : host;
    }

    // 683 (U01-17): the configured admin host and no other. Any host that began "admin." used to count, so
    // admin.<an adviser's own domain> would have been taken for the admin host by whatever trusted this.
    public bool IsAdminDomain(HttpContext context)
    {
        var host = context.Request.Host.Host.ToLowerInvariant();
        return _adminDomain.Length > 0 && host == _adminDomain;
    }
}
