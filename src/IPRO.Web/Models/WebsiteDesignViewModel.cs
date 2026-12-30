namespace IPRO.Web.Models;

// 808 (decision 83): what the Design page is given. The designs and the site's look now travel as the same JSON the
// builder is sent (SiteDesigns.Designs, and a choice's twelve values), so both screens draw one list the same way.
public sealed class WebsiteDesignViewModel
{
    public string DesignsJson { get; init; } = "{}";
    public string CurrentJson { get; init; } = "{}";
    public string Open { get; init; } = string.Empty;
    public string FamilyName { get; init; } = string.Empty;
    public string SiteTitle { get; init; } = string.Empty;
    public int Count { get; init; }
    // 810 (decision 84): the page as step 2 of the guided set-up, and the three designs it shows first.
    public bool Setup { get; init; }
    public string FirstJson { get; init; } = "[]";
    // 810: the set-up's pages are still being written (the look step then asks until they are), or are written.
    public bool Writing { get; init; }
    public bool Written { get; init; }
    // 814: the set-up had only the line of work, so no wording was written and the designs show the starter pages.
    public bool NothingWritten { get; init; }
    // 814: by design key, the words the Find box also looks in (its families' names and examples, its description).
    public string WordsJson { get; init; } = "{}";
    // 811: the design the website has is not offered any more (iPro withdrew it): the gallery says so at its top.
    public bool DesignWithdrawn { get; init; }
    // 811: the website has no published page, so the live view has none of the adviser's own pages to draw.
    public bool NoPublishedPages { get; init; }
}

// My Website's one card for the design: its name, what the drawing is made from, and whether a builder draft is open.
public sealed class WebsiteDesignCardViewModel
{
    public string Name { get; init; } = string.Empty;
    public string PictureJson { get; init; } = "null";
    public bool DraftOpen { get; init; }
    public int Count { get; init; }
    // 811: the design is not offered any more. The card then shows its name and says so; there is no drawing of it.
    public bool Withdrawn { get; init; }
}
