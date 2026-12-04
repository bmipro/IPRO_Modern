using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 17, group W: adviser screens that answered 500 and lost what was typed (an over-long
// invoice line, notes or amount; a calendar month out of range; a long form description; a long ticket subject), and
// team members kept out of the owner's referral rewards and credit notes. Each test runs the real controller against
// a real MySQL database. The test database is built from the EF model (longtext where production has varchar), so a
// test that posts too much proves the controller refuses it, not that MySQL does.
public class Batch17ScreensTests
{
    // ---- W04-19: client invoices ----------------------------------------------------------------------

    [Fact]
    public async Task An_invoice_line_description_over_500_characters_comes_back_as_typed_with_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db);
        var longText = new string('d', 501);
        var model = Order(clientId, longText);

        var view = Assert.IsType<ViewResult>(await Invoices(db, agentId).Create(model));
        Assert.Equal("Edit", view.ViewName);
        var returned = Assert.IsType<ClientInvoiceEditViewModel>(view.Model);
        Assert.Equal(longText, returned.LineItems[0].Description);                       // nothing typed is lost
        Assert.False(view.ViewData.ModelState.IsValid);
        Assert.True(view.ViewData.ModelState.ContainsKey("LineItems[0].Description"));
        Assert.False(await db.ClientInvoices.AnyAsync(i => i.AgentUserId == agentId));
    }

    [Fact]
    public async Task An_invoice_line_description_of_exactly_500_characters_still_saves()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db);

        Assert.IsType<RedirectToActionResult>(await Invoices(db, agentId).Create(Order(clientId, new string('d', 500))));
        var line = await db.ClientInvoiceLineItems.AsNoTracking().SingleAsync(l => l.ClientInvoice.AgentUserId == agentId);
        Assert.Equal(500, line.Description.Length);
    }

    [Fact]
    public async Task Invoice_notes_over_2000_characters_on_an_edit_come_back_and_the_saved_draft_is_unchanged()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db);
        Assert.IsType<RedirectToActionResult>(await Invoices(db, agentId).Create(Order(clientId, "Annual review", notes: "Thank you.")));
        var invoiceId = await db.ClientInvoices.Where(i => i.AgentUserId == agentId).Select(i => i.Id).SingleAsync();
        db.ChangeTracker.Clear();

        var longNotes = new string('n', 2001);
        var view = Assert.IsType<ViewResult>(await Invoices(db, agentId).Edit(invoiceId, Order(clientId, "Annual review", notes: longNotes)));
        Assert.Equal(longNotes, Assert.IsType<ClientInvoiceEditViewModel>(view.Model).Notes);
        Assert.True(view.ViewData.ModelState.ContainsKey(nameof(ClientInvoiceEditViewModel.Notes)));
        await using var fresh = testDb.CreateContext();
        Assert.Equal("Thank you.", (await fresh.ClientInvoices.SingleAsync(i => i.Id == invoiceId)).Notes);
    }

    [Fact]
    public async Task An_amount_larger_than_an_invoice_can_hold_comes_back_with_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db);

        var view = Assert.IsType<ViewResult>(await Invoices(db, agentId).Create(Order(clientId, "Consulting", unitPrice: 100_000_000m)));
        Assert.False(view.ViewData.ModelState.IsValid);
        Assert.Contains(view.ViewData.ModelState[string.Empty]!.Errors, e => e.ErrorMessage.Contains("larger than an invoice can hold"));
        Assert.False(await db.ClientInvoices.AnyAsync(i => i.AgentUserId == agentId));
    }

    [Fact]
    public async Task A_line_with_quantity_0_is_sized_as_the_1_it_is_saved_as()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db);
        var order = Order(clientId, "Consulting", unitPrice: 90_000_000m);
        order.LineItems[0].Quantity = 0;   // saved as 1 (ClientInvoiceMath.LineGross), so the line is 90,000,000

        // Batch 17 review: the check counted it as 0 and let the save fail on the column.
        var view = Assert.IsType<ViewResult>(await Invoices(db, agentId).Create(order));
        Assert.Contains(view.ViewData.ModelState[string.Empty]!.Errors, e => e.ErrorMessage.Contains("larger than an invoice can hold"));
        Assert.False(await db.ClientInvoices.AnyAsync(i => i.AgentUserId == agentId));
    }

    [Fact]
    public void The_invoice_editor_limits_the_description_and_the_notes_as_they_are_typed()
    {
        Assert.Contains("value=\"@line.Description\" maxlength=\"500\" placeholder=", Read(@"src\IPRO.Web\Views\Shared\_InvoiceLinesEditor.cshtml"));
        Assert.Contains("<textarea id=\"f-Notes\" name=\"Notes\" class=\"form-control\" rows=\"3\" maxlength=\"2000\">", Read(@"src\IPRO.Web\Views\ClientInvoices\Edit.cshtml"));
    }

    // ---- W02-12: the calendar -------------------------------------------------------------------------

    [Theory]
    [InlineData(2026, 13)]
    [InlineData(2026, 0)]
    [InlineData(0, 5)]
    [InlineData(9999, 12)]
    [InlineData(1, 1)]
    [InlineData(null, -3)]
    public async Task A_calendar_month_or_year_out_of_range_opens_this_month(int? year, int? month)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b17cal");
        var controller = Clients(db, agentId);

        Assert.IsType<ViewResult>(await controller.Calendar(year, month));
        var today = (DateTime)controller.ViewBag.Today;
        Assert.Equal(new DateTime(today.Year, today.Month, 1), (DateTime)controller.ViewBag.MonthStart);
    }

    [Fact]
    public async Task A_calendar_month_in_range_still_opens_that_month()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b17cal");

        var controller = Clients(db, agentId);
        Assert.IsType<ViewResult>(await controller.Calendar(2027, 3));
        Assert.Equal(new DateTime(2027, 3, 1), (DateTime)controller.ViewBag.MonthStart);
        var december = Clients(db, agentId);
        Assert.IsType<ViewResult>(await december.Calendar(2100, 12));
        Assert.Equal(new DateTime(2101, 1, 1), (DateTime)december.ViewBag.NextMonth);
    }

    // ---- W02-13: forms --------------------------------------------------------------------------------

    [Fact]
    public async Task A_form_description_over_2000_characters_comes_back_with_its_questions_and_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b17frm");
        var model = FormModel(new string('c', 2001));

        var view = Assert.IsType<ViewResult>(await Forms(db, agentId).Create(model));
        var returned = Assert.IsType<FormBuilderViewModel>(view.Model);
        Assert.Equal(2001, returned.Description.Length);
        Assert.Equal(new[] { "Your name", "Best time to call" }, returned.Fields.Select(f => f.Label).ToArray());   // the questions typed are kept
        Assert.True(view.ViewData.ModelState.ContainsKey(nameof(FormBuilderViewModel.Description)));
        Assert.False(await db.WebsiteForms.AnyAsync(f => f.AgentUserId == agentId));
    }

    [Fact]
    public async Task A_form_description_of_exactly_2000_characters_still_saves()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b17frm");

        Assert.IsType<RedirectToActionResult>(await Forms(db, agentId).Create(FormModel(new string('c', 2000))));
        Assert.Equal(2000, (await db.WebsiteForms.AsNoTracking().SingleAsync(f => f.AgentUserId == agentId)).Description.Length);
    }

    [Fact]
    public void Both_form_editors_limit_the_description_as_it_is_typed()
    {
        Assert.Contains("<textarea asp-for=\"Description\" class=\"form-control\" rows=\"2\" maxlength=\"2000\"", Read(@"src\IPRO.Web\Views\Forms\Create.cshtml"));
        Assert.Contains("<textarea asp-for=\"Description\" class=\"form-control\" rows=\"2\" maxlength=\"2000\"></textarea>", Read(@"src\IPRO.Web\Views\Forms\Edit.cshtml"));
    }

    // ---- W02-14: support tickets ----------------------------------------------------------------------

    [Fact]
    public async Task A_ticket_subject_over_200_characters_comes_back_with_the_message_kept()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b17sup");
        var subject = "My website " + new string('s', 200);
        const string message = "The banner image will not upload, and here is everything I tried.";

        var controller = Support(db, agentId);
        var view = Assert.IsType<ViewResult>(await controller.Create(subject, message));
        Assert.Equal(subject, (string)view.ViewData["Subject"]!);
        Assert.Equal(message, (string)view.ViewData["Message"]!);
        Assert.True(view.ViewData.ModelState.ContainsKey("subject"));
        Assert.False(await db.SupportTickets.AnyAsync(t => t.AgentUserId == agentId));
    }

    [Fact]
    public void The_ticket_form_limits_the_subject_and_shows_every_message()
    {
        var view = Read(@"src\IPRO.Web\Views\Support\Create.cshtml");
        Assert.Contains("value=\"@ViewBag.Subject\" maxlength=\"200\"", view);
        Assert.Contains("<div asp-validation-summary=\"All\"", view);      // the subject's message was keyed to the field and never shown
    }

    // ---- W04-15: Refer a Friend is the owner's ---------------------------------------------------------

    [Fact]
    public async Task A_team_member_is_turned_away_from_Refer_a_Friend_and_its_credit_notes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b17ref");

        var index = ReferAFriend(db, agentId, teamMember: true);
        Assert.Equal("/portal/Dashboard", Assert.IsType<RedirectResult>(await index.Index()).Url);
        Assert.Equal("Only the account owner can change this.", (string?)index.TempData["Error"]);
        Assert.Equal("/portal/Dashboard", Assert.IsType<RedirectResult>(await ReferAFriend(db, agentId, teamMember: true).CreditNote(424242)).Url);

        // The owner still reaches the action (an unknown credit note is simply not found).
        Assert.IsType<NotFoundResult>(await ReferAFriend(db, agentId, teamMember: false).CreditNote(424242));
    }

    // ---- TODO 728: no real customer domain in ZoneDns's comment ------------------------------------------

    [Fact]
    public void The_zone_dns_comment_names_no_adviser_domain()
    {
        var source = Read(@"src\IPRO.Utility\ZoneDns.cs");
        Assert.Contains("(SOA minimum 600, read on two", source);
        Assert.DoesNotContain(".ca and", source);
    }

    // ---- harness --------------------------------------------------------------------------------------

    private static ClientInvoiceEditViewModel Order(int clientId, string description, string? notes = null, decimal unitPrice = 120m) => new()
    {
        ClientId = clientId,
        IssueDate = new DateTime(2026, 12, 3),
        DueDate = new DateTime(2026, 12, 18),
        Notes = notes,
        LineItems = { new ClientInvoiceLineItemInputModel { Description = description, Quantity = 1, UnitPrice = unitPrice, IsTaxable = true } }
    };

    private static FormBuilderViewModel FormModel(string description) => new()
    {
        Title = "Book a call",
        Description = description,
        Fields =
        {
            new FormFieldInput { FieldType = WebsiteFormFieldTypes.Text, Label = "Your name", IsRequired = true },
            new FormFieldInput { FieldType = WebsiteFormFieldTypes.Text, Label = "Best time to call" },
        }
    };

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string prefix)
    {
        var agent = new AgentUser
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Email = $"{prefix}-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Pat", LastName = "Sample",
            DomainName = $"{prefix}-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<(int AgentId, int ClientId)> SeedInvoicingAsync(IPRODbContext db)
    {
        if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
        {
            db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "13% HST", IsActive = true });
            await db.SaveChangesAsync();
        }
        var rule = new BillingRule { PackageName = ($"T17W-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t17w-{Guid.NewGuid():N}")[..20], Email = $"{Guid.NewGuid():N}@example.test", FirstName = "Pat", LastName = "Sample",
            CompanyName = "Sample Advice", Province = "ON", DomainName = ($"t17w-{Guid.NewGuid():N}")[..24], PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}@example.test", Province = "ON" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return (agent.Id, client.Id);
    }

    // Create and Edit send no email, so the email service is not needed.
    private static ClientInvoicesController Invoices(IPRODbContext db, int agentId) =>
        Wire(new ClientInvoicesController(db, new GrantAll(), new ClientInvoiceService(new IPRO.DataAccess.Repositories.UnitOfWork(db)), null!,
            new ConfigurationBuilder().Build()), agentId);

    private static ClientsController Clients(IPRODbContext db, int agentId) =>
        Wire(new ClientsController(null!, null!, null!, db, new GrantAll(), null!, null!, null!, new EphemeralDataProtectionProvider(),
            new ConfigurationBuilder().Build(), null!), agentId);

    private static FormsController Forms(IPRODbContext db, int agentId) => Wire(new FormsController(db, new GrantAll()), agentId);

    // A refused ticket sends nothing, so the email service is not needed.
    private static SupportController Support(IPRODbContext db, int agentId) =>
        Wire(new SupportController(db, null!, new ConfigurationBuilder().Build(), NullLogger<SupportController>.Instance), agentId);

    private static ReferAFriendController ReferAFriend(IPRODbContext db, int agentId, bool teamMember) =>
        Wire(new ReferAFriendController(db, new ConfigurationBuilder().Build()), agentId, teamMember);

    private static T Wire<T>(T controller, int agentId, bool teamMember = false) where T : Controller
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, agentId.ToString()) };
        if (teamMember) claims.Add(new Claim("TeamMemberId", "99"));
        var ctx = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new TempDataDictionary(ctx, new NoTempData());
        return controller;
    }

    private sealed class GrantAll : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
