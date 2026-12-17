using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.DataAccess.Repositories;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 33 group A.
//   X06-01   the portal's access gate (forced password change, required two-step set-up, the team-member owner-only
//            rule, the billing gate) is a class a test can run, not a lambda in Program.cs. Each rule is run here
//            against a DefaultHttpContext, in the order the gate checks them.
public class Batch33ATests
{
    private const int AdviserId = 4242;

    // ---------------------------------------------------------------- a request that should pass

    [Fact]
    public async Task An_adviser_in_good_standing_reaches_the_page_and_the_gate_leaves_its_answer()
    {
        var entitlements = new GateAnswer(gated: false);
        var (context, passed) = await RunAsync("/portal/Clients", Adviser(), Services(entitlements));

        Assert.True(passed);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(new[] { AdviserId }, entitlements.Asked);
        // 683 (W10-04): the layout reads this and does not ask the database again.
        Assert.False(Assert.IsType<bool>(context.Items[BillingGatePaths.GateAnswerItem]));
    }

    [Fact]
    public async Task A_team_member_in_good_standing_reaches_a_page_that_is_not_owner_only()
    {
        var (context, passed) = await RunAsync("/portal/Clients", Adviser(teamMember: true), Services(new GateAnswer(gated: false)));
        Assert.True(passed);
        Assert.False(Assert.IsType<bool>(context.Items[BillingGatePaths.GateAnswerItem]));
    }

    // ---------------------------------------------------------------- forced password change

    [Theory]
    [InlineData("/portal/Clients")]
    [InlineData("/portal/Billing")]
    [InlineData("/portal/TwoStep/Setup")]
    [InlineData("/Dashboard")]
    public async Task A_forced_password_change_sends_every_other_page_to_Change_Password(string path)
    {
        var entitlements = new GateAnswer(gated: true);
        var (context, passed) = await RunAsync(path, Adviser(mustChangePassword: true), Services(entitlements));

        Assert.False(passed);
        AssertRedirect(context, "/Account/ChangePassword");
        Assert.Empty(entitlements.Asked);
    }

    [Theory]
    [InlineData("/portal/Account/ChangePassword")]
    [InlineData("/Account/ChangePassword")]
    [InlineData("/portal/Account/Logout")]
    public async Task A_forced_password_change_leaves_Change_Password_and_Sign_out_open(string path)
    {
        // The billing gate is skipped while a password change is forced (!mustChangePassword), so a lapsed account
        // is not asked about and not sent on.
        var entitlements = new GateAnswer(gated: true);
        var (_, passed) = await RunAsync(path, Adviser(mustChangePassword: true), Services(entitlements));
        Assert.True(passed);
        Assert.Empty(entitlements.Asked);
    }

    [Fact]
    public async Task The_forced_password_change_is_checked_before_two_step_and_before_the_owner_only_rule()
    {
        var (context, passed) = await RunAsync("/portal/Billing", Adviser(teamMember: true, mustChangePassword: true),
            Services(new GateAnswer(gated: true)), c => c.Items[TwoStepGate.SetupRequiredItem] = true);
        Assert.False(passed);
        AssertRedirect(context, "/Account/ChangePassword");
    }

    // ---------------------------------------------------------------- required two-step set-up

    [Theory]
    [InlineData("/portal/Clients")]
    [InlineData("/portal/Account/Profile")]
    [InlineData("/Billing")]
    public async Task Required_two_step_not_yet_set_up_sends_the_page_to_the_set_up(string path)
    {
        var entitlements = new GateAnswer(gated: false);
        var (context, passed) = await RunAsync(path, Adviser(), Services(entitlements), c => c.Items[TwoStepGate.SetupRequiredItem] = true);

        Assert.False(passed);
        AssertRedirect(context, TwoStepGate.SetupPath);
        Assert.Empty(entitlements.Asked);
    }

    [Theory]
    [InlineData("/portal/TwoStep/Setup")]
    [InlineData("/portal/Account/ChangePassword")]
    [InlineData("/portal/Account/Logout")]
    public async Task Required_two_step_leaves_the_two_step_pages_Change_Password_and_Sign_out_open(string path)
    {
        // Gated too: the two-step pages are the person's own account, open to a billing-gated one.
        var (_, passed) = await RunAsync(path, Adviser(), Services(new GateAnswer(gated: true)), c => c.Items[TwoStepGate.SetupRequiredItem] = true);
        Assert.True(passed);
    }

    [Fact]
    public async Task Required_two_step_is_checked_before_the_owner_only_rule()
    {
        var (context, passed) = await RunAsync("/portal/Team", Adviser(teamMember: true), Services(new GateAnswer(gated: false)),
            c => c.Items[TwoStepGate.SetupRequiredItem] = true);
        Assert.False(passed);
        AssertRedirect(context, TwoStepGate.SetupPath);
    }

    // ---------------------------------------------------------------- the team-member owner-only rule

    [Theory]
    [InlineData("/portal/Billing")]
    [InlineData("/portal/Billing/Subscribe")]
    [InlineData("/Billing")]
    [InlineData("/portal/Team/Add")]
    [InlineData("/portal/Payments")]
    [InlineData("/portal/GoogleCalendar/Connect")]
    [InlineData("/portal/Website/Domains")]
    [InlineData("/portal/ReferAFriend")]
    public async Task A_team_member_is_sent_to_the_Dashboard_from_an_owner_only_path(string path)
    {
        var entitlements = new GateAnswer(gated: false);
        var (context, passed) = await RunAsync(path, Adviser(teamMember: true), Services(entitlements));

        Assert.False(passed);
        AssertRedirect(context, "/portal/Dashboard");
        Assert.Empty(entitlements.Asked);
    }

    [Theory]
    [InlineData("/portal/Billing")]
    [InlineData("/portal/Team/Add")]
    [InlineData("/portal/Website/Domains")]
    public async Task The_owner_reaches_the_owner_only_paths(string path)
    {
        var (_, passed) = await RunAsync(path, Adviser(), Services(new GateAnswer(gated: false)));
        Assert.True(passed);
    }

    [Fact]
    public async Task A_team_member_of_a_lapsed_account_is_sent_to_the_Dashboard_from_Billing_not_round_again()
    {
        // The owner-only rule runs before the billing gate: Billing is refused to the team member as owner-only.
        var entitlements = new GateAnswer(gated: true);
        var (context, passed) = await RunAsync("/portal/Billing", Adviser(teamMember: true), Services(entitlements));
        Assert.False(passed);
        AssertRedirect(context, "/portal/Dashboard");
        Assert.Empty(entitlements.Asked);
    }

    // ---------------------------------------------------------------- the billing gate

    [Theory]
    [InlineData("/portal/Clients")]
    [InlineData("/portal/Dashboard")]
    [InlineData("/Clients/Edit/7")]
    [InlineData("/portal/ClientInvoices/ExportQuickBooks")]
    public async Task A_lapsed_adviser_is_sent_to_Billing(string path)
    {
        var entitlements = new GateAnswer(gated: true);
        var (context, passed) = await RunAsync(path, Adviser(), Services(entitlements));

        Assert.False(passed);
        AssertRedirect(context, "/Billing");
        Assert.Equal(new[] { AdviserId }, entitlements.Asked);
        Assert.False(context.Items.ContainsKey(BillingGatePaths.GateAnswerItem));
    }

    [Theory]
    [InlineData("/portal/Billing")]
    [InlineData("/portal/Billing/Subscribe")]
    [InlineData("/Billing")]
    [InlineData("/portal/billing/subscribe")]
    [InlineData("/portal/Account/Profile")]
    [InlineData("/portal/Account/SetPortalAccentColor")]
    [InlineData("/portal/Account/UploadPhoto")]
    [InlineData("/portal/Account/RemovePhoto")]
    [InlineData("/portal/Account/ChangePassword")]
    [InlineData("/portal/Account/ConfirmEmailChange")]
    [InlineData("/portal/GoogleCalendar/Disconnect")]
    [InlineData("/portal/CalendarLink/Remove")]
    [InlineData("/portal/TwoStep/Setup")]
    [InlineData("/portal/Clients/ExportCsv")]
    [InlineData("/portal/ClientInvoices/Export")]
    [InlineData("/portal/WebsiteLeads/Export")]
    [InlineData("/Account/Login")]
    [InlineData("/portal/Account/Logout")]
    public async Task A_lapsed_adviser_keeps_Billing_their_own_account_and_their_exports(string path)
    {
        var entitlements = new GateAnswer(gated: true);
        var (_, passed) = await RunAsync(path, Adviser(), Services(entitlements));
        Assert.True(passed);
        Assert.Empty(entitlements.Asked);
    }

    [Fact]
    public async Task A_team_member_of_a_lapsed_account_lands_on_their_profile_with_the_reason()
    {
        var tempData = new CapturedTempData();
        var (context, passed) = await RunAsync("/portal/Clients", Adviser(teamMember: true), Services(new GateAnswer(gated: true), tempData));

        Assert.False(passed);
        AssertRedirect(context, BillingGatePaths.TeamMemberLanding);
        Assert.NotNull(tempData.Saved);
        Assert.Equal(BillingGatePaths.TeamMemberNotice, tempData.Saved!["Error"]);
    }

    [Fact]
    public async Task The_owner_of_a_lapsed_account_is_told_nothing_through_temp_data()
    {
        var tempData = new CapturedTempData();
        var (context, _) = await RunAsync("/portal/Clients", Adviser(), Services(new GateAnswer(gated: true), tempData));
        AssertRedirect(context, "/Billing");
        Assert.Null(tempData.Saved);
    }

    [Fact]
    public async Task The_gate_asks_the_real_entitlement_service_and_a_lapsed_adviser_goes_to_Billing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var lapsedId = await Lock583.SeedAgentAsync(testDb, "b33a-lapsed", "b33a-lapsed@example.test");   // never on a trial: gated
        var trialId = await Lock583.SeedAgentAsync(testDb, "b33a-trial", "b33a-trial@example.test");
        await using (var db = testDb.CreateContext())
        {
            var trial = await db.AgentUsers.FindAsync(trialId);
            trial!.TrialEndsAt = DateTime.UtcNow.AddDays(10);
            await db.SaveChangesAsync();
        }

        await using (var db = testDb.CreateContext())
        {
            var real = new IPRO.Business.Services.PackageEntitlementService(new UnitOfWork(db), db);
            var (lapsed, lapsedPassed) = await RunAsync("/portal/Clients", Adviser(id: lapsedId), Services(real));
            Assert.False(lapsedPassed);
            AssertRedirect(lapsed, "/Billing");

            var (onTrial, trialPassed) = await RunAsync("/portal/Clients", Adviser(id: trialId), Services(real));
            Assert.True(trialPassed);
            Assert.False(Assert.IsType<bool>(onTrial.Items[BillingGatePaths.GateAnswerItem]));
        }
    }

    // ---------------------------------------------------------------- what the gate leaves alone

    [Fact]
    public async Task A_session_that_is_not_the_portal_cookie_is_not_gated_or_refused()
    {
        // No entitlement service is registered: asking for it would throw, so passing proves the gate never asked.
        var services = new ServiceCollection().BuildServiceProvider();
        foreach (var path in new[] { "/portal/Clients", "/portal/Billing", "/portal/Team" })
        {
            var (context, passed) = await RunAsync(path, Adviser(scheme: "ClientPortal", teamMember: true), services);
            Assert.True(passed, path);
            Assert.False(context.Items.ContainsKey(BillingGatePaths.GateAnswerItem));
        }
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/PublicWebsite/Page")]
    [InlineData("/portal/Clients")]
    [InlineData("/Account/Login")]
    public async Task Nobody_signed_in_passes_through_untouched(string path)
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        // MustChangePassword and the two-step mark count only for a signed-in person.
        anonymous.AddIdentity(new ClaimsIdentity(new[] { new Claim("MustChangePassword", "true") }));
        var (context, passed) = await RunAsync(path, anonymous, new ServiceCollection().BuildServiceProvider(),
            c => c.Items[TwoStepGate.SetupRequiredItem] = true);
        Assert.True(passed);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/error/500")]
    [InlineData("/portal/error/404")]
    public async Task The_error_page_passes_before_any_redirect(string path)
    {
        var (_, passed) = await RunAsync(path, Adviser(teamMember: true, mustChangePassword: true), new ServiceCollection().BuildServiceProvider(),
            c => c.Items[TwoStepGate.SetupRequiredItem] = true);
        Assert.True(passed);
    }

    [Fact]
    public async Task A_portal_session_without_a_numeric_id_is_not_asked_about()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "not-a-number") },
            CookieAuthenticationDefaults.AuthenticationScheme));
        var (context, passed) = await RunAsync("/portal/Clients", user, new ServiceCollection().BuildServiceProvider());
        Assert.True(passed);
        Assert.False(context.Items.ContainsKey(BillingGatePaths.GateAnswerItem));
    }

    [Fact]
    public void Program_cs_calls_the_gate_once_right_after_authorization()
    {
        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        var call = "app.Use((context, next) => IPRO.Web.Infrastructure.PortalAccessGate.InvokeAsync(context, next));";
        var at = program.IndexOf(call, StringComparison.Ordinal);
        Assert.True(at > program.IndexOf("app.UseAuthorization();", StringComparison.Ordinal), "after UseAuthorization");
        Assert.True(at < program.IndexOf("app.MapControllerRoute(", StringComparison.Ordinal), "before the routes are mapped");
        Assert.Equal(at, program.LastIndexOf(call, StringComparison.Ordinal));
        Assert.DoesNotContain("IsAccessGatedAsync(gateAgentId)", program);
    }

    // ================================================================ harness

    private static ClaimsPrincipal Adviser(int id = AdviserId, string scheme = CookieAuthenticationDefaults.AuthenticationScheme,
        bool teamMember = false, bool mustChangePassword = false)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()) };
        if (teamMember) claims.Add(new Claim("TeamMemberId", "77"));
        if (mustChangePassword) claims.Add(new Claim("MustChangePassword", "true"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, scheme));
    }

    private static IServiceProvider Services(IPackageEntitlementService entitlements, ITempDataProvider? tempData = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(entitlements);
        services.AddSingleton<ITempDataDictionaryFactory>(new TempDataDictionaryFactory(tempData ?? new CapturedTempData()));
        return services.BuildServiceProvider();
    }

    private static async Task<(HttpContext Context, bool Passed)> RunAsync(string path, ClaimsPrincipal user, IServiceProvider services,
        Action<HttpContext>? arrange = null)
    {
        var context = new DefaultHttpContext { User = user, RequestServices = services };
        context.Request.Path = path;
        arrange?.Invoke(context);
        var passed = false;
        await PortalAccessGate.InvokeAsync(context, () =>
        {
            passed = true;
            return Task.CompletedTask;
        });
        return (context, passed);
    }

    private static void AssertRedirect(HttpContext context, string location)
    {
        Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.Equal(location, context.Response.Headers.Location.ToString());
    }

    private sealed class GateAnswer : IPackageEntitlementService
    {
        private readonly bool _gated;
        public GateAnswer(bool gated) => _gated = gated;
        public List<int> Asked { get; } = new();

        public Task<bool> IsAccessGatedAsync(int agentId)
        {
            Asked.Add(agentId);
            return Task.FromResult(_gated);
        }

        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) => throw new NotSupportedException();
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => throw new NotSupportedException();
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) => throw new NotSupportedException();
    }

    private sealed class CapturedTempData : ITempDataProvider
    {
        public Dictionary<string, object>? Saved { get; private set; }
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) => Saved = values.ToDictionary(v => v.Key, v => v.Value);
    }
}
