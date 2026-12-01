namespace IPRO.Entities;

public class WebsiteStarterForm
{
    // 683 (audit 2026-11-26, A03-06): the key of the form a new website's Request Meeting page gets.
    // The form used to be found by its title, "Request a Meeting", so renaming it in SuperAdmin gave
    // every new site a plain contact block. It is found by this key now (SystemKey), which no screen
    // shows or changes, so the title and everything else about the form can be edited.
    public const string MeetingKey = "request-meeting";

    public int Id { get; set; }
    public string BusinessType { get; set; } = "All";
    // What iPro itself uses this form for (MeetingKey), or empty for an ordinary library form. Set by
    // the start-up step that puts the form in, never by a screen.
    public string SystemKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string SubmitButtonText { get; set; } = "Submit";
    public string SuccessMessage { get; set; } = "Thank you. Your response was sent.";
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class WebsiteStarterFormField
{
    public int Id { get; set; }
    public int WebsiteStarterFormId { get; set; }
    public string FieldType { get; set; } = WebsiteFormFieldTypes.Text;
    public string Label { get; set; } = string.Empty;
    public string Placeholder { get; set; } = string.Empty;
    public string HelpText { get; set; } = string.Empty;
    public bool IsRequired { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class WebsiteStarterFormFieldOption
{
    public int Id { get; set; }
    public int WebsiteStarterFormFieldId { get; set; }
    public string Text { get; set; } = string.Empty;
    public int SortOrder { get; set; }
}
