using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 641 (418b's last piece, 2026-11-20): "the entitlements match the packages" was the one money-path check never
// written as a test of its own. The pricing page and SuperAdmin's package screen show the PackageFeatures rows; the
// portal decides through PackageEntitlementService. Here the four packages are seeded exactly as a new production
// database is (PackageEntitlementSeeder), an adviser is put on each, and for every line of the seeder's catalogue
// the service must answer what the catalogue says: included or not, and the same limit. And every package line the
// code asks about by name must be a line of the catalogue, or a package would answer "not included" for a feature
// it sells.
public class EntitlementsMatchPackages641Tests
{
    [Fact]
    public async Task Every_package_grants_exactly_what_its_catalogue_lines_say()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        var catalogue = Catalogue();
        var packages = await db.BillingRules.AsNoTracking().Where(p => catalogue.Select(c => c.Package).Contains(p.PackageName)).ToListAsync();
        Assert.Equal(4, packages.Count);

        var service = new PackageEntitlementService(new UnitOfWork(db), db);
        var wrong = new List<string>();
        foreach (var package in packages)
        {
            var agentId = await AdviserOnAsync(db, package);
            foreach (var line in catalogue.Where(c => c.Package == package.PackageName))
            {
                var access = await service.GetAccessAsync(agentId, line.Code);
                if (access.IsIncluded != line.Included)
                    wrong.Add($"{package.PackageName} / {line.Code}: catalogue says {(line.Included ? "included" : "not included")}, the portal says {(access.IsIncluded ? "included" : "not included")}");
                else if (line.Included && line.Limit != null && access.LimitValue != line.Limit)
                    wrong.Add($"{package.PackageName} / {line.Code}: catalogue limit {line.Limit}, the portal's {access.LimitValue}");
                if (await service.HasAccessAsync(agentId, line.Code) != line.Included)
                    wrong.Add($"{package.PackageName} / {line.Code}: HasAccessAsync disagrees with the catalogue");
            }
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    [Fact]
    public void Every_package_line_the_code_asks_about_is_a_line_of_the_catalogue()
    {
        var catalogued = Catalogue().Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
        var codes = typeof(PackageFeatureCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);
        var asked = new SortedSet<string>(StringComparer.Ordinal);
        var call = new Regex(@"(?:GetAccessAsync|HasAccessAsync|HasAccessBulkAsync)\([^;]*?PackageFeatureCodes\.([A-Za-z]+)");
        foreach (var file in Directory.GetFiles(Path.Combine(Root(), "src"), "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".cshtml", StringComparison.Ordinal))
                                 && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                 && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            foreach (Match m in call.Matches(File.ReadAllText(file)))
                asked.Add(m.Groups[1].Value);
        }
        Assert.NotEmpty(asked);
        var missing = asked.Where(name => !codes.TryGetValue(name, out var code) || !catalogued.Contains(code)).ToList();
        Assert.True(missing.Count == 0, "asked about but not in the catalogue: " + string.Join(", ", missing));
    }

    // ---- 683 (W10-04): the menu's ten features in one question ------------------------------------------

    // 683 (audit 2026-11-26, W10-04): the portal's menu asked about ten features on every signed-in page, one by
    // one: 21 queries a page for a subscriber, about 50 for an adviser on a trial. It asks once now
    // (GetAccessManyAsync). The menu's locks, their titles and the upgrade wording all come from these answers,
    // so for every kind of account each answer must be, field by field, the one GetAccessAsync gives.
    [Fact]
    public async Task The_menus_one_question_answers_each_feature_exactly_as_asking_one_by_one_does()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        var names = Catalogue().Select(c => c.Package).Distinct().ToList();
        var packages = (await db.BillingRules.AsNoTracking().Where(p => names.Contains(p.PackageName)).ToListAsync()).ToDictionary(p => p.PackageName);
        Assert.Equal(new[] { "Broker Package", "IPro Gold", "IPro Platinum", "IPro Silver" }, packages.Keys.OrderBy(k => k, StringComparer.Ordinal));

        var menu = MenuFeatures();
        Assert.Equal(10, menu.Distinct(StringComparer.Ordinal).Count());
        const string noSuchFeature = "no_such_feature_683";
        // The menu's ten, the storage line (worked out per user on the Broker package) and a code no package has.
        var asked = menu.Append(PackageFeatureCodes.FileUploadCapacity).Append(noSuchFeature).ToList();

        var accounts = new List<(string Kind, int AgentId)>();
        foreach (var package in packages.Values.OrderBy(p => p.PackageName, StringComparer.Ordinal))
            accounts.Add(("subscribed to " + package.PackageName, await AdviserOnAsync(db, package)));
        var onATrial = await AdviserWithoutASubscriptionAsync(db, packages["IPro Gold"], trialEndsAt: DateTime.UtcNow.AddDays(5));
        var trialOver = await AdviserWithoutASubscriptionAsync(db, packages["IPro Gold"], trialEndsAt: DateTime.UtcNow.AddDays(-30));
        var neverSubscribed = await AdviserWithoutASubscriptionAsync(db, packages["IPro Gold"], trialEndsAt: null);
        // Cancelled, paid through on Platinum; the adviser's own package column still says Silver.
        var paidThrough = await AdviserWithoutASubscriptionAsync(db, packages["IPro Silver"], trialEndsAt: null);
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = paidThrough, BillingRuleId = packages["IPro Platinum"].Id, Amount = 90m, Status = BillingStatus.Cancelled, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-20), CancelledAt = DateTime.UtcNow.AddDays(-2), PaidThroughAt = DateTime.UtcNow.AddDays(10)
        });
        // The Broker adviser has two active team members and one who was deactivated: three users.
        var broker = accounts.Single(a => a.Kind == "subscribed to Broker Package").AgentId;
        db.Add(new TeamMember { AgentUserId = broker, FullName = "One Helper", Email = "one-w1004@example.test", IsActive = true });
        db.Add(new TeamMember { AgentUserId = broker, FullName = "Two Helper", Email = "two-w1004@example.test", IsActive = true });
        db.Add(new TeamMember { AgentUserId = broker, FullName = "Gone Helper", Email = "gone-w1004@example.test", IsActive = false });
        await db.SaveChangesAsync();
        accounts.Add(("on a trial of IPro Gold", onATrial));
        accounts.Add(("a trial that is over", trialOver));
        accounts.Add(("never subscribed, never on a trial", neverSubscribed));
        accounts.Add(("cancelled, paid through on IPro Platinum", paidThrough));

        var different = new List<string>();
        var together = new Dictionary<string, IReadOnlyDictionary<string, IPRO.Business.Interfaces.PackageFeatureAccess>>();
        foreach (var (kind, agentId) in accounts)
        {
            db.ChangeTracker.Clear();
            var service = new PackageEntitlementService(new UnitOfWork(db), db);
            var answers = await service.GetAccessManyAsync(agentId, asked);
            together[kind] = answers;
            Assert.Equal(asked.Count, answers.Count);
            foreach (var code in asked)
            {
                var alone = Describe(await service.GetAccessAsync(agentId, code));
                var inOne = answers.TryGetValue(code, out var answer) ? Describe(answer) : "(no answer)";
                if (alone != inOne) different.Add($"{kind} / {code}:{Environment.NewLine}  one by one: {alone}{Environment.NewLine}  together:   {inOne}");
            }
        }
        Assert.True(different.Count == 0, string.Join(Environment.NewLine, different));

        // The comparison is not of empty answers: what some of them are.
        var silver = together["subscribed to IPro Silver"];
        Assert.True(silver[PackageFeatureCodes.CalendarScheduler].IsIncluded);
        Assert.Equal("IPro Silver", silver[PackageFeatureCodes.CalendarScheduler].CurrentPackageName);
        var locked = silver[PackageFeatureCodes.PreDesignedECard];
        Assert.False(locked.IsIncluded);
        Assert.Equal(("IPro Silver", "IPro Gold"), (locked.CurrentPackageName, locked.RequiredPackageName));
        Assert.Equal("This function is included in IPro Gold and above. Please upgrade your package to use this feature.", locked.UpgradeMessage);
        var unknown = silver[noSuchFeature];
        Assert.Equal((false, noSuchFeature, noSuchFeature, string.Empty), (unknown.IsIncluded, unknown.FeatureCode, unknown.FeatureName, unknown.RequiredPackageName));
        Assert.Equal("This function is not included in your current package.", unknown.UpgradeMessage);

        var storage = together["subscribed to Broker Package"][PackageFeatureCodes.FileUploadCapacity];
        Assert.True(storage.IsIncluded);
        Assert.Equal((true, 3, (int?)1000, (int?)3000, "1000 MB/per user"), (storage.PerUser, storage.Users, storage.PerUserLimitMb, storage.LimitValue, storage.LimitLabel));
        var shared = silver[PackageFeatureCodes.FileUploadCapacity];
        Assert.Equal((false, 1, (int?)null, (int?)50), (shared.PerUser, shared.Users, shared.PerUserLimitMb, shared.LimitValue));

        Assert.True(together["on a trial of IPro Gold"][PackageFeatureCodes.PreDesignedECard].IsIncluded);
        Assert.Equal("IPro Gold", together["on a trial of IPro Gold"][PackageFeatureCodes.PreDesignedECard].CurrentPackageName);
        Assert.True(together["cancelled, paid through on IPro Platinum"][PackageFeatureCodes.PreDesignedECard].IsIncluded);
        Assert.Equal("IPro Platinum", together["cancelled, paid through on IPro Platinum"][PackageFeatureCodes.PreDesignedECard].CurrentPackageName);
        foreach (var gated in new[] { "a trial that is over", "never subscribed, never on a trial" })
        {
            Assert.All(together[gated].Values, a => Assert.False(a.IsIncluded));
            Assert.All(together[gated].Values, a => Assert.Equal(string.Empty, a.CurrentPackageName));
            Assert.Equal("IPro Silver", together[gated][PackageFeatureCodes.CalendarScheduler].RequiredPackageName);
            Assert.Equal("IPro Gold", together[gated][PackageFeatureCodes.PreDesignedECard].RequiredPackageName);
        }

        // Asked for nothing, nothing is answered; asked twice for one feature (in either spelling), it is answered once.
        db.ChangeTracker.Clear();
        var again = new PackageEntitlementService(new UnitOfWork(db), db);
        var silverId = accounts.Single(a => a.Kind == "subscribed to IPro Silver").AgentId;
        Assert.Empty(await again.GetAccessManyAsync(silverId, Array.Empty<string>()));
        var twice = await again.GetAccessManyAsync(silverId, new[] { PackageFeatureCodes.CalendarScheduler, PackageFeatureCodes.CalendarScheduler.ToUpperInvariant() });
        Assert.True(Assert.Single(twice).Value.IsIncluded);
    }

    // 683 (W10-04): the cost, for a subscriber whose package leaves some of the menu out and for an adviser on a
    // trial (whose package takes several queries to work out, and was worked out ten times).
    [Fact]
    public async Task The_menus_one_question_takes_a_fraction_of_the_queries_of_ten()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var menu = MenuFeatures();
        int subscriber, onATrial;
        await using (var db = testDb.CreateContext())
        {
            await PackageEntitlementSeeder.SeedAsync(db);
            var silver = await db.BillingRules.AsNoTracking().SingleAsync(p => p.PackageName == "IPro Silver");
            subscriber = await AdviserOnAsync(db, silver);
            onATrial = await AdviserWithoutASubscriptionAsync(db, silver, trialEndsAt: DateTime.UtcNow.AddDays(5));
        }

        foreach (var (kind, agentId) in new[] { ("a subscriber", subscriber), ("an adviser on a trial", onATrial) })
        {
            await using var one = testDb.CreateContext();
            var inOne = await SessionStatements683.CountAsync(one, () => new PackageEntitlementService(new UnitOfWork(one), one).GetAccessManyAsync(agentId, menu));
            await using var ten = testDb.CreateContext();
            var service = new PackageEntitlementService(new UnitOfWork(ten), ten);
            var oneByOne = await SessionStatements683.CountAsync(ten, async () =>
            {
                foreach (var code in menu) await service.GetAccessAsync(agentId, code);
            });
            Assert.True(inOne * 3 <= oneByOne, $"{kind}: the menu's features took {inOne} queries asked together and {oneByOne} asked one by one");
        }
    }

    // 683 (W10-04): the page itself is rendered by no test with a real service, so its two halves are pinned: the
    // menu asks once, and it reads the gate's answer for the request where the gate left one.
    [Fact]
    public void The_portal_layout_asks_about_its_menu_once_and_reads_the_gates_answer()
    {
        var layout = File.ReadAllText(Path.Combine(Root(), "src", "IPRO.Web", "Views", "Shared", "_Layout.cshtml"));
        Assert.Contains("await PackageEntitlements.GetAccessManyAsync(layoutAgentId, menuFeatures)", layout);
        Assert.DoesNotContain("PackageEntitlements.GetAccessAsync(layoutAgentId, featureCode)", layout);
        Assert.Contains("Context.Items.TryGetValue(IPRO.Web.Infrastructure.BillingGatePaths.GateAnswerItem, out var gateAnswer)", layout);

        Assert.Equal("IproAccessGated", IPRO.Web.Infrastructure.BillingGatePaths.GateAnswerItem);
        var program = File.ReadAllText(Path.Combine(Root(), "src", "IPRO.Web", "Infrastructure", "PortalAccessGate.cs"));   // X06-01
        Assert.Contains("context.Items[IPRO.Web.Infrastructure.BillingGatePaths.GateAnswerItem] = false;", program);

        // Every feature the menu asks about is a line of the catalogue (the list is no longer inside a call the
        // check above can see).
        var catalogued = Catalogue().Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(MenuFeatures().Where(code => !catalogued.Contains(code)));
    }

    // 683 (W10-04): a test's stand-in for the service has only the single question; the interface answers the
    // one for many by asking it for each.
    [Fact]
    public async Task A_stand_in_for_the_service_answers_the_one_question_by_asking_for_each_feature()
    {
        IPRO.Business.Interfaces.IPackageEntitlementService standIn = new OnlyTheCalendar();

        var answers = await standIn.GetAccessManyAsync(7, new[] { PackageFeatureCodes.CalendarScheduler, PackageFeatureCodes.Newsletters });

        Assert.Equal(new[] { PackageFeatureCodes.CalendarScheduler, PackageFeatureCodes.Newsletters }.OrderBy(k => k, StringComparer.Ordinal), answers.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal((true, "for 7"), (answers[PackageFeatureCodes.CalendarScheduler].IsIncluded, answers[PackageFeatureCodes.CalendarScheduler].CurrentPackageName));
        Assert.False(answers[PackageFeatureCodes.Newsletters].IsIncluded);
    }

    private sealed class OnlyTheCalendar : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess
            {
                FeatureCode = featureCode, IsIncluded = featureCode == PackageFeatureCodes.CalendarScheduler, CurrentPackageName = "for " + agentId
            });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(featureCode == PackageFeatureCodes.CalendarScheduler);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) => throw new NotSupportedException();
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    // Every field of an answer, so a difference says which one.
    private static string Describe(IPRO.Business.Interfaces.PackageFeatureAccess a) =>
        $"code={a.FeatureCode}; name={a.FeatureName}; included={a.IsIncluded}; limit={a.LimitValue}; label={a.LimitLabel}; current={a.CurrentPackageName}; " +
        $"required={a.RequiredPackageName}; message={a.UpgradeMessage}; perUser={a.PerUser}; users={a.Users}; perUserMb={a.PerUserLimitMb}";

    // The features the portal's menu asks about, read from the layout's own list (no copy to drift).
    private static List<string> MenuFeatures()
    {
        var layout = File.ReadAllText(Path.Combine(Root(), "src", "IPRO.Web", "Views", "Shared", "_Layout.cshtml"));
        var start = layout.IndexOf("var menuFeatures = new List<string>", StringComparison.Ordinal);
        Assert.True(start >= 0, "the layout no longer has its list of menu features");
        var end = layout.IndexOf("};", start, StringComparison.Ordinal);
        return Regex.Matches(layout[start..end], @"PackageFeatureCodes\.([A-Za-z]+)")
            .Select(m => (string)typeof(PackageFeatureCodes).GetField(m.Groups[1].Value)!.GetRawConstantValue()!)
            .ToList();
    }

    // An adviser with no subscription row: on the package their own column names, with or without a trial.
    private static async Task<int> AdviserWithoutASubscriptionAsync(IPRODbContext db, BillingRule package, DateTime? trialEndsAt)
    {
        var agent = new AgentUser
        {
            UserName = $"em-{Guid.NewGuid():N}"[..20], Email = $"em-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Plan", LastName = "Check", DomainName = $"em-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = package.Id, TrialEndsAt = trialEndsAt
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agent.Id;
    }

    // ---- the seeder's own catalogue, read as it is (no copy to drift) -----------------------------------

    private sealed record Line(string Package, string Code, bool Included, int? Limit);

    private static List<Line> Catalogue()
    {
        var build = typeof(PackageEntitlementSeeder).GetMethod("BuildFeatureDefinitions", BindingFlags.NonPublic | BindingFlags.Static)!;
        var lines = new List<Line>();
        foreach (var definition in (IEnumerable)build.Invoke(null, null)!)
        {
            var type = definition.GetType();
            var code = (string)type.GetProperty("Code")!.GetValue(definition)!;
            var values = (IEnumerable)type.GetProperty("Values")!.GetValue(definition)!;
            foreach (var entry in values)
            {
                var entryType = entry.GetType();
                var package = (string)entryType.GetProperty("Key")!.GetValue(entry)!;
                var value = entryType.GetProperty("Value")!.GetValue(entry)!;
                var valueType = value.GetType();
                lines.Add(new Line(package, code,
                    (bool)valueType.GetProperty("IsIncluded")!.GetValue(value)!,
                    (int?)valueType.GetProperty("LimitValue")!.GetValue(value)));
            }
        }
        return lines;
    }

    private static async Task<int> AdviserOnAsync(IPRODbContext db, BillingRule package)
    {
        var agent = new AgentUser
        {
            UserName = $"em-{Guid.NewGuid():N}"[..20], Email = $"em-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Plan", LastName = "Check", DomainName = $"em-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = package.Id, TrialEndsAt = null
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = package.Id, Amount = package.MonthlyPrice, Status = BillingStatus.Active, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-10), NextBillingDate = DateTime.UtcNow.AddDays(20)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agent.Id;
    }

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
