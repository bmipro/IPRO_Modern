namespace IPRO.Entities;

public class DripCampaign
{
    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    // 764: the ready-made series this campaign was copied from (CampaignLibrary), empty for one made by hand.
    // The copy is the adviser's: a later change to the library never reaches it.
    public string LibraryKey { get; set; } = string.Empty;
    // 784: a campaign can start by itself for a client, AutoStartDaysBefore days before that client's date of
    // this kind (ClientLifeEvent). Null = it starts only when the adviser enrols someone. AutoStartOn is the
    // adviser's switch; a series taken from the library arrives with the kind and the days set and the switch off.
    public ClientLifeEventType? AutoStartEventType { get; set; }
    public int AutoStartDaysBefore { get; set; }
    public bool AutoStartOn { get; set; }
    public const int MaxAutoStartDaysBefore = 180;
    // 797: the campaign sends this list as a document request to each client added to it after the switch went on
    // (CampaignDocumentRequests). The list is the adviser's own text, one item a line; null on rows written before it.
    public bool DocumentRequestOn { get; set; }
    public string DocumentRequestTitle { get; set; } = string.Empty;
    public string? DocumentRequestItems { get; set; }
    public DateTime? DocumentRequestOnSince { get; set; }
    public AgentUser AgentUser { get; set; } = null!;
    public ICollection<DripCampaignStep> Steps { get; set; } = new List<DripCampaignStep>();
    public ICollection<DripCampaignEnrollment> Enrollments { get; set; } = new List<DripCampaignEnrollment>();
}
