using System.Linq;
using IPRO.Business.Services;
using IPRO.Entities;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 819, found on the owner's own staging try (2026-12-30): an electrician on the home-trades starter set
// (816) listed "Running cable, installing panels, inspection" and the drafted Home page showed those beside the
// starter's samples "Repairs", "Installations and replacements" and "Maintenance and inspections"; the Services
// page showed a different list again. The writer's rule was always "exactly the services the owner listed":
// the samples of the new starter sets read like real services, so the rule is now kept by the code as well.
public class ServicesList819Tests
{
    private const string Samples = "Repairs\nInstallations and replacements\nMaintenance and inspections";

    private static FirstPagesWriter.Facts Electrician(string services) => new("3rd inc.", "Toronto", "ON", new FirstPagesAnswers
    {
        Profession = "Electrician", Services = services, Area = "Toronto and the GTA",
    });

    private static FirstPagesWriter.Block Services(int id, int pageId, string page) =>
        new(id, pageId, page, WebsiteBlockTypes.Services, "What we do", "The work we are called for most.", Samples);

    private static string Json(int id, string body) =>
        "{\"id\":" + id + ",\"heading\":\"What we do\",\"subheading\":\"Electrical work for homes and businesses.\",\"body\":\"" +
        body.Replace("\n", "\\n") + "\"}";

    [Fact]
    public void A_starter_sample_service_does_not_stay_beside_the_owners_own()
    {
        var facts = Electrician("Running cable, installing panels, inspection");
        var blocks = new[] { Services(1, 10, "Home") };
        var answer = "[" + Json(1, "Running cable\nInstalling panels\nRepairs\nInstallations and replacements\nMaintenance and inspections\nInspection") + "]";

        var block = Assert.Single(Assert.Single(FirstPagesWriter.Keep(answer, facts, blocks)).Blocks);

        Assert.Equal("Running cable\nInstalling panels\nInspection", block.Body);
    }

    [Fact]
    public void A_sample_the_owner_listed_in_their_own_words_stays()
    {
        // "Repairs" is a sample, and it is also what this owner does: their list says "panel repair".
        Assert.Equal("Panel repair\nRepairs",
            FirstPagesWriter.OwnServices("Panel repair\nRepairs\nMaintenance and inspections", Samples, "panel repair, rewiring"));
        // The whole sample has to be the owner's: "inspection" alone does not keep "Maintenance and inspections".
        Assert.Equal("Inspection",
            FirstPagesWriter.OwnServices("Maintenance and inspections\nInspection", Samples, "inspection"));
    }

    [Fact]
    public void An_owner_who_listed_no_services_keeps_what_the_block_had()
    {
        Assert.Equal(Samples, FirstPagesWriter.OwnServices(Samples, Samples, ""));
        Assert.Equal(Samples, FirstPagesWriter.OwnServices(Samples, Samples, null));
    }

    [Fact]
    public void A_draft_of_samples_only_becomes_the_owners_list_as_typed()
    {
        Assert.Equal("Running cable\nInstalling panels\nInspection",
            FirstPagesWriter.OwnServices(Samples, Samples, "running cable, installing panels; inspection"));
    }

    [Fact]
    public void The_home_page_and_the_services_page_get_one_list()
    {
        var facts = Electrician("Running cable, installing panels, inspection");
        var blocks = new[] { Services(1, 10, "Home"), Services(2, 11, "Services") };
        // As on staging: the Services page's draft left out a service the Home page's draft named.
        var answer = "[" + Json(1, "Running cable\nInstalling panels\nRepairs\nInspection") + "," +
                     Json(2, "Running cable\nInstalling panels\nMaintenance and inspections") + "]";

        var kept = FirstPagesWriter.Keep(answer, facts, blocks).SelectMany(p => p.Blocks).ToList();

        Assert.Equal(2, kept.Count);
        Assert.All(kept, b => Assert.Equal("Running cable\nInstalling panels\nInspection", b.Body));
    }

    [Fact]
    public void The_writer_is_told_that_the_lines_in_a_services_body_are_samples()
    {
        Assert.Contains("are samples, not this business's services", FirstPagesWriter.SystemPrompt);
        // 822: the same services everywhere, at two lengths (Services822Tests).
        Assert.Contains("every Services block names the same services in the same order", FirstPagesWriter.SystemPrompt);
    }
}
