using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 683, batch 12, group D (the owner's decisions of 2026-12-01, entries 20, 22 and 2). The tests here need no
// database: the rules, the lists, the pages as they are rendered, and one page in a browser. The ones that save
// and read rows are in TwelfthBatch683DDataTests.
//
//   L01-03   A client's country was free text and the tax on the adviser's invoices read it: "CAN" or "Ontario,
//            Canada" switched the tax off. Country is a pick-list, the spellings that mean Canada are Canada, and a
//            country iPro cannot read on a client with a Canadian province is taxed by the province, with a note.
//   D01-06   Saskatchewan, Yukon and British Columbia do not change their clocks. Three zones added, nobody moved.
//   W05-08   Enroll Group and the e-letter page's Select all reached people who never subscribed. They are left
//            out unless the adviser includes them; e-cards and picking by hand are as they were.
public class TwelfthBatch683DTests
{
    // ================================================================ L01-03: the rule

    private static readonly ProvinceTaxRate[] Rates =
    {
        new() { ProvinceCode = "ON", ProvinceName = "Ontario", TaxLabel = "13% HST", Rate = 0.13m, IsActive = true },
        new() { ProvinceCode = "AB", ProvinceName = "Alberta", TaxLabel = "5% GST", Rate = 0.05m, IsActive = true },
        new() { ProvinceCode = "QC", ProvinceName = "Quebec", TaxLabel = "GST + QST", Rate = 0.14975m, IsActive = false },
    };

    private static Client Buyer(string province, string country = "Canada") => new() { Id = 31, FirstName = "Ava", LastName = "Chen", Email = "ava@example.test", Province = province, Country = country };
    private static AgentUser Bakery(string province, string country = "Canada") => new() { CompanyName = "Corner Bakery", Province = province, Country = country };

    private const string OutsideCanada = "Clients outside Canada are not charged tax.";

    [Theory]
    [InlineData("ON", "Kanada", "ON 13% HST", "ON")]
    [InlineData("Ontario", "Republic of Canada", "ON 13% HST", "ON")]   // the province by its name; a country that only looks like Canada
    [InlineData("on", "Canda", "ON 13% HST", "ON")]
    [InlineData("ab", "Mars", "AB 5% GST", "AB")]
    [InlineData("Alberta", "C.A.N.", "AB 5% GST", "AB")]                // not one of the spellings that mean Canada: the province still wins
    public void A_country_iPro_cannot_read_no_longer_switches_the_tax_off_when_the_province_is_Canadian(string province, string country, string region, string code)
    {
        var client = Buyer(province, country);
        var rule = ClientInvoiceTaxRules.Resolve(client, Bakery("ON"), Rates);

        Assert.True(rule.Charges, $"{country} / {province}: no tax was charged");          // before: 0, "Clients outside Canada are not charged tax."
        Assert.Equal(region, rule.Region);
        Assert.Equal(ClientInvoiceTaxRules.FromClient, rule.Source);
        Assert.True(rule.CountryNeedsCorrecting);
        // The adviser is told, in the one sentence, which country and which province.
        Assert.Equal(ClientInvoiceTaxRules.CountryProblem(client), rule.Note);
        Assert.Contains($"(\"{country}\")", rule.Note);
        Assert.Contains($"({code})", rule.Note);
        Assert.Contains("is not one iPro recognises", rule.Note);
        Assert.Contains($"so the province on the record ({code}) decides the tax on their invoices.", rule.Note);
        Assert.True(ClientInvoiceTaxRules.CountryNeedsCorrecting(country, province));
    }

    [Theory]
    [InlineData("CAN")]
    [InlineData("can")]
    [InlineData("CDN")]
    [InlineData("cdn.")]
    [InlineData("CANADA")]
    [InlineData(" Canada ")]
    [InlineData("Canada.")]
    [InlineData("ca")]
    [InlineData("Ontario, Canada")]
    [InlineData("Toronto, ON, Canada.")]
    public void A_spelling_that_means_Canada_is_taxed_as_Canada_with_nothing_to_correct(string country)
    {
        // With a province: that province's rate, and no note (before: "CAN" was outside Canada and untaxed).
        var withProvince = ClientInvoiceTaxRules.Resolve(Buyer("ON", country), Bakery("AB"), Rates);
        Assert.Equal((0.13m, "ON 13% HST", ClientInvoiceTaxRules.FromClient, string.Empty), (withProvince.Rate, withProvince.Region, withProvince.Source, withProvince.Note));
        Assert.False(withProvince.CountryNeedsCorrecting);
        Assert.Null(ClientInvoiceTaxRules.CountryProblem(Buyer("ON", country)));

        // With no province: the business's own, as for any client in Canada.
        var noProvince = ClientInvoiceTaxRules.Resolve(Buyer("", country), Bakery("AB"), Rates);
        Assert.Equal((0.05m, "AB 5% GST", ClientInvoiceTaxRules.FromBusiness), (noProvince.Rate, noProvince.Region, noProvince.Source));

        // And with no business to ask: no tax, in Canada.
        var nobody = ClientInvoiceTaxRules.Resolve(Buyer("", country), null, Rates);
        Assert.Equal((0m, "Canada", ClientInvoiceTaxRules.None), (nobody.Rate, nobody.Region, nobody.Source));
    }

    [Theory]
    [InlineData("ON", "France", "France")]
    [InlineData("ON", "france", "france")]
    [InlineData("ON", "UK", "UK")]
    [InlineData("ON", "Holland", "Holland")]
    [InlineData("ON", "Other", "Other")]
    [InlineData("", "France", "France")]
    public void A_country_iPro_knows_stays_untaxed_whatever_the_province(string province, string country, string region)
    {
        var rule = ClientInvoiceTaxRules.Resolve(Buyer(province, country), Bakery("ON"), Rates);
        Assert.Equal((0m, region, ClientInvoiceTaxRules.None, OutsideCanada), (rule.Rate, rule.Region, rule.Source, rule.Note));
        Assert.False(rule.CountryNeedsCorrecting);
        Assert.False(ClientInvoiceTaxRules.CountryNeedsCorrecting(country, province));
    }

    [Theory]
    [InlineData("US")]
    [InlineData("USA")]
    [InlineData("U.S.A.")]
    [InlineData("United States")]
    [InlineData("united states of america")]
    public void The_United_States_stays_untaxed_under_every_spelling(string country)
    {
        var rule = ClientInvoiceTaxRules.Resolve(Buyer("ON", country), Bakery("ON"), Rates);
        Assert.Equal((0m, "US", ClientInvoiceTaxRules.None, "Clients in the United States are not charged Canadian tax."), (rule.Rate, rule.Region, rule.Source, rule.Note));
        Assert.False(rule.CountryNeedsCorrecting);
    }

    [Theory]
    [InlineData("NY")]      // a province that is not Canadian
    [InlineData("Ont")]     // not one of the thirteen, even after its name is read
    [InlineData("")]        // none: the business's own province does NOT step in for a country that cannot be read
    public void A_country_iPro_cannot_read_with_no_Canadian_province_stays_untaxed_as_before(string province)
    {
        var rule = ClientInvoiceTaxRules.Resolve(Buyer(province, "Kanada"), Bakery("ON"), Rates);
        Assert.Equal((0m, "Kanada", ClientInvoiceTaxRules.None, OutsideCanada), (rule.Rate, rule.Region, rule.Source, rule.Note));
        Assert.False(rule.CountryNeedsCorrecting);
        Assert.Null(ClientInvoiceTaxRules.CountryProblem(Buyer(province, "Kanada")));
    }

    [Fact]
    public void A_Canadian_province_with_no_active_rate_says_both_things()
    {
        var client = Buyer("QC", "Kanada");                                    // Quebec's rate is switched off in Rates
        var rule = ClientInvoiceTaxRules.Resolve(client, Bakery("ON"), Rates);
        Assert.Equal((0m, "QC", ClientInvoiceTaxRules.None), (rule.Rate, rule.Region, rule.Source));
        Assert.True(rule.CountryNeedsCorrecting);
        Assert.StartsWith("There is no tax rate for the province on this client's record (\"QC\"), so no tax is charged.", rule.Note);
        Assert.EndsWith(ClientInvoiceTaxRules.CountryProblem(client)!, rule.Note);
        // The review of 2026-12-01: after "no tax is charged" the note must not go on to say the province's tax is charged.
        Assert.Contains("so the province on the record (QC) decides the tax on their invoices.", rule.Note);
        Assert.DoesNotContain("so the tax", rule.Note);
        Assert.Equal(1, Count(rule.Note, "is charged"));
    }

    [Fact]
    public void What_the_rule_answered_before_for_a_client_in_Canada_it_answers_still()
    {
        var fromClient = ClientInvoiceTaxRules.Resolve(Buyer("AB"), Bakery("ON"), Rates);
        Assert.Equal((0.05m, "AB 5% GST", ClientInvoiceTaxRules.FromClient, string.Empty), (fromClient.Rate, fromClient.Region, fromClient.Source, fromClient.Note));
        Assert.False(fromClient.CountryNeedsCorrecting);

        Assert.Equal(0.13m, ClientInvoiceTaxRules.Resolve(Buyer("Ontario"), null, Rates).Rate);
        Assert.Equal(0.13m, ClientInvoiceTaxRules.Resolve(Buyer("on", country: ""), null, Rates).Rate);     // no country at all is in Canada

        var fromBusiness = ClientInvoiceTaxRules.Resolve(Buyer(""), Bakery("ON"), Rates);
        Assert.Equal((0.13m, "ON 13% HST", ClientInvoiceTaxRules.FromBusiness), (fromBusiness.Rate, fromBusiness.Region, fromBusiness.Source));

        var typo = ClientInvoiceTaxRules.Resolve(Buyer("Ont"), Bakery("ON"), Rates);
        Assert.Equal((0m, "ONT", ClientInvoiceTaxRules.None), (typo.Rate, typo.Region, typo.Source));
        // Word for word as before: nothing is added to the sentence when the country is fine.
        Assert.Equal("There is no tax rate for the province on this client's record (\"Ont\"), so no tax is charged. Use the two-letter code, for example ON.", typo.Note);

        Assert.Equal(0m, ClientInvoiceTaxRules.Resolve(Buyer("QC"), Bakery("ON"), Rates).Rate);              // a rate switched off is not charged
        Assert.Equal(0m, ClientInvoiceTaxRules.Resolve(Buyer(""), Bakery("ON", "USA"), Rates).Rate);         // a business outside Canada lends no rate
        var nobody = ClientInvoiceTaxRules.Resolve(Buyer("", country: ""), null, Rates);
        Assert.Equal((0m, "No tax"), (nobody.Rate, nobody.Region));

        // The record is still made from four values (tests and the editor's view data build it that way).
        var built = new ClientInvoiceTaxRule(0.13m, "ON", "client", "HST for Ontario");
        Assert.False(built.CountryNeedsCorrecting);
    }

    [Theory]
    [InlineData("ON", true)]
    [InlineData("on", true)]
    [InlineData(" Ontario ", true)]
    [InlineData("Yukon Territory", true)]
    [InlineData("YT", true)]
    [InlineData("NU", true)]
    [InlineData("NT", true)]
    [InlineData("Quebec", true)]
    [InlineData("Ont", false)]
    [InlineData("NY", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_Canadian_province_is_one_of_the_thirteen_by_code_or_by_name(string? province, bool canadian) =>
        Assert.Equal(canadian, ClientInvoiceTaxRules.IsCanadianProvince(province));

    // ================================================================ L01-03: the one list of countries

    [Theory]
    [InlineData("Canada")]
    [InlineData("canada")]
    [InlineData("CANADA")]
    [InlineData("Canada.")]
    [InlineData(" Canada ")]
    [InlineData("canada..")]
    [InlineData("Canada .")]
    [InlineData("CA")]
    [InlineData("ca.")]
    [InlineData("CAN")]
    [InlineData("can")]
    [InlineData("CAN.")]
    [InlineData("CDN")]
    [InlineData("Cdn")]
    [InlineData("Ontario, Canada")]
    [InlineData("Ontario,Canada")]
    [InlineData("Ontario , CANADA")]
    [InlineData("Toronto, ON, Canada.")]
    [InlineData(", Canada")]
    public void These_spellings_clearly_mean_Canada(string typed)
    {
        Assert.True(ClientCountries.MeansCanada(typed));
        Assert.Equal("Canada", ClientCountries.Normalize(typed));
        Assert.True(ClientCountries.IsRecognised(typed));
        Assert.False(ClientCountries.IsKnownOther(typed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("Canada, Ontario")]      // Canada is not what follows the last comma
    [InlineData("Ontario, CA")]          // only "<something>, Canada": "Sacramento, CA" is not Canada
    [InlineData("CAN, USA")]
    [InlineData("C.A.N.")]
    [InlineData("Cana")]
    [InlineData("Canadian")]
    [InlineData("Canada Inc")]
    [InlineData("Kanada")]
    [InlineData("France")]
    [InlineData("USA")]
    [InlineData("Other")]
    public void These_do_not_and_are_kept_as_typed(string? typed)
    {
        Assert.False(ClientCountries.MeansCanada(typed));
        Assert.Equal((typed ?? string.Empty).Trim(), ClientCountries.Normalize(typed));
    }

    [Fact]
    public void The_pick_list_is_Canada_then_the_United_States_then_the_rest_and_every_entry_is_read_by_the_rule()
    {
        var all = ClientCountries.All;
        Assert.Equal("Canada", all[0]);
        Assert.Equal("United States", all[1]);
        Assert.Equal("Other", all[^1]);
        Assert.True(all.Count > 190, $"only {all.Count} countries");
        Assert.Equal(all.Count, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        // The rest by name, between the first two and "Other".
        var rest = all.Skip(2).Take(all.Count - 3).ToList();
        Assert.Equal(rest.OrderBy(c => c, StringComparer.OrdinalIgnoreCase), rest);
        foreach (var country in all)
        {
            Assert.True(country.Length is > 0 and <= 80, $"{country}: must fit the column (80)");
            Assert.True(country.All(ch => ch < 128), $"{country}: plain letters only");
            Assert.Equal(country, country.Trim());
            Assert.Equal(country, ClientCountries.Listed(country.ToUpperInvariant()));
            Assert.Equal(country, ClientCountries.Normalize(country));
            Assert.True(ClientCountries.IsRecognised(country), $"{country}: on the list but not read by the tax rule");
            // Only Canada means Canada; every other entry is a country outside it.
            Assert.Equal(country == "Canada", ClientCountries.MeansCanada(country));
            Assert.Equal(country != "Canada", ClientCountries.IsKnownOther(country));
        }

        Assert.Null(ClientCountries.Listed("Kanada"));
        Assert.Null(ClientCountries.Listed(""));
        Assert.Null(ClientCountries.Listed("USA"));                             // read by the rule, but not an entry of the list
        Assert.True(ClientCountries.IsUnitedStates("U.S."));
        Assert.True(ClientCountries.IsKnownOther("usa"));
        Assert.True(ClientCountries.IsKnownOther("Great Britain"));
        Assert.True(ClientCountries.IsKnownOther("St. Lucia"));
        Assert.False(ClientCountries.IsRecognised("Kanada"));
        Assert.False(ClientCountries.IsRecognised(""));
        Assert.False(ClientCountries.IsRecognised(null));
    }

    // The review of 2026-12-01: "Ontario, Canada" becomes "Canada", and the province it named must not be lost with it.
    [Theory]
    [InlineData("Ontario, Canada", "ON")]
    [InlineData("ontario,canada.", "ON")]
    [InlineData(" ON , Canada ", "ON")]
    [InlineData("Quebec, CANADA", "QC")]
    [InlineData("Yukon Territory, Canada", "YT")]
    [InlineData("Toronto, Canada", null)]            // a city is not a province
    [InlineData("Toronto, ON, Canada", null)]        // only what stands before the last comma is read
    [InlineData("Ont, Canada", null)]
    [InlineData(", Canada", null)]
    [InlineData("Canada", null)]
    [InlineData("CAN", null)]
    [InlineData("Canada, Ontario", null)]
    [InlineData("Ontario, CA", null)]
    [InlineData("Ontario, France", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_country_that_names_a_province_gives_it_and_nothing_else_does(string? country, string? province)
    {
        Assert.Equal(province, ClientCountries.ProvinceNamedIn(country));
        // With no province given it is the one to store; a province that was given is never changed.
        Assert.Equal(province ?? string.Empty, ClientCountries.ProvinceFor("", country));
        Assert.Equal(province ?? "  ", ClientCountries.ProvinceFor("  ", country));
        Assert.Equal(province ?? string.Empty, ClientCountries.ProvinceFor(null, country));
        Assert.Equal("AB", ClientCountries.ProvinceFor("AB", country));
        Assert.Equal(" Alberta ", ClientCountries.ProvinceFor(" Alberta ", country));
    }

    [Fact]
    public void A_province_is_read_one_way_by_the_tax_rule_and_by_the_importer()
    {
        // The rule's two methods answer from the one definition (CanadianProvinces), which the importer can see.
        foreach (var typed in new[] { "ON", "on", " Ontario ", "Yukon Territory", "Newfoundland and Labrador", "QU" + (char)0xC9 + "BEC", "Ont", "NY", "" })
        {
            Assert.Equal(CanadianProvinces.Normalize(typed), ClientInvoiceTaxRules.NormalizeProvince(typed));
            Assert.Equal(CanadianProvinces.IsOne(typed), ClientInvoiceTaxRules.IsCanadianProvince(typed));
        }
        Assert.Equal("ON", CanadianProvinces.Normalize(" Ontario "));
        Assert.Equal("YT", CanadianProvinces.Normalize("yukon territory"));
        Assert.Equal("QC", CanadianProvinces.Normalize("QU" + (char)0xC9 + "BEC"));
        Assert.Equal("ONT", CanadianProvinces.Normalize("Ont"));                // not one: back in capitals, as before
        Assert.True(CanadianProvinces.IsOne("nunavut"));
        Assert.False(CanadianProvinces.IsOne("Ont"));
        Assert.False(CanadianProvinces.IsOne(null));
    }

    // ================================================================ L01-03: an import

    [Fact]
    public async Task An_import_stores_Canada_for_the_spellings_that_mean_it_and_keeps_every_other_country_as_it_is_in_the_file()
    {
        var text = string.Join("\r\n", new[]
        {
            "First Name,Last Name,Email,Province,Country",
            "Ann,One,ann1@example.test,ON,CAN",
            "Ben,Two,ben2@example.test,ON,\"Ontario, Canada\"",
            "Cat,Three,cat3@example.test,,France",
            "Dan,Four,dan4@example.test,ON,Kanada",
            "Eve,Five,eve5@example.test,ON,",
            "Fay,Six,fay6@example.test,ON,cdn.",
            "Gus,Seven,gus7@example.test,ON,U.S.A.",
            // The review of 2026-12-01: with no province of its own, a row keeps the one its country names.
            "Hal,Eight,hal8@example.test,,\"Ontario, Canada\"",
            "Ivy,Nine,ivy9@example.test,,\"quebec, canada.\"",
            "Jon,Ten,jon10@example.test,,\"Toronto, Canada\"",
            "Kay,Eleven,kay11@example.test,AB,\"Ontario, Canada\"",
            "Lee,Twelve,lee12@example.test,,\"Toronto, ON, Canada\"",
            "Max,Thirteen,max13@example.test,,CAN"
        }) + "\r\n";

        var result = await new IPRO.Utility.ContactImporter(NullLogger<IPRO.Utility.ContactImporter>.Instance)
            .ImportCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 7);

        Assert.Equal(13, result.Clients.Count);
        var provinces = result.Clients.ToDictionary(c => c.FirstName, c => (c.Country, c.Province));
        Assert.Equal(("Canada", "ON"), provinces["Hal"]);      // before the review's fix: Canada with no province, taxed by the adviser's own
        Assert.Equal(("Canada", "QC"), provinces["Ivy"]);
        Assert.Equal(("Canada", ""), provinces["Jon"]);        // a city is not a province: nothing is guessed
        Assert.Equal(("Canada", "AB"), provinces["Kay"]);      // a province given in the file is never changed
        Assert.Equal(("Canada", ""), provinces["Lee"]);        // only what stands before the last comma is read
        Assert.Equal(("Canada", ""), provinces["Max"]);
        Assert.Equal(("Canada", "ON"), provinces["Ben"]);
        Assert.Equal(("France", ""), provinces["Cat"]);
        var stored = result.Clients.ToDictionary(c => c.FirstName, c => c.Country);
        Assert.Equal("Canada", stored["Ann"]);        // before: "CAN", and every invoice to Ann untaxed
        Assert.Equal("Canada", stored["Ben"]);
        Assert.Equal("France", stored["Cat"]);
        Assert.Equal("Kanada", stored["Dan"]);        // unclear: left as typed (the rule taxes Dan by the province and says so)
        Assert.Equal("Canada", stored["Eve"]);        // no country in the file: in Canada, as before
        Assert.Equal("Canada", stored["Fay"]);
        Assert.Equal("U.S.A.", stored["Gus"]);
    }

    // ================================================================ L01-03: what the adviser sees

    private static ClaimsPrincipal Adviser() => Lock583.User(new Claim(ClaimTypes.NameIdentifier, "7"));

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public async Task The_new_client_page_offers_the_country_as_a_list_with_Canada_chosen()
    {
        var page = await PortalScreens637Tests.RenderAsync("~/Views/Clients/Create.cshtml", "/portal/Clients/Create", new Client(), new Dictionary<string, object?>(), user: Adviser());

        Assert.Contains("<select name=\"Country\" id=\"Country\" class=\"form-select\" aria-label=\"Country\">", page);
        Assert.Equal(1, Count(page, "name=\"Country\""));                       // the list, and no text box beside it
        Assert.DoesNotContain("placeholder=\"Canada\"", page);
        var canada = page.IndexOf("<option value=\"Canada\" selected=\"selected\">Canada</option>", StringComparison.Ordinal);
        var unitedStates = page.IndexOf("<option value=\"United States\">United States</option>", StringComparison.Ordinal);
        var afghanistan = page.IndexOf("<option value=\"Afghanistan\">Afghanistan</option>", StringComparison.Ordinal);
        Assert.True(canada >= 0 && canada < unitedStates && unitedStates < afghanistan, "Canada, then the United States, then the rest");
        Assert.Equal(ClientCountries.All.Count, Count(page[page.IndexOf("<select name=\"Country\"", StringComparison.Ordinal)..page.IndexOf("</select>", page.IndexOf("<select name=\"Country\"", StringComparison.Ordinal), StringComparison.Ordinal)], "<option "));
        Assert.DoesNotContain("(as typed)", page);
        Assert.DoesNotContain("is not one iPro recognises", page);
    }

    [Fact]
    public async Task The_edit_page_keeps_a_country_that_is_not_on_the_list_and_says_when_it_needs_correcting()
    {
        Task<string> EditAsync(string country, string province) => PortalScreens637Tests.RenderAsync("~/Views/Clients/Edit.cshtml", "/portal/Clients/Edit/31",
            new Client { Id = 31, AgentUserId = 7, FirstName = "Ava", LastName = "Chen", Email = "ava@example.test", Country = country, Province = province },
            new Dictionary<string, object?>(), user: Adviser());

        // Not on the list: offered first, as it was typed, and chosen, so a save without touching the box posts it back.
        var unread = await EditAsync("Kanada", "ON");
        Assert.Contains("<option value=\"Kanada\" selected=\"selected\">Kanada (as typed)</option>", unread);
        Assert.Equal(1, Count(unread, "selected=\"selected\">Kanada"));
        Assert.DoesNotContain("<option value=\"Canada\" selected=\"selected\">", unread);
        Assert.True(unread.IndexOf("Kanada (as typed)", StringComparison.Ordinal) < unread.IndexOf("<option value=\"Canada\">Canada</option>", StringComparison.Ordinal));
        // And the adviser is told the province decides the tax until the country is corrected.
        Assert.Contains("is not one iPro recognises, so the province on the record (ON) decides the tax on their invoices.", unread);
        Assert.Contains("class=\"alert alert-warning mb-0\" role=\"status\"", unread);

        // A country iPro knows that is spelled another way: kept as typed, and nothing to correct.
        var known = await EditAsync("USA", "");
        Assert.Contains("<option value=\"USA\" selected=\"selected\">USA (as typed)</option>", known);
        Assert.DoesNotContain("is not one iPro recognises", known);

        // A spelling that means Canada shows as Canada (the save stores it so).
        var canada = await EditAsync("CAN", "ON");
        Assert.Contains("<option value=\"Canada\" selected=\"selected\">Canada</option>", canada);
        Assert.DoesNotContain("(as typed)", canada);
        Assert.DoesNotContain("is not one iPro recognises", canada);

        // A listed country is chosen in the list's own spelling.
        var france = await EditAsync("france", "ON");
        Assert.Contains("<option value=\"France\" selected=\"selected\">France</option>", france);
        Assert.DoesNotContain("(as typed)", france);
        Assert.DoesNotContain("is not one iPro recognises", france);

        // Unreadable with no Canadian province: kept, and no note (no tax is charged, as before).
        var abroad = await EditAsync("Kanada", "");
        Assert.Contains("Kanada (as typed)", abroad);
        Assert.DoesNotContain("is not one iPro recognises", abroad);
    }

    [Fact]
    public async Task The_invoice_editor_is_handed_the_tax_and_the_reason_for_each_client()
    {
        var clients = new List<Client>
        {
            new() { Id = 31, FirstName = "Sam", LastName = "Okafor", Country = "Kanada", Province = "ON" },
            new() { Id = 32, FirstName = "Mei", LastName = "Tanaka", Country = "CAN", Province = "ON" },
            new() { Id = 33, FirstName = "Luc", LastName = "Girard", Country = "France", Province = "ON" }
        };
        var model = new IPRO.Web.Models.ClientInvoiceEditViewModel
        {
            Id = 12, ClientId = 31, IssueDate = new DateTime(2026, 12, 1), DueDate = new DateTime(2026, 12, 16),
            LineItems = new List<IPRO.Web.Models.ClientInvoiceLineItemInputModel> { new() { Description = "Financial plan, first meeting", Quantity = 1, UnitPrice = 450m } }
        };
        var page = await PortalScreens637Tests.RenderAsync("~/Views/ClientInvoices/Edit.cshtml", "/portal/ClientInvoices/Edit/12", model, new Dictionary<string, object?>
        {
            ["Clients"] = clients,
            // What both controllers hand the editor: the rule the save and the recurring job apply.
            ["TaxByClient"] = clients.ToDictionary(c => c.Id, c => ClientInvoiceTaxRules.Resolve(c, Bakery("AB"), Rates)),
            ["RememberedItems"] = new List<IPRO.Web.Infrastructure.RememberedInvoiceItem>(),
            ["TaxNumberMissing"] = false
        }, user: Adviser());

        // The country cannot be read and the province is Ontario: taxed, and the note under the totals says why.
        Assert.Matches("<option value=\"31\"[^>]*data-tax-rate=\"0\\.13\"[^>]*data-tax-note=\"[^\"]*is not one iPro recognises, so the province on the record \\(ON\\) decides the tax on their invoices\\.[^\"]*\"", page);
        // "CAN" is Canada: taxed, nothing to say.
        Assert.Matches("<option value=\"32\"[^>]*data-tax-rate=\"0\\.13\"[^>]*data-tax-note=\"\"", page);
        // A country iPro knows: no tax, as before, with the reason as before.
        Assert.Matches("<option value=\"33\"[^>]*data-tax-rate=\"0\"[^>]*data-tax-note=\"Clients outside Canada are not charged tax\\.\"", page);
    }

    [Fact]
    public async Task A_draft_says_on_the_advisers_page_that_the_clients_country_needs_correcting_and_never_on_the_clients()
    {
        var agent = new AgentUser { Id = 7, FirstName = "Pat", LastName = "Lee", CompanyName = "Lee Advisory", Email = "pat@lee.example", Phone = "416-555-0146", TimeZone = "America/Toronto" };
        // taxed: the draft carries the province's tax (13 on 100) or none; ticked: its one line is ticked for tax.
        ClientInvoice Document(ClientInvoiceStatus status, string country, string province, bool taxed = true, bool ticked = true) => new()
        {
            Id = 12, AgentUserId = 7, ClientId = 31, DocumentType = ClientInvoiceDocumentType.Invoice, Status = status, DocumentNumber = "INV-1012",
            ViewToken = "5a0c1d2e3f4a4b5c8d9e0f1a2b3c4d5e", IssueDate = new DateTime(2026, 12, 1), DueDate = new DateTime(2026, 12, 16),
            SubTotal = 100m, TaxRate = taxed ? 0.13m : 0m, TaxAmount = taxed ? 13m : 0m, TaxRegion = taxed ? "ON 13% HST" : country, Total = taxed ? 113m : 100m, Currency = "CAD", AgentUser = agent,
            Client = new Client { Id = 31, AgentUserId = 7, FirstName = "Ava", LastName = "Chen", Email = "ava@example.test", Country = country, Province = province },
            LineItems = new List<ClientInvoiceLineItem> { new() { Description = "Planning session", Quantity = 1, UnitPrice = 100m, Amount = 100m, IsTaxable = ticked, SortOrder = 0 } }
        };
        Task<string> AdviserPageAsync(ClientInvoice document) =>
            PortalScreens637Tests.RenderAsync("/Views/ClientInvoices/Details.cshtml", "/portal/ClientInvoices/Details/12", document,
                new Dictionary<string, object?> { ["Agent"] = agent, ["PublicUrl"] = "https://app.example.test/invoice/x" });
        Task<string> ClientPageAsync(ClientInvoice document) =>
            PortalScreens637Tests.RenderAsync("/Views/ClientDocument/Show.cshtml", "/invoice/5a0c1d2e3f4a4b5c8d9e0f1a2b3c4d5e", document,
                new Dictionary<string, object?> { ["Agent"] = agent, ["IsPublicView"] = true });
        const string said = "is not one iPro recognises, so the province on the record (ON) decides the tax on their invoices.";
        const string savedWithoutTax = "This draft was saved without tax.";
        const string howToPutItRight = "so the province on the record (ON) now decides the tax. Open Edit and save the draft to work the tax out again before you send it.";

        // A draft that carries the province's tax (the recurring schedule makes them with nobody looking): the
        // country needs correcting, with the way to the client's page.
        var draft = await AdviserPageAsync(Document(ClientInvoiceStatus.Draft, "Kanada", "ON"));
        Assert.Contains(said, draft);
        Assert.Contains("<a href=\"/portal/Clients/Edit/31\">Edit client</a>", draft);
        Assert.True(draft.IndexOf(said, StringComparison.Ordinal) < draft.IndexOf("class=\"action-panel\"", StringComparison.Ordinal), "above the buttons");
        Assert.DoesNotContain(savedWithoutTax, draft);

        // The review of 2026-12-01: a draft saved BEFORE the rule holds no tax, and nothing works it out again but
        // Edit and Save. Its page said the province's tax "is charged". It says the draft has none, and how to put it right.
        var untaxed = await AdviserPageAsync(Document(ClientInvoiceStatus.Draft, "Kanada", "ON", taxed: false));
        Assert.Contains(savedWithoutTax, untaxed);
        Assert.Contains(howToPutItRight, untaxed);
        Assert.Contains("<a href=\"/portal/ClientInvoices/Edit/12\">Edit this draft</a>", untaxed);
        Assert.Contains("<a href=\"/portal/Clients/Edit/31\">Edit client</a>", untaxed);
        Assert.DoesNotContain(said, untaxed);
        Assert.DoesNotContain("is charged", untaxed[untaxed.IndexOf(savedWithoutTax, StringComparison.Ordinal)..untaxed.IndexOf("class=\"action-panel\"", StringComparison.Ordinal)]);
        Assert.True(untaxed.IndexOf(savedWithoutTax, StringComparison.Ordinal) < untaxed.IndexOf("class=\"action-panel\"", StringComparison.Ordinal), "above the buttons");

        // No tax because no line is ticked for it: saving again would change nothing, so it is the plain sentence.
        var unticked = await AdviserPageAsync(Document(ClientInvoiceStatus.Draft, "Kanada", "ON", taxed: false, ticked: false));
        Assert.Contains(said, unticked);
        Assert.DoesNotContain(savedWithoutTax, unticked);

        // Nothing to correct: nothing said, taxed or not.
        foreach (var country in new[] { "CAN", "France" })
        {
            foreach (var taxed in new[] { true, false })
            {
                var fine = await AdviserPageAsync(Document(ClientInvoiceStatus.Draft, country, "ON", taxed));
                Assert.DoesNotContain("is not one iPro recognises", fine);
                Assert.DoesNotContain(savedWithoutTax, fine);
            }
        }
        // An issued document is a record: neither is said on it, and never on the client's page, which shares the file.
        foreach (var taxed in new[] { true, false })
        {
            var sent = await AdviserPageAsync(Document(ClientInvoiceStatus.Sent, "Kanada", "ON", taxed));
            Assert.DoesNotContain("is not one iPro recognises", sent);
            Assert.DoesNotContain(savedWithoutTax, sent);
            foreach (var status in new[] { ClientInvoiceStatus.Draft, ClientInvoiceStatus.Sent })
            {
                var clientsPage = await ClientPageAsync(Document(status, "Kanada", "ON", taxed));
                Assert.DoesNotContain("is not one iPro recognises", clientsPage);
                Assert.DoesNotContain(savedWithoutTax, clientsPage);
            }
        }
    }

    [Fact]
    public void The_stored_rows_are_corrected_at_start_up_and_the_client_portal_stores_Canada_too()
    {
        // Copied from the files (TESTS.md rule 7).
        Assert.Contains(
            "    await StartupGuard.RunStepAsync(\"StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync\", () => StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync(db), db, app.Logger);",
            Lock583.Read(@"src\IPRO.Web\Program.cs"));
        Assert.Contains("client.Country = IPRO.Entities.ClientCountries.Normalize(model.Country);", Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalProfileController.cs"));
        Assert.Contains("Country      = ClientCountries.Normalize(GetField(csv, \"Country\", \"Business Country\") ?? \"Canada\"),", Lock583.Read(@"src\IPRO.Utility\ContactImporter.cs"));
    }

    // ================================================================ D01-06: three zones that do not change clocks

    private static readonly DateTime January = new(2027, 1, 15, 18, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime July = new(2027, 7, 15, 18, 0, 0, DateTimeKind.Utc);

    // Every zone the Profile offers, in the list's order, with its hours from UTC in January and in July.
    private static readonly (string Label, double January, double July)[] NineZones =
    {
        ("(GMT-05:00) Eastern Time (US & Canada)", -5, -4),
        ("(GMT-06:00) Central Time (US & Canada)", -6, -5),
        ("(GMT-07:00) Mountain Time (US & Canada)", -7, -6),
        ("(GMT-08:00) Pacific Time (US & Canada)", -8, -7),
        ("(GMT-04:00) Atlantic Time (Canada)", -4, -3),
        ("(GMT-03:30) Newfoundland", -3.5, -2.5),
        ("(GMT-06:00) Saskatchewan (no clock change)", -6, -6),
        ("(GMT-07:00) Yukon (no clock change)", -7, -7),
        ("(GMT-07:00) British Columbia (no clock change)", -7, -7),
    };

    [Fact]
    public void The_three_new_zones_keep_one_offset_all_year_and_the_six_that_were_there_give_what_they_gave()
    {
        Assert.Equal("(GMT-06:00) Saskatchewan (no clock change)", AgentLocalTime.SaskatchewanTimeZone);
        Assert.Equal("(GMT-07:00) Yukon (no clock change)", AgentLocalTime.YukonTimeZone);
        Assert.Equal("(GMT-07:00) British Columbia (no clock change)", AgentLocalTime.BritishColumbiaTimeZone);

        foreach (var (label, january, july) in NineZones)
        {
            // A label the code does not know is read as Toronto (13:00 and 14:00 here): that is what failed before.
            Assert.True(January.AddHours(january) == AgentLocalTime.FromUtc(January, label), $"{label} in January: {AgentLocalTime.FromUtc(January, label):HH:mm}");
            Assert.True(July.AddHours(july) == AgentLocalTime.FromUtc(July, label), $"{label} in July: {AgentLocalTime.FromUtc(July, label):HH:mm}");
            var zone = AgentLocalTime.Zone(label);
            Assert.Equal(TimeSpan.FromHours(january), zone.GetUtcOffset(January));
            Assert.Equal(TimeSpan.FromHours(july), zone.GetUtcOffset(July));
        }

        // The adviser's wall clock back to the instant, on the two nights the other zones change (2027-03-14 and
        // 2027-11-07): half past two exists once, and is the same number of hours from UTC both times.
        foreach (var (label, hours) in new[] { (AgentLocalTime.SaskatchewanTimeZone, 6), (AgentLocalTime.YukonTimeZone, 7), (AgentLocalTime.BritishColumbiaTimeZone, 7) })
        {
            foreach (var night in new[] { new DateTime(2027, 3, 14, 2, 30, 0), new DateTime(2027, 11, 7, 1, 30, 0) })
            {
                var instant = AgentLocalTime.ToUtc(night, label);
                Assert.Equal(night.AddHours(hours), instant);
                Assert.Equal(night, AgentLocalTime.FromUtc(instant, label));
            }
        }
    }

    [Theory]
    [InlineData("America/Regina", -6)]
    [InlineData("Canada Central Standard Time", -6)]
    [InlineData("America/Phoenix", -7)]
    [InlineData("US Mountain Standard Time", -7)]
    public void Both_names_of_each_new_zone_are_found_on_this_machine_and_have_no_clock_change(string id, int hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(id);                     // throws when the machine does not know the name
        Assert.Equal(TimeSpan.FromHours(hours), zone.GetUtcOffset(January));
        Assert.Equal(TimeSpan.FromHours(hours), zone.GetUtcOffset(July));
        Assert.Equal(TimeSpan.FromHours(hours), zone.GetUtcOffset(new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc)));
    }

    private static string SystemId(string label) =>
        (string)typeof(AgentLocalTime).GetMethod("ToSystemTimeZoneId", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object?[] { label })!;

    private static List<string> Candidates(string id) =>
        ((IEnumerable<string>)typeof(AgentLocalTime).GetMethod("CandidateIds", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object?[] { id })!).ToList();

    [Fact]
    public void Each_new_label_maps_to_a_zone_with_a_Linux_name_and_a_Windows_name_and_never_to_Vancouver_or_Whitehorse()
    {
        Assert.Equal("America/Regina", SystemId(AgentLocalTime.SaskatchewanTimeZone));
        // Not Vancouver and not Whitehorse: an older time zone database still moves their clocks.
        Assert.Equal("America/Phoenix", SystemId(AgentLocalTime.BritishColumbiaTimeZone));
        Assert.Equal("America/Phoenix", SystemId(AgentLocalTime.YukonTimeZone));

        Assert.Equal(new[] { "America/Regina", "Canada Central Standard Time" }, Candidates("America/Regina"));
        Assert.Equal(new[] { "Canada Central Standard Time", "America/Regina" }, Candidates("Canada Central Standard Time"));
        Assert.Equal(new[] { "America/Phoenix", "US Mountain Standard Time" }, Candidates("America/Phoenix"));
        Assert.Equal(new[] { "US Mountain Standard Time", "America/Phoenix" }, Candidates("US Mountain Standard Time"));
        // The six that were there: the same pairs as before.
        Assert.Equal(new[] { "America/Toronto", "Eastern Standard Time" }, Candidates(SystemId("(GMT-05:00) Eastern Time (US & Canada)")));
        Assert.Equal(new[] { "America/Los_Angeles", "Pacific Standard Time" }, Candidates(SystemId("(GMT-08:00) Pacific Time (US & Canada)")));

        var source = Lock583.Read(@"src\IPRO.DataAccess\AgentLocalTime.cs");
        Assert.DoesNotContain("\"America/Vancouver\" =>", source);
        Assert.DoesNotContain("=> \"America/Vancouver\"", source);
        Assert.DoesNotContain("=> \"America/Whitehorse\"", source);

        // The name Google Calendar is given is one it knows, the same on Windows and on Linux.
        Assert.Equal("America/Regina", IPRO.Utility.GoogleCalendarService.GoogleTimeZoneName(AgentLocalTime.Zone(AgentLocalTime.SaskatchewanTimeZone)));
        Assert.Equal("America/Phoenix", IPRO.Utility.GoogleCalendarService.GoogleTimeZoneName(AgentLocalTime.Zone(AgentLocalTime.BritishColumbiaTimeZone)));
        Assert.Equal("America/Phoenix", IPRO.Utility.GoogleCalendarService.GoogleTimeZoneName(AgentLocalTime.Zone(AgentLocalTime.YukonTimeZone)));
    }

    private static string ShortLabel(Type controller, string label) =>
        (string)controller.GetMethod("GetShortTimeZoneLabel", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { label })!;

    [Fact]
    public void Every_place_that_lists_zones_knows_all_nine_so_none_falls_back_to_Eastern_without_a_word()
    {
        // The Profile's list: the six as they were, in their order, then the three.
        var options = IPRO.Web.Infrastructure.AgentTimeZoneHelper.Options;
        Assert.Equal(NineZones.Select(z => z.Label), options);
        Assert.Equal(AgentLocalTime.DefaultTimeZone, options[0]);

        var adminLabels = new HashSet<string>();
        foreach (var label in options)
        {
            var isDefault = label == AgentLocalTime.DefaultTimeZone;
            // AgentLocalTime: a known label is not passed through as if it were a zone's own name.
            Assert.NotEqual(label, SystemId(label));
            // SuperAdmin's clock label.
            var admin = IPRO.Admin.Infrastructure.AdminClock.Label(label);
            Assert.True(isDefault == (admin == "ET"), $"{label}: SuperAdmin's clock calls it \"{admin}\"");
            Assert.True(adminLabels.Add(admin), $"{label}: \"{admin}\" is another zone's label too");
            Assert.EndsWith(" " + admin, IPRO.Admin.Infrastructure.AdminClock.Format(January, label));
            // The words after a scheduled newsletter's or poll's time.
            foreach (var controller in new[] { typeof(IPRO.Web.Controllers.NewsletterController), typeof(IPRO.Web.Controllers.PollsController) })
            {
                var words = ShortLabel(controller, label);
                Assert.True(isDefault == (words == "Eastern"), $"{label}: {controller.Name} calls it \"{words}\"");
            }
        }

        Assert.Equal("CST", IPRO.Admin.Infrastructure.AdminClock.Label(AgentLocalTime.SaskatchewanTimeZone));
        Assert.Equal("MST", IPRO.Admin.Infrastructure.AdminClock.Label(AgentLocalTime.YukonTimeZone));
        Assert.Equal("PT (BC)", IPRO.Admin.Infrastructure.AdminClock.Label(AgentLocalTime.BritishColumbiaTimeZone));
        foreach (var controller in new[] { typeof(IPRO.Web.Controllers.NewsletterController), typeof(IPRO.Web.Controllers.PollsController) })
        {
            Assert.Equal("Saskatchewan time", ShortLabel(controller, AgentLocalTime.SaskatchewanTimeZone));
            Assert.Equal("Yukon time", ShortLabel(controller, AgentLocalTime.YukonTimeZone));
            Assert.Equal("British Columbia time", ShortLabel(controller, AgentLocalTime.BritishColumbiaTimeZone));
            Assert.Equal("Pacific", ShortLabel(controller, "(GMT-08:00) Pacific Time (US & Canada)"));
        }
    }

    [Fact]
    public void Sign_up_picks_the_new_zone_for_the_three_provinces_and_a_zone_the_server_knows_for_every_province()
    {
        var register = Lock583.Read(@"src\IPRO.Web\Views\Account\Register.cshtml");

        // Copied from the file.
        Assert.Contains("    'British Columbia': '(GMT-07:00) British Columbia (no clock change)',", register);
        Assert.Contains("    'Saskatchewan': '(GMT-06:00) Saskatchewan (no clock change)',", register);
        Assert.Contains("    'Yukon Territory': '(GMT-07:00) Yukon (no clock change)'", register);
        // And letter for letter the server's own labels.
        Assert.Contains($"'British Columbia': '{AgentLocalTime.BritishColumbiaTimeZone}'", register);
        Assert.Contains($"'Saskatchewan': '{AgentLocalTime.SaskatchewanTimeZone}'", register);
        Assert.Contains($"'Yukon Territory': '{AgentLocalTime.YukonTimeZone}'", register);
        // What they were filed under before.
        Assert.DoesNotContain("'British Columbia': '(GMT-08:00) Pacific Time (US & Canada)'", register);
        Assert.DoesNotContain("'Saskatchewan': '(GMT-06:00) Central Time (US & Canada)'", register);
        Assert.DoesNotContain("'Yukon Territory': '(GMT-07:00) Mountain Time (US & Canada)'", register);

        // Every province on the form has a zone, and each is one the Profile lists (so the server reads it).
        var map = Regex.Matches(register, @"^\s*'([A-Za-z ]+)': '(\(GMT[^']+)',?\s*$", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.Equal(13, map.Count);
        foreach (var (province, zone) in map)
            Assert.True(IPRO.Web.Infrastructure.AgentTimeZoneHelper.Options.Contains(zone), $"{province}: \"{zone}\" is not a zone the Profile lists");
        // The provinces the decision does not name keep the zone they had.
        Assert.Equal("(GMT-07:00) Mountain Time (US & Canada)", map["Alberta"]);
        Assert.Equal("(GMT-06:00) Central Time (US & Canada)", map["Manitoba"]);
        Assert.Equal("(GMT-05:00) Eastern Time (US & Canada)", map["Ontario"]);
        Assert.Equal("(GMT-03:30) Newfoundland", map["Newfoundland"]);
    }

    // ================================================================ W05-08: who a group send reaches

    private static Client Contact(int id, string first, string last, bool subscribed, bool optedOut = false, string? email = null) => new()
    {
        Id = id, AgentUserId = 7, FirstName = first, LastName = last, Email = email ?? $"c{id}@example.test",
        IsNewsletterSubscribed = subscribed, EmailOptOutAt = optedOut ? new DateTime(2026, 11, 20, 15, 0, 0, DateTimeKind.Utc) : null
    };

    [Fact]
    public void A_non_subscriber_is_someone_with_an_address_who_has_not_subscribed_and_has_not_opted_out()
    {
        Assert.True(GroupSendAudience.IsNotSubscribed(Contact(1, "Ned", "Four", subscribed: false)));
        Assert.False(GroupSendAudience.IsNotSubscribed(Contact(2, "Sue", "One", subscribed: true)));
        Assert.False(GroupSendAudience.IsNotSubscribed(Contact(3, "Olga", "Six", subscribed: false, optedOut: true)));   // opted out: never reached, so never "left out"
        Assert.False(GroupSendAudience.IsNotSubscribed(Contact(4, "No", "Address", subscribed: false, email: "")));
        Assert.True(GroupSendAudience.HasOptedOut(Contact(3, "Olga", "Six", subscribed: false, optedOut: true)));
        Assert.False(GroupSendAudience.HasOptedOut(Contact(1, "Ned", "Four", subscribed: false)));

        // The owner's own example, and the one-person form.
        Assert.Equal("14 of these 40 have not subscribed to your mailings", GroupSendAudience.NotSubscribedSentence(14, 40));
        Assert.Equal("1 of these 40 has not subscribed to your mailings", GroupSendAudience.NotSubscribedSentence(1, 40));
        Assert.Equal("{0} of these {1} has not subscribed to your mailings", GroupSendAudience.NotSubscribedOne);
        Assert.Equal("{0} of these {1} have not subscribed to your mailings", GroupSendAudience.NotSubscribedMany);
    }

    [Fact]
    public void One_person_picked_by_hand_is_reached_exactly_as_before()
    {
        // The default lives in the group actions; IsSuppressed answers as it always did.
        var consent = new EmailConsentService(null!, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var notSubscribed = Contact(1, "Ned", "Four", subscribed: false);
        Assert.False(consent.IsSuppressed(notSubscribed, EmailChannel.ELetter));
        Assert.False(consent.IsSuppressed(notSubscribed, EmailChannel.DripCampaign));
        Assert.False(consent.IsSuppressed(notSubscribed, EmailChannel.ECard));
        Assert.True(consent.IsSuppressed(notSubscribed, EmailChannel.Newsletter));
        Assert.True(consent.IsSuppressed(notSubscribed, EmailChannel.Poll));
        var optedOut = Contact(3, "Olga", "Six", subscribed: false, optedOut: true);
        foreach (var channel in Enum.GetValues<EmailChannel>()) Assert.True(consent.IsSuppressed(optedOut, channel));
    }

    private static IPRO.Web.Models.CampaignDetailsViewModel Campaign() => new()
    {
        Campaign = new DripCampaign { Id = 5, AgentUserId = 7, Name = "Welcome series", Description = "Three emails for a new client", IsActive = true },
        Groups = { new IPRO.Web.Models.CampaignGroupSummary { Id = 12, Name = "Renewals", ClientCount = 40, SubscriberCount = 26 } }
    };

    [Fact]
    public async Task The_campaign_page_says_how_many_were_left_out_and_offers_one_way_to_enroll_them_too()
    {
        const string notice = "14 of these 40 have not subscribed to your mailings, so they were not enrolled.";
        var waiting = new Dictionary<string, object>
        {
            [IPRO.Web.Controllers.CampaignsController.LeftOutNoticeKey] = notice,
            [IPRO.Web.Controllers.CampaignsController.LeftOutGroupKey] = "12"
        };
        var page = await PortalScreens637Tests.RenderAsync("~/Views/Campaigns/Details.cshtml", "/portal/Campaigns/Details/5", Campaign(), new Dictionary<string, object?>(), user: Adviser(), tempData: waiting);

        Assert.Contains("<div class=\"fw-semibold\">" + notice + "</div>", page);
        Assert.Contains("You know your own contacts: include them only if they agreed to receive your emails.", page);
        // One form: the same action, the same group, with the adviser's choice to include them.
        Assert.Equal(1, Count(page, "name=\"includeNotSubscribed\""));
        Assert.Contains("<input type=\"hidden\" name=\"includeNotSubscribed\" value=\"true\" />", page);
        Assert.Contains("<input type=\"hidden\" name=\"clientCategoryId\" value=\"12\" />", page);
        Assert.Contains("<button class=\"btn btn-outline-dark\" type=\"submit\">Enroll them too</button>", page);
        var form = page[page.IndexOf(notice, StringComparison.Ordinal)..];
        form = form[..form.IndexOf("</form>", StringComparison.Ordinal)];
        Assert.Contains("method=\"post\"", form);
        Assert.Contains("__RequestVerificationToken", form);
        // At the top of the page, before the steps.
        Assert.True(page.IndexOf(notice, StringComparison.Ordinal) < page.IndexOf("Email Steps", StringComparison.Ordinal));
        // And said before the press, under the group box.
        Assert.Contains("Enrolls the people in the group who subscribed to your mailings.", page);

        // Nothing left out: no notice and no such button.
        var plain = await PortalScreens637Tests.RenderAsync("~/Views/Campaigns/Details.cshtml", "/portal/Campaigns/Details/5", Campaign(), new Dictionary<string, object?>(), user: Adviser());
        Assert.DoesNotContain("includeNotSubscribed", plain);
        Assert.DoesNotContain("Enroll them too", plain);
        Assert.Contains("<button class=\"btn btn-success\" type=\"submit\">Enroll Group</button>", plain);
    }

    // The e-letter page with three subscribers, two people who never subscribed and one who opted out of all email.
    private static async Task<string> LetterPageAsync()
    {
        var clients = new List<Client>
        {
            Contact(1, "Sue", "One", subscribed: true),
            Contact(2, "Ned", "Four", subscribed: false),
            Contact(3, "Sam", "Two", subscribed: true),
            Contact(4, "Olga", "Six", subscribed: false, optedOut: true),
            Contact(5, "Kim", "Three", subscribed: true),
            Contact(6, "Kim", "Five", subscribed: false),
        };
        return await PortalScreens637Tests.RenderAsync<object?>("~/Views/ELetters/Create.cshtml", "/portal/ELetters/Create", null,
            new Dictionary<string, object?> { ["Clients"] = clients, ["AgentNow"] = new DateTime(2026, 12, 1, 10, 0, 0) }, user: Adviser());
    }

    [Fact]
    public async Task The_letter_page_marks_each_person_as_a_subscriber_a_non_subscriber_or_opted_out()
    {
        var page = await LetterPageAsync();

        Assert.Equal(3, Count(page, "data-audience=\"subscribed\""));
        Assert.Equal(2, Count(page, "data-audience=\"not-subscribed\""));
        Assert.Equal(1, Count(page, "data-audience=\"opted-out\""));
        Assert.Matches("data-search=\"ned four c2@example.test\" data-audience=\"not-subscribed\"", page);
        Assert.Matches("data-search=\"olga six c4@example.test\" data-audience=\"opted-out\"", page);
        Assert.Matches("data-search=\"sue one c1@example.test\" data-audience=\"subscribed\"", page);
        // Nobody is ticked when the page opens, and the note waits, hidden, with its one button.
        Assert.DoesNotContain("checked=\"checked\" />", page[page.IndexOf("class=\"client-checklist", StringComparison.Ordinal)..page.IndexOf("id=\"sendNow\"", StringComparison.Ordinal)]);
        Assert.Matches("<div id=\"leftOutNote\" class=\"alert alert-warning py-2 px-3 mb-2\" role=\"status\" hidden\\s", page);
        Assert.Contains("You know your own contacts: include them only if they agreed to receive your emails.", page);
        Assert.Contains("<button type=\"button\" id=\"selectNotSubscribed\" class=\"btn btn-sm btn-outline-dark mt-2\">Select them too</button>", page);
        Assert.Contains("<button type=\"button\" id=\"selectAllClients\" class=\"btn btn-sm btn-link p-0\">Select all</button>", page);
    }

    [Fact]
    public async Task Select_all_ticks_the_subscribers_says_how_many_it_left_out_and_Select_them_too_ticks_those()
    {
        // The page as the server draws it, opened in Edge. The preview frame asks the server for the letter; a page
        // on disk has no server, so the frame is made a plain box (the script only sets its address).
        var fragment = (await LetterPageAsync()).Replace("<iframe id=\"letterPreview\"", "<div id=\"letterPreview\"").Replace("</iframe>", "</div>");
        var html = "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Write a Letter</title>" +
                   "<link rel=\"stylesheet\" href=\"https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/css/bootstrap.min.css\"></head><body><main>" + fragment + "</main></body></html>";
        var file = PublicSitePages.WriteToDisk(html, "letter-select-all-w0508");
        try
        {
            await using var edge = await HeadlessEdge.StartAsync();
            await edge.SetViewportAsync(1280, 900);
            await edge.OpenAsync(file);

            async Task<string[]> TickedAsync() => JsonSerializer.Deserialize<string[]>((await edge.EvaluateAsync<string>(
                "JSON.stringify(Array.prototype.map.call(document.querySelectorAll('.client-check:checked'),function(c){return c.getAttribute('data-name');}))"))!)!;
            Task<bool> NoteHiddenAsync() => edge.EvaluateAsync<bool>("document.getElementById('leftOutNote').hidden");
            Task<bool> NoteShownAsync() => edge.EvaluateAsync<bool>("document.getElementById('leftOutNote').offsetParent!==null");
            Task<string?> NoteAsync() => edge.EvaluateAsync<string>("document.getElementById('leftOutText').textContent");
            Task<int> ClickAsync(string id) => edge.EvaluateAsync<int>("(document.getElementById('" + id + "').click(),1)");
            Task<int> SearchAsync(string words) => edge.EvaluateAsync<int>(
                "(function(){var s=document.getElementById('clientSearch');s.value='" + words + "';s.dispatchEvent(new Event('input'));return 1;})()");

            // As it opens: nobody ticked, nothing said.
            Assert.Empty(await TickedAsync());
            Assert.True(await NoteHiddenAsync());
            Assert.False(await NoteShownAsync());

            // Select all: the three subscribers. It used to tick all six.
            await ClickAsync("selectAllClients");
            Assert.Equal(new[] { "Sue One", "Sam Two", "Kim Three" }, await TickedAsync());
            Assert.False(await NoteHiddenAsync());
            Assert.True(await NoteShownAsync());
            Assert.Equal("2 of these 5 have not subscribed to your mailings, so they were not selected.", await NoteAsync());

            // The one way to include them. The person who opted out of all email is ticked by neither button.
            await ClickAsync("selectNotSubscribed");
            Assert.Equal(new[] { "Sue One", "Ned Four", "Sam Two", "Kim Three", "Kim Five" }, await TickedAsync());
            Assert.True(await NoteHiddenAsync());

            // Clear all, then one non-subscriber ticked by hand (as it always worked), then Select all: one left out.
            await ClickAsync("clearAllClients");
            Assert.Empty(await TickedAsync());
            Assert.True(await NoteHiddenAsync());
            await ClickAsync("client_2");
            Assert.Equal(new[] { "Ned Four" }, await TickedAsync());
            await ClickAsync("selectAllClients");
            Assert.Equal(new[] { "Sue One", "Ned Four", "Sam Two", "Kim Three" }, await TickedAsync());
            Assert.Equal("1 of these 5 has not subscribed to your mailings, so they were not selected.", await NoteAsync());
            // Ticking the last one by hand: nobody is left out, and the note goes.
            await ClickAsync("client_6");
            Assert.True(await NoteHiddenAsync());
            // Someone who opted out can still be ticked by hand, as before (the send itself refuses them).
            await ClickAsync("client_4");
            Assert.Contains("Olga Six", await TickedAsync());

            // With the search narrowing the list, the buttons and the numbers are about the people shown.
            await ClickAsync("clearAllClients");
            await SearchAsync("kim");
            await ClickAsync("selectAllClients");
            Assert.Equal(new[] { "Kim Three" }, await TickedAsync());
            Assert.Equal("1 of these 2 has not subscribed to your mailings, so they were not selected.", await NoteAsync());
            await ClickAsync("selectNotSubscribed");
            Assert.Equal(new[] { "Kim Three", "Kim Five" }, await TickedAsync());
            Assert.True(await NoteHiddenAsync());
        }
        finally
        {
            HeadlessEdge.DeleteFolder(Path.GetDirectoryName(file)!);
        }
    }

    [Fact]
    public void The_e_card_page_and_its_controller_are_as_they_were()
    {
        // Decision 2 leaves e-cards alone: a greeting is not a marketing mailing.
        var card = Lock583.Read(@"src\IPRO.Web\Views\ECards\Create.cshtml");
        foreach (var absent in new[] { "data-audience", "leftOutNote", "selectNotSubscribed", "GroupSendAudience", "not subscribed", "Select them too", "shownRows" })
            Assert.DoesNotContain(absent, card);
        // Its Select all still ticks every row the search shows (copied from the file).
        Assert.Contains("    document.querySelectorAll('.client-row:not([style*=\"none\"]) input[type=checkbox]').forEach(function (cb) { cb.checked = true; });", card);

        var cards = Lock583.Read(@"src\IPRO.Web\Controllers\ECardsController.cs");
        Assert.DoesNotContain("GroupSendAudience", cards);
        Assert.DoesNotContain("includeNotSubscribed", cards);

        // The letter page no longer has that line; its Select all goes through the rows' audience.
        var letter = Lock583.Read(@"src\IPRO.Web\Views\ELetters\Create.cshtml");
        Assert.DoesNotContain("document.querySelectorAll('.client-row:not([style*=\"none\"]) input[type=checkbox]').forEach(function (cb) { cb.checked = true; });", letter);
        Assert.Contains("    shownRows('subscribed').forEach(function (row) { box(row).checked = true; });", letter);
        // Sending a letter is unchanged on the server: whoever is ticked, by a button or by hand.
        var letters = Lock583.Read(@"src\IPRO.Web\Controllers\ELettersController.cs");
        Assert.DoesNotContain("GroupSendAudience", letters);
        Assert.DoesNotContain("IsNewsletterSubscribed", letters);
    }
}
