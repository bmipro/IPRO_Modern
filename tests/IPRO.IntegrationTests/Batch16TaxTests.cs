using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// iPro batch 16, group P: tax by province and country.
//
//   TODO 707 (2)  The business's own country was read as "Canada" or "CA" only: a "CAN" business's client with no
//                 province was invoiced with no tax.
//   TODO 707 (3)  The client Province list had no NT, NU or YT, and a stored province not on it was lost on save.
//   TODO 707 (4)  The country note (about invoice tax) showed to advisers without Client Invoicing.
//   TODO 707 (5)  "PEI", "NFLD", "PQ", "NWT" were not read as provinces.
//   A01-06        iPro's own sales tax read "CAN" and "CDN" as outside Canada (decision 32), and the SuperAdmin adviser
//                 form took any country and province.
public class Batch16TaxTests
{
    private static readonly ProvinceTaxRate[] Rates =
    {
        new() { ProvinceCode = "ON", ProvinceName = "Ontario", TaxLabel = "13% HST", Rate = 0.13m, IsActive = true },
        new() { ProvinceCode = "AB", ProvinceName = "Alberta", TaxLabel = "5% GST", Rate = 0.05m, IsActive = true },
        new() { ProvinceCode = "PE", ProvinceName = "Prince Edward Island", TaxLabel = "15% HST", Rate = 0.15m, IsActive = true },
        new() { ProvinceCode = "NL", ProvinceName = "Newfoundland and Labrador", TaxLabel = "15% HST", Rate = 0.15m, IsActive = true },
    };

    private static Client Buyer(string province, string country = "Canada") =>
        new() { Id = 41, FirstName = "Lena", LastName = "Park", Email = "lena@example.com", Province = province, Country = country };

    private static AgentUser Business(string province, string country) =>
        new() { CompanyName = "Harbour Bookkeeping", Province = province, Country = country };

    // ================================================================ TODO 707 (2)

    [Theory]
    [InlineData("CAN")]
    [InlineData("can")]
    [InlineData(" CDN ")]
    [InlineData("Ontario, Canada")]
    public void A_CAN_or_CDN_business_taxes_a_client_with_no_province_at_its_own_rate(string businessCountry)
    {
        var rule = ClientInvoiceTaxRules.Resolve(Buyer(""), Business("ON", businessCountry), Rates);

        Assert.Equal((0.13m, "ON 13% HST", ClientInvoiceTaxRules.FromBusiness), (rule.Rate, rule.Region, rule.Source));   // before: 0, no tax
    }

    [Fact]
    public void A_business_outside_Canada_still_lends_no_rate()
    {
        var rule = ClientInvoiceTaxRules.Resolve(Buyer(""), Business("ON", "France"), Rates);
        Assert.Equal((0m, ClientInvoiceTaxRules.None), (rule.Rate, rule.Source));
    }

    // ================================================================ TODO 707 (5)

    [Theory]
    [InlineData("PEI", "PE")]
    [InlineData("p.e.i.", "PE")]
    [InlineData("NFLD", "NL")]
    [InlineData("Newfoundland & Labrador", "NL")]
    [InlineData("Labrador", "NL")]
    [InlineData("NWT", "NT")]
    [InlineData("PQ", "QC")]
    public void The_common_short_forms_read_as_their_province(string typed, string code)
    {
        Assert.Equal(code, CanadianProvinces.Normalize(typed));
        Assert.True(CanadianProvinces.IsOne(typed));
        Assert.True(ClientInvoiceTaxRules.IsCanadianProvince(typed));
    }

    [Fact]
    public void A_PEI_client_is_taxed_at_the_Island_rate()
    {
        var rule = ClientInvoiceTaxRules.Resolve(Buyer("PEI"), Business("ON", "Canada"), Rates);
        Assert.Equal((0.15m, "PE 15% HST", ClientInvoiceTaxRules.FromClient), (rule.Rate, rule.Region, rule.Source));   // before: 0, "use the two-letter code"

        // "Ont" stays unread, as TwelfthBatch683DTests pins.
        Assert.False(CanadianProvinces.IsOne("Ont"));
    }

    // ================================================================ A01-06: iPro's own tax reading

    [Theory]
    [InlineData("CDN")]
    [InlineData(" cdn ")]
    [InlineData("CAN")]
    [InlineData("Can")]
    public void A_CAN_or_CDN_adviser_is_in_Canada_for_iPros_own_tax(string country)
    {
        Assert.True(TaxAddress.IsCanada(country));                                // before: false, sold tax-free
        Assert.NotNull(TaxAddress.Problem(country, "Ontaro"));                     // a Canadian address needs a real province
        Assert.Null(TaxAddress.Problem(country, "Ontario"));
        Assert.True(TaxAddress.Suspicious(country, ""));                           // Canadian, with no province
        Assert.False(TaxAddress.Suspicious(country, "Ontario"));                   // before: "outside Canada with a Canadian province"
    }

    [Theory]
    [InlineData("United States")]
    [InlineData("Other")]
    [InlineData("Kanada")]
    public void A_country_that_is_not_Canada_is_still_not_Canada_for_iPros_own_tax(string country)
    {
        Assert.False(TaxAddress.IsCanada(country));
        Assert.Null(TaxAddress.Problem(country, "Texas"));
    }

    // ================================================================ A01-06: the SuperAdmin adviser form

    private static async Task<(int Id, IActionResult Result)> AdminEditAsync(TestDatabase testDb, string storedCountry, string postedCountry, string postedProvince)
    {
        int id;
        await using (var seed = testDb.CreateContext())
        {
            var rule = new BillingRule { PackageName = ($"B16P-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
            seed.Add(rule);
            await seed.SaveChangesAsync();
            var tag = Guid.NewGuid().ToString("N")[..10];
            var adviser = new AgentUser
            {
                UserName = $"b16p-{tag}", Email = $"b16p-{tag}@example.com", FirstName = "Noor", LastName = "Haddad", CompanyName = "Haddad Planning",
                DomainName = $"b16p-{tag}.247advisers.com", City = "Toronto", Province = "Ontario", PostalCode = "M5V 1A1", Country = storedCountry,
                Phone = "416-555-0100", BusinessType = "Insurance", PackageId = rule.Id, IsActive = true
            };
            seed.Add(adviser);
            await seed.SaveChangesAsync();
            id = adviser.Id;
        }

        await using var db = testDb.CreateContext();
        var agent = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
        var uow = new UnitOfWork(db);
        var controller = Lock583.Prepare(new IPRO.Admin.Controllers.AgentsController(
                new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, null!,
                new PasswordHasher<AgentUser>(), NullLogger<IPRO.Admin.Controllers.AgentsController>.Instance, new NoAudit(), db,
                new ServiceCollection().BuildServiceProvider()),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));
        var result = await controller.Edit(id, new IPRO.Admin.Models.AgentEditViewModel
        {
            Id = id, UserName = agent.UserName, Email = agent.Email, FirstName = agent.FirstName, LastName = agent.LastName,
            CompanyName = agent.CompanyName, City = agent.City, Province = postedProvince, PostalCode = agent.PostalCode, Country = postedCountry,
            Phone = agent.Phone, BusinessType = agent.BusinessType, PackageId = agent.PackageId, DomainName = agent.DomainName, IsActive = agent.IsActive
        });
        return (id, result);
    }

    private static async Task<AgentUser> StoredAsync(TestDatabase testDb, int id)
    {
        await using var db = testDb.CreateContext();
        return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    [Fact]
    public async Task The_admin_adviser_form_refuses_Canada_with_a_misspelled_province()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);

        var (id, result) = await AdminEditAsync(testDb, storedCountry: "Canada", postedCountry: "Canada", postedProvince: "Ontaro");

        Assert.IsType<ViewResult>(result);                                         // before: saved, and checkout refused later
        Assert.Contains("Choose a Canadian province or territory from the list", Lock583.Error(result));
        Assert.Equal("Ontario", (await StoredAsync(testDb, id)).Province);
    }

    [Fact]
    public async Task The_admin_adviser_form_refuses_a_new_country_that_is_not_on_its_list()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);

        var (id, result) = await AdminEditAsync(testDb, storedCountry: "Canada", postedCountry: "Kanada", postedProvince: "Ontario");

        Assert.IsType<ViewResult>(result);
        Assert.Equal("Choose the country from the list.", Lock583.Error(result));
        Assert.Equal("Canada", (await StoredAsync(testDb, id)).Country);
    }

    [Fact]
    public async Task The_admin_adviser_form_keeps_a_stored_country_that_is_not_on_its_list()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);

        // Saved before the list: shown "(as typed)" and posted back unchanged, so the rest of the form still saves.
        var (id, result) = await AdminEditAsync(testDb, storedCountry: "CDN", postedCountry: "CDN", postedProvince: "Ontario");

        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("CDN", (await StoredAsync(testDb, id)).Country);
    }

    [Fact]
    public async Task The_admin_adviser_form_keeps_a_stored_country_saved_with_a_trailing_space()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);

        // The "(as typed)" option posts the stored value as it is, space included; the POST trims it before the check.
        var (_, result) = await AdminEditAsync(testDb, storedCountry: "CDN ", postedCountry: "CDN ", postedProvince: "Ontario");

        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
    }

    [Fact]
    public void The_admin_adviser_form_starts_the_country_list_empty_so_a_blank_country_is_not_saved_as_Canada()
    {
        var form = Lock583.Read(@"src\IPRO.Admin\Views\Agents\Edit.cshtml");
        var select = form.IndexOf("<select asp-for=\"Country\"", StringComparison.Ordinal);
        Assert.True(select >= 0);
        var firstOption = form.IndexOf("<option", select, StringComparison.Ordinal);
        Assert.Equal(firstOption, form.IndexOf("<option value=\"\">Choose the country</option>", select, StringComparison.Ordinal));
    }

    [Fact]
    public void CAN_and_CDN_advisers_are_taxed_at_checkout_and_listed_on_the_drift_report()
    {
        // Decision 32 at checkout: CalculateTaxAsync reads Canada through TaxAddress, as the drift report does.
        var billing = Lock583.Read(@"src\IPRO.Billing\PayPalBillingService.cs");
        Assert.Contains("if (!TaxAddress.IsCanada(country))", billing);
        Assert.DoesNotContain("!country.Equals(\"CA\", StringComparison.OrdinalIgnoreCase)", billing);

        var rates = new[] { new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", TaxLabel = "HST", Rate = 0.13m, IsActive = true } };
        Assert.Equal((0.13m, "ON HST"), SubscriptionTaxDrift.Today("CDN", "on", rates));
        Assert.Equal((0.13m, "ON HST"), SubscriptionTaxDrift.Today("can", "Ontario", rates));
        Assert.Equal((0m, "France"), SubscriptionTaxDrift.Today("France", "Ontario", rates));
        Assert.Equal("NL", PayPalBillingService.NormalizeProvince("Newfoundland & Labrador"));
        Assert.Equal("NL", PayPalBillingService.NormalizeProvince("labrador"));
    }

    [Fact]
    public void The_admin_adviser_form_offers_the_country_and_province_as_lists()
    {
        var form = Lock583.Read(@"src\IPRO.Admin\Views\Agents\Edit.cshtml");
        Assert.Contains("<select asp-for=\"Country\" class=\"form-select\" required>", form);
        Assert.Contains("<select asp-for=\"Province\" class=\"form-select\" required>", form);
        Assert.DoesNotContain("<input asp-for=\"Country\"", form);
        Assert.DoesNotContain("<input asp-for=\"Province\"", form);
        Assert.Contains("@Model.Country (as typed)", form);
        Assert.Contains("@Model.Province (as typed)", form);

        // Every province on the list is one iPro's own tax reads.
        Assert.All(IPRO.Admin.Controllers.AgentsController.AdviserProvinceOptions, p => Assert.True(TaxAddress.IsCanadianProvince(p), p));
        Assert.Equal(13, IPRO.Admin.Controllers.AgentsController.AdviserProvinceOptions.Length);
    }

    // ================================================================ TODO 707 (3) and (4): the client pages

    private static ClaimsPrincipal Adviser() => Lock583.User(new Claim(ClaimTypes.NameIdentifier, "7"));

    private static Task<string> ClientEditAsync(string country, string province, bool? invoicing)
    {
        var viewData = new Dictionary<string, object?>();
        if (invoicing is { } included)
            viewData["InvoicingAccess"] = new PackageFeatureAccess { FeatureCode = PackageFeatureCodes.ClientInvoicing, IsIncluded = included };
        return PortalScreens637Tests.RenderAsync("~/Views/Clients/Edit.cshtml", "/portal/Clients/Edit/41",
            new Client { Id = 41, AgentUserId = 7, FirstName = "Lena", LastName = "Park", Email = "lena@example.com", Country = country, Province = province },
            viewData, user: Adviser());
    }

    [Fact]
    public async Task The_client_province_list_has_the_territories_and_keeps_a_stored_province_as_typed()
    {
        var page = await ClientEditAsync("Canada", "Ontario", invoicing: true);
        Assert.Contains("selected=\"selected\">Ontario (as typed)</option>", page);   // before: matched nothing, saved as ""
        Assert.Contains(">NT</option>", page);
        Assert.Contains(">NU</option>", page);
        Assert.Contains(">YT</option>", page);

        var listed = await ClientEditAsync("Canada", "YT", invoicing: true);
        Assert.DoesNotContain("(as typed)", listed);
        Assert.Contains("selected=\"selected\">YT</option>", listed);

        var create = await PortalScreens637Tests.RenderAsync("~/Views/Clients/Create.cshtml", "/portal/Clients/Create", new Client(), new Dictionary<string, object?>(), user: Adviser());
        Assert.Contains(">YT</option>", create);
        Assert.DoesNotContain("(as typed)", create);
    }

    [Fact]
    public async Task The_country_note_shows_only_to_an_adviser_with_Client_Invoicing()
    {
        const string note = "is not one iPro recognises";
        Assert.Contains(note, await ClientEditAsync("Kanada", "ON", invoicing: true));
        Assert.DoesNotContain(note, await ClientEditAsync("Kanada", "ON", invoicing: false));   // before: shown to everyone

        // Both pages are gated, and the controller tells each of them (Details, Edit, and Edit's two re-renders).
        foreach (var view in new[] { @"src\IPRO.Web\Views\Clients\Details.cshtml", @"src\IPRO.Web\Views\Clients\Edit.cshtml" })
            Assert.Contains("(ViewBag.InvoicingAccess as IPRO.Business.Interfaces.PackageFeatureAccess)?.IsIncluded != false", Lock583.Read(view));
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\ClientsController.cs");
        // Four since batch 31 (X05-01): Edit also comes back as typed when the contact lock is busy.
        Assert.Equal(4, controller.Split("ViewBag.InvoicingAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientInvoicing);").Length - 1);
    }

    private sealed class NoAudit : IAdminAuditLogService
    {
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details) => Task.CompletedTask;
    }
}
