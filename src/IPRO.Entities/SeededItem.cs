namespace IPRO.Entities;

// 683 (audit 2026-11-26, A03-02, D02-03, A03-06): one row for each thing iPro ships and has already
// put into the library: a starter article, a starter form, a website template, or a one-time
// correction a start-up step makes.
//
// The start-up steps used to ask "is it there?" by title at every start of either app, and put back
// whatever was not: an article SuperAdmin had deleted returned at the next release, and a retitled
// one got its original back beside it. They now ask "was it ever put in?" here. An item is put in
// once and recorded; after that, what SuperAdmin deletes stays deleted and what it renames stays
// renamed. An item a later release adds has no row yet, so it still arrives by itself.
//
// Kind is the library ("WebsiteStarterArticles"); SeedKey is the item as iPro ships it (for an
// article or a form, its business type and shipped title), never what the row is called today.
public class SeededItem
{
    public int Id { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string SeedKey { get; set; } = string.Empty;
    public DateTime SeededAt { get; set; } = DateTime.UtcNow;
}
