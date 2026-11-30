using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPRO.IntegrationTests;

// 620: a new account's user name and temporary site address are made from the person's name. Accented letters
// were dropped, so a French-speaking adviser's first sight of the product was a name with holes in it.
public class SignUpNames620Tests
{
    [Theory]
    [InlineData("HélèneCôté", "HeleneCote")]
    [InlineData("FrançoisLefèvre", "FrancoisLefevre")]
    [InlineData("ZoëMüller", "ZoeMuller")]
    [InlineData("JoséNúñez", "JoseNunez")]
    [InlineData("MaëlleBœuf", "MaelleBoeuf")]
    [InlineData("ÆthelSørenGroß", "AEthelSorenGross")]
    [InlineData("Mary-Anne O'Brien", "MaryAnneOBrien")]
    [InlineData("JohnSmith", "JohnSmith")]
    [InlineData("Agent 007", "Agent007")]
    public void A_name_keeps_its_letters(string name, string expected) =>
        Assert.Equal(expected, SignUpIdentifier.From(name));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("王小明")]   // no plain letters at all: the sign-up names the account "agent", as it always did
    public void A_name_with_no_plain_letters_gives_nothing(string? name) =>
        Assert.Equal("", SignUpIdentifier.From(name));

    [Fact]
    public void The_same_name_again_still_takes_the_next_number_and_the_sign_up_uses_these_names()
    {
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        Assert.Contains("private static string NormalizeIdentifier(string value) => SignUpIdentifier.From(value);", controller);
        Assert.Contains("if (string.IsNullOrWhiteSpace(baseName)) baseName = \"agent\";", controller);
        Assert.Contains("candidate = $\"{baseName}{suffix}\";", controller);
        // 641: the free address's root comes from App:TemporarySiteRootDomain, as the home page's does.
        Assert.Contains("candidate = $\"{baseName}{suffix}.{root}\";", controller);
        Assert.Contains("var root = TemporarySiteRoot(_configuration);", controller);
    }

    // 683 (W07-08, U01-07): a sign-up whose name comes to one the platform keeps gets the next free address with a number, and two very long names still register.
    [Fact]
    public async Task A_sign_up_never_gets_an_address_the_platform_keeps_and_very_long_names_still_register()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        const string root = "free.example.test";
        int packageId;
        await using (var db = testDb.CreateContext())
        {
            var package = new BillingRule { PackageName = "Trial 683", MonthlyPrice = 0m, AnnualPrice = 0m, IsActive = true, IsTrialPackage = true, TrialDurationDays = 14 };
            db.Add(package);
            await db.SaveChangesAsync();
            db.Add(new TrialInviteCode { Code = "NAMES683", BillingRuleId = package.Id, IsActive = true });
            await db.SaveChangesAsync();
            packageId = package.Id;
        }

        // The real Register action, by a trial invitation (the one sign-up that ends without PayPal).
        async Task<AgentUser> SignUpAsync(string first, string last)
        {
            await using var db = testDb.CreateContext();
            var email = $"{Guid.NewGuid():N}"[..16] + "@example.test";
            var controller = SignUpController(db, root);
            controller.HttpContext.Session.SetString("RegistrationVerifyCode", "246810");
            var result = await controller.Register(new IPRO.Web.Models.AgentRegistrationViewModel
            {
                FirstName = first, LastName = last, Email = email, CompanyName = "Names & Co", City = "Toronto", Province = "Ontario",
                PostalCode = "M5V 2T6", Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountant",
                PackageId = packageId, TrialCode = "NAMES683", Password = "a-long-password", ConfirmPassword = "a-long-password"
            }, "246810", acceptTerms: true);
            var errors = string.Join(" | ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
            Assert.True(result is RedirectResult, $"the sign-up of {first.Length}+{last.Length} letters was refused: {errors}");
            Assert.Equal("/portal/Dashboard", ((RedirectResult)result).Url);
            db.ChangeTracker.Clear();
            return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Email == email);
        }
        static string Label(AgentUser agent) => agent.DomainName[..agent.DomainName.IndexOf('.')];

        // "Sup" + "Port": not support.<root>, which a visitor would take for iPro's own.
        var support = await SignUpAsync("Sup", "Port");
        Assert.Equal("SupPort", support.UserName);
        Assert.Equal($"support1.{root}", support.DomainName, ignoreCase: true);

        // "W" + "WW": not www, and not www1 or www2 either, which are kept too: the first number that is free.
        Assert.True(FreeAddressNames.IsReserved("www") && FreeAddressNames.IsReserved("www1") && FreeAddressNames.IsReserved("www2"));
        Assert.False(FreeAddressNames.IsReserved("www3"));
        var www = await SignUpAsync("W", "WW");
        Assert.Equal($"www3.{root}", www.DomainName, ignoreCase: true);

        foreach (var (first, last, expected) in new[] { ("Ma", "il", "mail1"), ("Ad", "min", "admin1"), ("A", "pp", "app1"), ("Bill", "ing", "billing1") })
        {
            var kept = await SignUpAsync(first, last);
            Assert.Equal($"{expected}.{root}", kept.DomainName, ignoreCase: true);
            Assert.False(FreeAddressNames.IsReserved(kept.DomainName), kept.DomainName);
        }

        // An ordinary name is given as it is, and the same name again takes a number as before.
        var jane = await SignUpAsync("Jane", "Doe");
        Assert.Equal("JaneDoe", jane.UserName);
        Assert.Equal($"JaneDoe.{root}", jane.DomainName);
        var janeAgain = await SignUpAsync("Jane", "Doe");
        Assert.Equal("JaneDoe1", janeAgain.UserName);
        Assert.Equal($"JaneDoe1.{root}", janeAgain.DomainName);

        // Two names of 80 letters: a user name the column holds (100) and an address DNS allows (63 a label).
        Assert.Equal(50, IPRO.Web.Controllers.AccountController.SignUpNameLength);
        var longFirst = new string('a', 80);
        var longLast = new string('b', 80);
        var longOne = await SignUpAsync(longFirst, longLast);
        Assert.Equal(new string('a', 50), longOne.UserName);
        Assert.True(Label(longOne).Length <= 63, $"the first label is {Label(longOne).Length} characters");
        Assert.EndsWith("." + root, longOne.DomainName);
        Assert.Equal(longFirst, longOne.FirstName);
        var longTwo = await SignUpAsync(longFirst, longLast);
        Assert.Equal(new string('a', 50) + "1", longTwo.UserName);
        Assert.True(longTwo.UserName.Length <= IPRO.Web.Controllers.AccountController.SignUpNameLength + 3);
        Assert.True(Label(longTwo).Length <= 63);
        Assert.NotEqual(longOne.DomainName, longTwo.DomainName, StringComparer.OrdinalIgnoreCase);

        await using (var db = testDb.CreateContext())
        {
            var labels = (await db.AgentUsers.AsNoTracking().Select(a => a.DomainName).ToListAsync()).Select(d => d[..d.IndexOf('.')]).ToList();
            Assert.Equal(10, labels.Count);
            Assert.All(labels, l => Assert.False(FreeAddressNames.IsReserved(l), l));
            Assert.Equal(labels.Count, labels.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        var controllerSource = Lock583.Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        Assert.Contains("while (IPRO.Utility.FreeAddressNames.IsReserved(candidate) || await _agents.DomainExistsAsync(candidate))", controllerSource);
        Assert.Contains("if (baseName.Length > SignUpNameLength) baseName = baseName[..SignUpNameLength];", controllerSource);
    }

    // 683 (W07-08): what the platform keeps is asked of a bare name or of a whole free address, whatever its capitals.
    [Fact]
    public void A_name_the_platform_keeps_is_known_as_a_label_or_as_a_whole_address()
    {
        foreach (var name in new[] { "www", "WWW", "app", "api", "portal", "support", "Support", "login", "billing", "secure", "help", "status", "mail", "smtp", "admin" })
        {
            Assert.True(FreeAddressNames.IsReserved(name), name);
            Assert.True(FreeAddressNames.IsReserved($"{name}.247advisers.com"), name);
            Assert.True(FreeAddressNames.IsReserved($" {name}.247advisers.com. "), name);
        }
        foreach (var name in new[] { "support1", "supporter", "janedoe", "www3", "apple", "", null, "janedoe.support.example" })
            Assert.False(FreeAddressNames.IsReserved(name), name ?? "(null)");
    }

    private static IPRO.Web.Controllers.AccountController SignUpController(IPRODbContext db, string freeRoot)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test", ["App:TemporarySiteRootDomain"] = freeRoot })
            .Build();
        var notices = new RecordingLockNotices();
        var log = new RecordingLogger();
        var uow = new IPRO.DataAccess.Repositories.UnitOfWork(db);
        // No billing service, package gate, file store or scope factory: a trial sign-up asks none of them (the
        // website it would publish is logged as not made, which a sign-up survives on purpose).
        return Lock583.Prepare(new IPRO.Web.Controllers.AccountController(
            new IPRO.Business.Services.AgentService(uow, new Microsoft.AspNetCore.Identity.PasswordHasher<AgentUser>()), new TestEmailRecorder(), uow, null!, db,
            null!, null!, log.For<IPRO.Web.Controllers.AccountController>(), configuration, null!, new Microsoft.AspNetCore.Identity.PasswordHasher<TeamMember>(), notices,
            new IPRO.Web.Infrastructure.TwoStepGate(db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new RecordingTwoStepNotices(), notices,
                log.For<IPRO.Web.Infrastructure.TwoStepGate>())));
    }

    [Theory]
    [InlineData("247advisers.com", "247advisers.com")]
    [InlineData(" .247Advisers.COM. ", "247advisers.com")]
    [InlineData("example.test", "example.test")]
    [InlineData("", "247advisers.com")]
    [InlineData(null, "247advisers.com")]
    public void The_free_address_root_is_the_setting_the_home_page_reads(string? setting, string expected)
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?> { ["App:TemporarySiteRootDomain"] = setting })
            .Build();
        Assert.Equal(expected, IPRO.Web.Controllers.AccountController.TemporarySiteRoot(configuration));
    }
}
