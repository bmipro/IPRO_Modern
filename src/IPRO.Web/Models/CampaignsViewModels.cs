using IPRO.Entities;

namespace IPRO.Web.Models;

public class CampaignGroupSummary
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int ClientCount { get; set; }
    public int SubscriberCount { get; set; }
}

public class CampaignIndexViewModel
{
    public List<CampaignGroupSummary> Groups { get; set; } = new();
    public List<DripCampaign> Campaigns { get; set; } = new();
    // 652: counted in the database by campaign id (a campaign with none has no entry).
    public Dictionary<int, int> StepCounts { get; set; } = new();
    public Dictionary<int, int> ActiveEnrollmentCounts { get; set; } = new();
    // 764: the ready-made series offered to this adviser's profession, and the words their profession uses.
    public IReadOnlyList<CampaignLibrarySeries> Library { get; set; } = Array.Empty<CampaignLibrarySeries>();
    public BusinessWords Words { get; set; } = BusinessWords.For(null);
    // 784: whether the adviser's package has client dates, which a series that starts by itself needs.
    public bool DatesIncluded { get; set; }
    // Whether the package has the client portal: an email that asks for papers names it as the safe way to send them.
    public bool ClientPortalIncluded { get; set; }
}

public class CampaignDetailsViewModel
{
    public DripCampaign Campaign { get; set; } = null!;
    public List<DripCampaignStep> Steps { get; set; } = new();
    public List<DripCampaignEnrollment> Enrollments { get; set; } = new();
    public List<CampaignGroupSummary> Groups { get; set; } = new();
    public List<Client> Clients { get; set; } = new();
    public List<NewsLetter> Newsletters { get; set; } = new();
    public List<WebsiteForm> Forms { get; set; } = new();
    public List<Article> Articles { get; set; } = new();
    public Dictionary<int, CampaignStepPerformance> StepPerformance { get; set; } = new();
    // H7: counted across the WHOLE campaign, not the Take(50) recent slice above -- the resume
    // button's label must match what the action will actually resume.
    public int FailedEnrollmentCount { get; set; }
    // 784: the start from a client's date.
    public BusinessWords Words { get; set; } = BusinessWords.For(null);
    public bool DatesIncluded { get; set; }
    public string DatesUpgradeMessage { get; set; } = string.Empty;
    // 797: the campaign's own document request.
    public bool ClientPortalIncluded { get; set; }
    public string ClientPortalUpgradeMessage { get; set; } = string.Empty;
    public List<CampaignDocumentList> DocumentLists { get; set; } = new();
    public int DocumentRequestsMade { get; set; }
    public List<CampaignDocumentSkip> DocumentRequestSkips { get; set; } = new();
    // Clients this campaign will add by itself in the coming weeks, soonest first (the first few), and how many
    // clients have the date closer than the campaign's days, so are not added by themselves.
    public List<CampaignComingStart> ComingStarts { get; set; } = new();
    public int ComingStartCount { get; set; }
    public int TooCloseCount { get; set; }
}

public sealed record CampaignComingStart(int ClientId, string ClientName, DateTime StartDay, DateTime Occurrence);

public class CampaignStepPerformance
{
    public int Sent { get; set; }
    public int Delivered { get; set; }
    public int Opened { get; set; }
    public int Clicked { get; set; }
    public double OpenRate => Sent == 0 ? 0 : Math.Round((double)Opened / Sent * 100, 1);
    public double ClickRate => Sent == 0 ? 0 : Math.Round((double)Clicked / Sent * 100, 1);
}

public sealed record CampaignDocumentList(string Value, string Name);
public sealed record CampaignDocumentSkip(int ClientId, string ClientName, string Note);
