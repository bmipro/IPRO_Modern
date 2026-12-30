using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 496 (2026-09-18): one definition of "this adviser has a website, and it is published".
//
// Until now only the Publish button did this. Sign-up created the account and nothing else, so a
// new adviser had no site until they found My Website and pressed Publish -- while the home page
// and both landing pages said "your site is live from day one", the preview said "this becomes
// real the moment you sign up", and the welcome email's main button ("Open Your Temporary
// Website... you can use this temporary domain right away") opened a 404 for every new customer.
//
// Sign-up now calls this as well. It is safe before payment: PublicWebsiteController gates every
// public host on billing being active (IsPublicSiteGatedAsync), so an unpaid account's site answers
// 404 until the subscription starts and is live within two minutes of it starting. Idempotent: an
// existing site is published, and the two helpers below only ever add what is missing.
public static class WebsiteProvisioning
{
    public static async Task<AgentWebsite> EnsurePublishedAsync(IPRODbContext db, IWebsiteService websites, AgentUser agent)
    {
        var site = await websites.GetByAgentIdAsync(agent.Id);
        if (site == null)
        {
            var template = await websites.EnsureDefaultTemplateForPackageAsync(agent.PackageId, agent.BusinessType);
            var fresh = new AgentWebsite
            {
                AgentUserId = agent.Id,
                TemplateId = template.Id,
                SiteTitle = DefaultSiteTitle(agent),
                TagLine = "Professional service and client support.",
                ThemeColor = "#1457d9",
                IsPublished = true
            };
            try
            {
                site = await websites.CreateAsync(fresh);
            }
            catch (DbUpdateException)
            {
                // 683 (audit 2026-11-26, W12-05): two requests at once (a double-clicked Publish, a refreshed PayPal
                // return) both found no site and both made one, and edits and visitors could each land on a different
                // one. The database now allows one site per adviser (UX_AgentWebsites_AgentUserId): the request that
                // loses lets its own row go and carries on with the site the other one made. With no site there,
                // the failure was something else, and it is not hidden.
                db.Entry(fresh).State = EntityState.Detached;
                site = await websites.GetByAgentIdAsync(agent.Id);
                if (site == null) throw;
            }
        }
        else if (!site.IsPublished)
        {
            await websites.PublishAsync(agent.Id);
        }

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, site, agent.Id);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, site, agent.Id);
        return site;
    }

    // 814 (staging walk 2): on the Generic edition (a plumber, a salon, any other profession) the website is the
    // business's, so a new one is titled with the business name; the footer and the browser tab then say "Maple Hair
    // Studio", where they said the owner's own name. An adviser's website keeps the adviser's name, as before, and no
    // website that exists is changed.
    public static string DefaultSiteTitle(AgentUser agent)
    {
        if (string.Equals((agent.BusinessType ?? string.Empty).Trim(), Professions.Generic, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(agent.CompanyName)) return agent.CompanyName.Trim();
        var fullName = string.Join(" ", new[] { agent.FirstName, agent.LastName }
            .Where(part => !string.IsNullOrWhiteSpace(part)))
            .Trim();
        if (!string.IsNullOrWhiteSpace(fullName)) return fullName;
        return string.IsNullOrWhiteSpace(agent.CompanyName) ? "IPRO Advisers" : agent.CompanyName;
    }
}
