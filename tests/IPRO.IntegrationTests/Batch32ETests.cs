using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// Batch 32, writer E (TODO 747). X06-05: one adviser can never reach another adviser's rows.
//
// THE MATRIX. Two advisers, A and B, are seeded with a row in every table AgentDataEraser covers
// (AgentErasureOrphanTests.SeedEveryCoveredTableAsync: clients, comments, follow-ups, life events, portal messages and
// documents, invoices, recurring invoices, estimates, polls, e-cards, e-letters, newsletters, campaigns, the gallery,
// website pages and blocks, testimonials, support tickets, the team, domains and the rest). Every text A owns carries
// AlphaMark. Then, signed in as B, every action of the adviser-portal controllers that takes a row id is called with
// A's ids, and after each call:
//   1. nothing B is given back (the result, its model, ViewData, TempData, a JSON value, a file's bytes or name, a
//      redirect's address) contains AlphaMark;
//   2. every row A owned is still there, column for column (nothing of A's was changed or removed);
//   3. no row that is new or changed since the call before carries AlphaMark, or points at one of A's rows through an
//      ...Id column (B did not copy A's text into B's rows, attach B's rows to A's clients, or file anything under A).
// A result of Not Found, Forbid, a redirect, an empty page or an exception all pass, as long as 1 to 3 hold: none of
// them hands B anything of A's or touches A's rows.
//
// WHICH ACTIONS. Found by reflection, so an action added later is driven without anyone listing it: every public action
// of a controller in IPRO.Web.Controllers that the adviser's sign-in guards ([Authorize] with no scheme, on the class or
// the action; the client portal's scheme, [AllowAnonymous] actions, webhooks and the public website are not this
// test's), with a parameter that is a row id (an int, int?, long or int list named id, ids, ...Id or ...Ids), or a
// model (an IPRO.* class) with such a property. Each id is mapped to the table it names (ControllerRows, ActionRows,
// SlotRows below). An action with several ids is driven once per id: that id is A's and the others are B's own, so
// "B's campaign, A's newsletter" is tried as well as "A's campaign". An id the maps do not know fails
// Every_id_taking_adviser_action_is_mapped_or_skipped, so a new kind of id cannot slip through unmapped.
//
// HOW CONTROLLERS ARE BUILT. No test builds the app's real container (X06-02), so each controller is built from its
// public constructor by Resolver: the test database's context and unit of work; the app's own services where the
// ownership rule may live in them (ClientService, NewsLetterService, WebsiteService, AgentService,
// ClientInvoiceService, EmailConsentService, EmailDeliveryTracker, ContactImporter, the dispatchers, TwoStepGate);
// every service that talks to the outside world (email, file storage, Google, Azure, Stripe, PayPal billing, the AI)
// is an inert stand-in (InertProxy) that does nothing and answers empty. Entitlements grant everything
// (Lock583.GrantAll), so no package gate answers before the ownership check.
//
// WHAT IS NOT COVERED (read before trusting a green run):
//   - Billing.ResumePayment and Billing.CancelPendingPayment (Skips, with the reason).
//   - Actions that take only a shared library id (a starter template, a starter form, a package): no adviser's row.
//   - Ids inside nested lists of a model (a form's fields, a poll's questions) are left empty; ids stored in JSON
//     (a block's chosen poll, form or document) are not compared (WebsitePagesController checks those ids itself,
//     WebsitePagesController.cs:1539, 1557, 1624, 1645).
//   - An action that refuses early on the probe's own values (an empty line-item list, a missing field) passes without
//     reaching its ownership check. Adviser_A_opens_their_own_rows_with_the_same_ids is the control for the GET
//     actions: the same ids, as A, must not be Not Found, so an id mapped to the wrong table shows up there.
//   - Rendering: views are not rendered, only what the action hands them.
public class Batch32ETests
{
    private const string AlphaMark = "Qz7AlphaMark";
    private const string BravoMark = "Qz7BravoMark";
    private const string Library = "(shared library)";
    private const string ByType = "(by type)";
    private static readonly DateTime ProbeDate = new(2031, 6, 15, 15, 0, 0, DateTimeKind.Utc);

    // The table an action's plain `id` names, per controller.
    private static readonly Dictionary<string, string> ControllerRows = new(StringComparer.Ordinal)
    {
        ["Account"] = "AgentUsers",
        ["Articles"] = "Articles",
        ["Billing"] = "Invoices",
        ["Booking"] = "Bookings",
        ["Campaigns"] = "DripCampaigns",
        ["ClientInvoices"] = "ClientInvoices",
        ["Clients"] = "Clients",
        ["DocumentRequests"] = "ClientDocumentRequests",
        ["Documents"] = "AgentDocuments",
        ["ECards"] = "ECards",
        ["ELetters"] = "ELetters",
        ["Forms"] = "WebsiteForms",
        ["Newsletter"] = "NewsLetters",
        ["Polls"] = "PollSurveys",
        ["PortalRequests"] = "PortalAppointmentRequests",
        ["RecurringInvoices"] = "RecurringInvoiceSchedules",
        ["ReferAFriend"] = "Referrals",
        ["SocialPosts"] = "SocialPostDrafts",
        ["Support"] = "SupportTickets",
        ["Team"] = "TeamMembers",
        ["Testimonials"] = "TestimonialSubmissions",
        ["Website"] = "AgentDomains",
        ["WebsiteBuilder"] = "WebsiteBuilderImports",
        ["WebsiteLeads"] = "WebsiteLeads",
        ["WebsitePages"] = "WebsitePages",
    };

    // Where an action's `id` names something other than its controller's row (read in each action's first lines).
    private static readonly Dictionary<string, string> ActionRows = new(StringComparer.Ordinal)
    {
        ["Clients.DownloadPortalDocument.id"] = "PortalDocuments",
        ["Clients.DeletePortalDocument.id"] = "PortalDocuments",
        ["Clients.DeleteAccountType.id"] = "ClientCategories",
        ["Clients.UpdateAccountType.id"] = "ClientCategories",
        ["Clients.Restore.id"] = "ClientRecycleBinItems",
        ["Clients.DeleteLifeEvent.id"] = "ClientLifeEvents",
        ["Clients.CompleteFollowUp.id"] = "ClientFollowUps",
        ["Clients.DeleteFollowUp.id"] = "ClientFollowUps",
        ["DocumentRequests.DeleteList.id"] = "DocumentRequestTemplates",
        ["Booking.DeleteKind.id"] = "MeetingTypes",
        ["Booking.SaveKind.Id"] = "MeetingTypes",
        ["Newsletter.CancelSend.id"] = "NewsLetterSends",
        ["Newsletter.DeleteArticle.id"] = "NewsLetterArticles",
        ["Newsletter.AddArticle.Id"] = "NewsLetterArticles",   // the posted NewsLetterArticle's own Id
        ["Website.Save.Id"] = "AgentWebsites",                 // the posted AgentWebsite's own Id
        ["WebsitePages.DescribeImage.id"] = "WebsiteMediaAssets",
        ["WebsitePages.DeleteImage.id"] = "WebsiteMediaAssets",
        ["WebsitePages.PreviewUnsaved.id"] = "WebsiteContentBlocks",
        ["WebsitePages.UpdateBlock.id"] = "WebsiteContentBlocks",
        ["WebsitePages.DeleteBlock.id"] = "WebsiteContentBlocks",
        ["WebsitePages.MoveBlock.id"] = "WebsiteContentBlocks",
        // EmailActivity.Details(type, id): the id's table depends on `type`; driven once per kind (EmailActivityKinds).
        ["EmailActivity.Details.id"] = ByType,
    };

    // Every other id, by its name (parameters and model properties alike).
    private static readonly Dictionary<string, string> SlotRows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["clientId"] = "Clients",
        ["clientIds"] = "Clients",
        ["sampleClientId"] = "Clients",
        ["newsletterId"] = "NewsLetters",
        ["articleId"] = "Articles",
        ["articleIds"] = "Articles",
        ["stepId"] = "DripCampaignSteps",
        ["enrollmentId"] = "DripCampaignEnrollments",
        ["formId"] = "WebsiteForms",
        ["websiteFormId"] = "WebsiteForms",
        ["clientCategoryId"] = "ClientCategories",
        ["accountTypeId"] = "ClientCategories",
        ["categoryIds"] = "ClientCategories",
        ["invoiceId"] = "Invoices",
        ["itemId"] = "ClientDocumentRequestItems",
        ["sendId"] = "PollSends",
        ["pollSurveyId"] = "PollSurveys",
        ["pageId"] = "WebsitePages",
        ["parentPageId"] = "WebsitePages",
        ["blockId"] = "WebsiteContentBlocks",
        ["agentDocumentId"] = "AgentDocuments",
        ["ImageAssetId"] = "WebsiteMediaAssets",
        ["ids"] = "WebsiteLeads",
        ["AgentUserId"] = "AgentUsers",
    };

    // Ids of the shared library (starter templates and forms, packages): not an adviser's row, nothing to isolate.
    private static readonly HashSet<string> LibrarySlots = new(StringComparer.OrdinalIgnoreCase)
    {
        "templateId", "starterFormId", "billingRuleId", "packageId", "stockPictureId",
    };

    // Actions this test cannot drive, each with its reason. Keep it short; every entry must name a real action.
    private static readonly Dictionary<string, string> Skips = new(StringComparer.Ordinal)
    {
        // The ownership check lives in IBillingService (PayPalBillingService.ResumePaymentAsync and
        // CancelPendingPaymentAsync, IPRO.Billing/PayPalBillingService.cs:828 and :894, both filter by the adviser),
        // and that service calls PayPal, so here it is an inert stand-in: a pass would prove nothing about it.
        ["Billing.ResumePayment"] = "ownership is checked inside PayPalBillingService, which reaches PayPal (inert here)",
        ["Billing.CancelPendingPayment"] = "ownership is checked inside PayPalBillingService, which reaches PayPal (inert here)",
    };

    // GET actions the owner control cannot open even for their owner in a test, each with its reason.
    private static readonly Dictionary<string, string> OwnerControlSkips = new(StringComparer.Ordinal)
    {
        ["WebsiteBuilder.Review"] = "plans a real Template Builder package; the seeded import has none",
    };

    // EmailActivity.Details(type, id): each kind of send and the table its id names.
    private static readonly (string Type, string Table)[] EmailActivityKinds =
    {
        ("newsletter", "NewsLetterSends"), ("ecard", "ECards"), ("eletter", "ELetters"), ("poll", "PollSends"),
        ("didyouknow", "Articles"), ("drip", "DripCampaignSteps"), ("invoice", "ClientInvoiceEmails"),
    };

    // String arguments an action checks before it looks a row up: given values it accepts, so the ownership
    // check is reached. None carries a mark, so an echo of an argument is never mistaken for a leak.
    private static readonly Dictionary<string, Func<SeededRows, string>> StringArgs = new(StringComparer.Ordinal)
    {
        ["direction"] = _ => "down",
        ["status"] = _ => WebsiteLeadStatuses.Contacted,
        ["confirmDomainName"] = target => target.DomainName,
        ["url"] = target => target.GalleryUrl,
        ["imageUrl"] = _ => "https://store.example.test/website-media/probe.jpg",
        ["occasion"] = _ => "probe-design",
        ["templateKey"] = _ => "probe",
        ["blockType"] = _ => "Text",
        ["slug"] = _ => "probe-page",
        ["email"] = _ => "probe@example.test",
    };

    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_id_taking_adviser_action_is_mapped_or_skipped()
    {
        var plans = DiscoverPlans();

        var unmapped = plans.SelectMany(p => p.Unmapped.Select(slot => $"{p.Name}({slot})")).ToList();
        Assert.True(unmapped.Count == 0,
            "These adviser actions take an id this test cannot place. Name its table in ControllerRows, ActionRows or " +
            "SlotRows of Batch32ETests (or LibrarySlots for a shared-library id):\n  " + string.Join("\n  ", unmapped));

        // A map entry or skip that names no action any more is stale: it would hide a rename.
        var names = plans.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var stale = Skips.Keys.Concat(OwnerControlSkips.Keys).Where(key => !names.Contains(key))
            .Concat(ActionRows.Keys.Where(key => !names.Contains(key[..key.LastIndexOf('.')])))
            .ToList();
        Assert.True(stale.Count == 0, "Entries naming no adviser action: " + string.Join(", ", stale));

        // The reflection itself must still find the portal: these are a few of the actions X06-05 names.
        foreach (var expected in new[] { "Documents.Download", "Documents.Delete", "Clients.AddComment", "Clients.AddLifeEvent",
                     "Clients.DeleteLifeEvent", "Clients.CompleteFollowUp", "Clients.DeleteFollowUp", "PortalMessages.Thread",
                     "RecurringInvoices.Pause", "ClientInvoices.ConvertToInvoice" })
        {
            Assert.Contains(expected, names);
        }
    }

    [Fact]
    public async Task Adviser_B_reaches_none_of_adviser_A_rows_through_any_id_taking_action()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (a, b, owned, start) = await SeedTwoAdvisersAsync(testDb);

        var plans = DiscoverPlans();
        var failures = new List<string>();
        var driven = 0;
        var calls = 0;
        var before = start;
        foreach (var plan in plans.Where(p => p.SkipReason == null && p.Unmapped.Count == 0))
        {
            driven++;
            foreach (var variant in Variants(plan, target: a, others: b))
            {
                calls++;
                var label = $"{plan.Name} [{variant.Label}]";
                await using (var db = testDb.CreateContext())
                {
                    var controller = new Resolver(db).Build(plan.Controller, Adviser(b.AgentId));
                    var (result, _) = await InvokeAsync(controller, plan.Method, variant.Args);
                    var scan = new LeakScan(AlphaMark);
                    scan.Scan(result, "result");
                    scan.Scan(controller.ViewData, "ViewData");
                    scan.Scan(controller.TempData, "TempData");
                    failures.AddRange(scan.Found.Select(found => $"{label}: adviser B was shown adviser A's data at {found}"));
                }

                await using (var probe = testDb.CreateContext())
                {
                    var after = await TableSnapshot.TakeAsync(probe, AgentDataEraser.CoveredTables);
                    failures.AddRange(owned.Problems(before, after).Select(problem => $"{label}: {problem}"));
                    before = after;
                }
            }
        }

        Assert.True(failures.Count == 0,
            $"CROSS-ADVISER ACCESS ({failures.Count} findings over {calls} calls of {driven} actions):\n  " + string.Join("\n  ", failures.Take(60)));
        // The reflection found the portal (about 160 id-taking actions, about 220 calls, in batch 32); far fewer means
        // it broke.
        Assert.True(driven >= 100, $"Only {driven} id-taking adviser actions were driven.");
    }

    // The control for the matrix: the same ids, used by their owner on the GET actions, must open. An id mapped to the
    // wrong table would make B's Not Found meaningless; here it shows up as the owner's own Not Found.
    [Fact]
    public async Task Adviser_A_opens_their_own_rows_with_the_same_ids()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (a, _, _, _) = await SeedTwoAdvisersAsync(testDb);

        var failures = new List<string>();
        var opened = 0;
        var showedMark = 0;
        foreach (var plan in DiscoverPlans().Where(p => p.SkipReason == null && p.Unmapped.Count == 0 && p.IsGet && !OwnerControlSkips.ContainsKey(p.Name)))
        {
            foreach (var variant in Variants(plan, target: a, others: a).Take(plan.Slots.Any(s => s.Kind == ByType) ? int.MaxValue : 1))
            {
                await using var db = testDb.CreateContext();
                var controller = new Resolver(db).Build(plan.Controller, Adviser(a.AgentId));
                var (result, thrown) = await InvokeAsync(controller, plan.Method, variant.Args);
                var label = $"{plan.Name} [{variant.Label}]";
                if (thrown != null)
                {
                    failures.Add($"{label}: threw {thrown.GetType().Name}: {thrown.Message}");
                    continue;
                }
                if (IsRefusal(result))
                {
                    failures.Add($"{label}: refused its own adviser ({result!.GetType().Name}); is the id mapped to the right table?");
                    continue;
                }
                opened++;
                var scan = new LeakScan(AlphaMark);
                scan.Scan(result, "result");
                scan.Scan(controller.ViewData, "ViewData");
                if (scan.Found.Count > 0) showedMark++;
            }
        }

        Assert.True(failures.Count == 0, "The owner could not open their own rows:\n  " + string.Join("\n  ", failures));
        Assert.True(opened >= 30, $"Only {opened} GET actions were opened by their owner.");
        // The leak scan must be able to see A's text where it is shown, or the matrix above could never fail.
        Assert.True(showedMark > 0, "No owner page showed the owner's own text: the leak scan sees nothing.");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Seeding: B first, then A, so A's rows are exactly the rows that came after the first snapshot.

    private static async Task<(SeededRows A, SeededRows B, Ownership Owned, TableSnapshot Start)> SeedTwoAdvisersAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();

        // The shared library the e-card and e-letter pages choose from (not an adviser's rows).
        db.Add(new ECardDesign { Key = "probe-design", Occasion = "birthday", Name = "Probe", IsActive = true });
        db.Add(new ELetterTemplate { Key = "probe", Name = "Probe", Subject = "Probe", Body = "Probe", IsActive = true });
        await db.SaveChangesAsync();

        var bSeed = await AgentErasureOrphanTests.SeedAgentWithFormSubmissionAsync(db, "matrix-b");
        var b = await AgentErasureOrphanTests.SeedEveryCoveredTableAsync(db, bSeed, BravoMark);
        var withoutA = await TableSnapshot.TakeAsync(db, AgentDataEraser.CoveredTables);

        var aSeed = await AgentErasureOrphanTests.SeedAgentWithFormSubmissionAsync(db, "matrix-a");
        var a = await AgentErasureOrphanTests.SeedEveryCoveredTableAsync(db, aSeed, AlphaMark);
        var start = await TableSnapshot.TakeAsync(db, AgentDataEraser.CoveredTables);
        Assert.True(start.Missing.Count == 0, "Covered tables missing from the test schema: " + string.Join(", ", start.Missing));

        return (a, b, new Ownership(withoutA, start), start);
    }

    private static ClaimsPrincipal Adviser(int agentId) =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private static bool IsRefusal(object? result) =>
        result is ForbidResult or ChallengeResult or UnauthorizedResult
        || result is IStatusCodeActionResult { StatusCode: 404 or 403 or 401 };

    // ---------------------------------------------------------------------------------------------------------------
    // Discovery

    private sealed record Slot(string Name, string Kind, int Position, PropertyInfo? Property);

    private sealed record Plan(string Name, Type Controller, MethodInfo Method, List<Slot> Slots, List<string> Unmapped, string? SkipReason, bool IsGet);

    private sealed record Variant(string Label, object?[] Args);

    private static List<Plan> DiscoverPlans()
    {
        var plans = new List<Plan>();
        var controllers = typeof(DocumentsController).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(Controller).IsAssignableFrom(t) && t.Namespace == "IPRO.Web.Controllers")
            .OrderBy(t => t.Name, StringComparer.Ordinal);
        foreach (var type in controllers)
        {
            if (type.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any()) continue;
            var classAuth = type.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
            if (classAuth.Any(x => !string.IsNullOrEmpty(x.AuthenticationSchemes))) continue;   // the client portal's scheme
            var controllerName = type.Name[..^"Controller".Length];

            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null)
                .OrderBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.GetParameters().Length);
            foreach (var method in methods)
            {
                if (method.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any()) continue;
                var methodAuth = method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
                if (classAuth.Count == 0 && methodAuth.Count == 0) continue;   // not behind the adviser's sign-in
                if (methodAuth.Any(x => !string.IsNullOrEmpty(x.AuthenticationSchemes))) continue;

                var name = $"{controllerName}.{method.Name}";
                var slots = new List<Slot>();
                var unmapped = new List<string>();
                var library = 0;
                foreach (var parameter in method.GetParameters())
                {
                    if (IsIdType(parameter.ParameterType) && IsIdName(parameter.Name!))
                    {
                        Place(parameter.Name!, parameter.Position, null);
                    }
                    else if (IsModel(parameter.ParameterType))
                    {
                        foreach (var property in parameter.ParameterType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                     .Where(x => x.CanWrite && x.GetIndexParameters().Length == 0 && IsIdType(x.PropertyType) && IsIdName(x.Name)))
                        {
                            Place(property.Name, parameter.Position, property);
                        }
                    }
                }
                if (slots.Count == 0 && unmapped.Count == 0 && library == 0) continue;   // takes no id

                var skip = Skips.TryGetValue(name, out var reason) ? reason
                    : slots.Count == 0 && unmapped.Count == 0 ? "takes only a shared library id"
                    : null;
                var isGet = !method.GetCustomAttributes<HttpMethodAttribute>(inherit: true)
                    .Any(x => x.HttpMethods.Any(verb => !string.Equals(verb, "GET", StringComparison.OrdinalIgnoreCase)));
                plans.Add(new Plan(name, type, method, slots, unmapped, skip, isGet));

                void Place(string slotName, int position, PropertyInfo? property)
                {
                    var kind = KindOf(controllerName, method.Name, slotName);
                    if (kind == Library) library++;
                    else if (kind == null) unmapped.Add(slotName);
                    else slots.Add(new Slot(slotName, kind, position, property));
                }
            }
        }
        return plans;
    }

    private static string? KindOf(string controller, string action, string slot)
    {
        if (ActionRows.TryGetValue($"{controller}.{action}.{slot}", out var exact)) return exact;
        if (LibrarySlots.Contains(slot)) return Library;
        if (slot.Equals("id", StringComparison.OrdinalIgnoreCase))
            return ControllerRows.TryGetValue(controller, out var row) ? row : null;
        return SlotRows.TryGetValue(slot, out var byName) ? byName : null;
    }

    private static bool IsIdName(string name) =>
        name.Equals("id", StringComparison.OrdinalIgnoreCase) || name.Equals("ids", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("Id", StringComparison.Ordinal) || name.EndsWith("Ids", StringComparison.Ordinal);

    private static bool IsIdType(Type type) =>
        type == typeof(int) || type == typeof(int?) || type == typeof(long) || type == typeof(long?) || IsIdList(type);

    private static bool IsIdList(Type type) =>
        type == typeof(int[]) || type == typeof(List<int>) || type == typeof(IEnumerable<int>) || type == typeof(IList<int>)
        || type == typeof(ICollection<int>) || type == typeof(IReadOnlyList<int>) || type == typeof(IReadOnlyCollection<int>);

    private static bool IsModel(Type type) =>
        type.IsClass && !type.IsAbstract && type != typeof(string) && (type.Namespace ?? string.Empty).StartsWith("IPRO.", StringComparison.Ordinal);

    // ---------------------------------------------------------------------------------------------------------------
    // Arguments

    // One variant per id: that id is the target's, every other id is `others`' own. For the owner control both are A.
    private static IEnumerable<Variant> Variants(Plan plan, SeededRows target, SeededRows others)
    {
        if (plan.Slots.Any(s => s.Kind == ByType))
        {
            foreach (var (type, table) in EmailActivityKinds)
            {
                yield return new Variant($"{type}", BuildArgs(plan, slot => target.Ids[slot.Kind == ByType ? table : slot.Kind], target, type));
            }
            yield break;
        }
        for (var i = 0; i < plan.Slots.Count; i++)
        {
            var aimed = plan.Slots[i];
            yield return new Variant(aimed.Name, BuildArgs(plan, slot => ReferenceEquals(slot, aimed) ? target.Ids[slot.Kind] : NotAimed(plan, slot, others), target, null));
        }
    }

    // The ids not aimed at A are `others`' own, except a new record's own Id on a Create action: that stays 0 (new),
    // so "create one for A's client" is really tried instead of failing on an existing key.
    private static int NotAimed(Plan plan, Slot slot, SeededRows others) =>
        slot.Property?.Name == "Id" && plan.Method.Name.StartsWith("Create", StringComparison.Ordinal) ? 0 : others.Ids[slot.Kind];

    private static object?[] BuildArgs(Plan plan, Func<Slot, int> idFor, SeededRows target, string? typeArg)
    {
        var parameters = plan.Method.GetParameters();
        var args = new object?[parameters.Length];
        foreach (var parameter in parameters)
        {
            var own = plan.Slots.FirstOrDefault(s => s.Position == parameter.Position && s.Property == null);
            if (own != null)
            {
                args[parameter.Position] = IdValue(parameter.ParameterType, idFor(own));
                continue;
            }
            if (IsModel(parameter.ParameterType))
            {
                var model = NewModel(parameter.ParameterType);
                if (model != null)
                {
                    foreach (var slot in plan.Slots.Where(s => s.Position == parameter.Position && s.Property != null))
                    {
                        slot.Property!.SetValue(model, IdValue(slot.Property.PropertyType, idFor(slot)));
                    }
                }
                args[parameter.Position] = model;
                continue;
            }
            args[parameter.Position] = PlainArg(parameter, target, typeArg);
        }
        return args;
    }

    private static object IdValue(Type type, int id)
    {
        if (type == typeof(int) || type == typeof(int?)) return id;
        if (type == typeof(long) || type == typeof(long?)) return (long)id;
        if (type == typeof(int[])) return new[] { id };
        return new List<int> { id };
    }

    // A model with the text fields an action usually requires filled in, so it gets as far as its ownership check.
    private static object? NewModel(Type type)
    {
        object? model;
        try { model = Activator.CreateInstance(type); }
        catch (Exception) { return null; }
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.CanWrite && p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0))
        {
            if (!string.IsNullOrEmpty(property.GetValue(model) as string)) continue;
            if (property.Name == "Email") property.SetValue(model, "probe@example.test");
            else if (property.Name is "FirstName" or "LastName" or "Title" or "Subject" or "Name" or "Body" or "HtmlBody" or "Message")
                property.SetValue(model, "Probe text");
        }
        return model;
    }

    private static object? PlainArg(ParameterInfo parameter, SeededRows target, string? typeArg)
    {
        var type = parameter.ParameterType;
        var name = parameter.Name ?? string.Empty;
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (name == "type" && typeArg != null) return typeArg;
        if (parameter.HasDefaultValue)
        {
            var value = parameter.DefaultValue;
            if (value == null || value is DBNull || value is Missing)
                return type.IsValueType && Nullable.GetUnderlyingType(type) == null ? Activator.CreateInstance(type) : null;
            return underlying.IsEnum ? Enum.ToObject(underlying, value) : value;
        }
        if (type == typeof(string)) return StringArgs.TryGetValue(name, out var text) ? text(target) : "Probe text";
        if (underlying == typeof(DateTime)) return ProbeDate;
        if (underlying == typeof(bool)) return false;
        if (underlying.IsEnum) return Enum.GetValues(underlying).GetValue(0);
        if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short) || underlying == typeof(decimal)
            || underlying == typeof(double) || underlying == typeof(float))
            return Convert.ChangeType(1, underlying, System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(IFormFile)) return ProbeFile(name);
        if (type.IsAssignableFrom(typeof(List<IFormFile>))) return new List<IFormFile> { ProbeFile(name) };
        if (type.IsAssignableFrom(typeof(List<string>))) return new List<string> { "Probe text" };
        if (type == typeof(int[])) return Array.Empty<int>();
        if (IsModel(type)) return NewModel(type);
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private static IFormFile ProbeFile(string name)
    {
        var bytes = Encoding.ASCII.GetBytes("probe file");
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, name, "probe.pdf")
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/pdf"
        };
    }

    private static async Task<(object? Result, Exception? Thrown)> InvokeAsync(Controller controller, MethodInfo method, object?[] args)
    {
        try
        {
            var raw = method.Invoke(controller, args);
            if (raw is Task task)
            {
                await task;
                var returns = method.ReturnType;
                raw = returns.IsGenericType && returns.GetGenericTypeDefinition() == typeof(Task<>)
                    ? returns.GetProperty(nameof(Task<int>.Result))!.GetValue(task)
                    : null;
            }
            return (raw, null);
        }
        catch (TargetInvocationException e)
        {
            return (null, e.InnerException ?? e);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Building a controller

    // The app's own services that may hold an ownership rule, built for real; every other interface is inert.
    private static readonly HashSet<string> RealServices = new(StringComparer.Ordinal)
    {
        "ClientService", "NewsLetterService", "WebsiteService", "AgentService", "ClientInvoiceService",
        "EmailConsentService", "EmailDeliveryTracker", "ContactImporter",
    };

    private sealed class Resolver
    {
        private readonly IPRODbContext _db;

        public Resolver(IPRODbContext db) => _db = db;

        public Controller Build(Type controllerType, ClaimsPrincipal user)
        {
            var controller = (Controller?)Construct(controllerType, 0)
                ?? throw new InvalidOperationException($"{controllerType.Name} could not be built.");
            return Lock583.Prepare(controller, user);
        }

        private object? Construct(Type type, int depth)
        {
            if (depth > 6) return null;
            var constructor = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
            if (constructor == null) return null;
            var args = constructor.GetParameters().Select(p => Resolve(p.ParameterType, p, depth + 1)).ToArray();
            return constructor.Invoke(args);
        }

        private object? Resolve(Type type, ParameterInfo? parameter, int depth)
        {
            if (type == typeof(IPRODbContext) || type == typeof(Microsoft.EntityFrameworkCore.DbContext)) return _db;
            if (type == typeof(IPRO.DataAccess.Repositories.IUnitOfWork)) return new IPRO.DataAccess.Repositories.UnitOfWork(_db);
            if (type == typeof(IConfiguration)) return Lock583.Config;
            if (type == typeof(IPRO.Business.Interfaces.IPackageEntitlementService)) return new Lock583.GrantAll();
            if (type == typeof(IDataProtectionProvider)) return new EphemeralDataProtectionProvider();
            if (type == typeof(ILogger)) return NullLogger.Instance;
            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();
                var argument = type.GetGenericArguments()[0];
                if (definition == typeof(ILogger<>))
                {
                    var loggerType = typeof(NullLogger<>).MakeGenericType(argument);
                    return loggerType.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) ?? Activator.CreateInstance(loggerType);
                }
                if (definition == typeof(Microsoft.Extensions.Options.IOptions<>))
                {
                    return typeof(Microsoft.Extensions.Options.Options).GetMethod(nameof(Microsoft.Extensions.Options.Options.Create))!
                        .MakeGenericMethod(argument).Invoke(null, new[] { Activator.CreateInstance(argument) });
                }
                if (definition == typeof(IEnumerable<>)) return Array.CreateInstance(argument, 0);
                if (definition == typeof(Microsoft.AspNetCore.Identity.IPasswordHasher<>))
                {
                    return Activator.CreateInstance(typeof(Microsoft.AspNetCore.Identity.PasswordHasher<>).MakeGenericType(argument), new object?[] { null });
                }
            }
            if (type.IsInterface)
            {
                var real = RealImplementation(type);
                if (real != null) return Construct(real, depth);
                if (parameter is { HasDefaultValue: true }) return parameter.DefaultValue;
                return InertProxy.For(type);
            }
            if (type.IsClass && (type.Namespace ?? string.Empty).StartsWith("IPRO.", StringComparison.Ordinal)) return Construct(type, depth);
            if (parameter is { HasDefaultValue: true }) return parameter.DefaultValue is DBNull or Missing ? null : parameter.DefaultValue;
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        private static Type? RealImplementation(Type contract)
        {
            if (!(contract.Namespace ?? string.Empty).StartsWith("IPRO.", StringComparison.Ordinal)) return null;
            return AppDomain.CurrentDomain.GetAssemblies()
                .Where(assembly => (assembly.GetName().Name ?? string.Empty).StartsWith("IPRO.", StringComparison.Ordinal))
                .SelectMany(LoadableTypes)
                .FirstOrDefault(t => t.IsClass && !t.IsAbstract && RealServices.Contains(t.Name) && contract.IsAssignableFrom(t));
        }

        private static IEnumerable<Type> LoadableTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null)!; }
        }
    }

    // A stand-in for any outside service: every call does nothing and answers empty (no email, no file, no HTTP).
    // A file asked for is a small stream, so a download the owner may make returns a file, not Not Found.
    public class InertProxy : DispatchProxy
    {
        public static object? For(Type contract)
        {
            try
            {
                var create = typeof(DispatchProxy).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == nameof(DispatchProxy.Create) && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 2);
                return create.MakeGenericMethod(contract, typeof(InertProxy)).Invoke(null, null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod?.ReturnType);

        private static object? Answer(Type? type)
        {
            if (type == null || type == typeof(void)) return null;
            if (type == typeof(Task)) return Task.CompletedTask;
            if (type == typeof(ValueTask)) return default(ValueTask);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = type.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, new[] { Empty(inner) });
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                return Activator.CreateInstance(type, Empty(type.GetGenericArguments()[0]));
            }
            return Empty(type);
        }

        private static object? Empty(Type type)
        {
            if (type == typeof(string)) return string.Empty;
            if (type == typeof(Stream) || type == typeof(MemoryStream)) return new MemoryStream(Encoding.ASCII.GetBytes("probe file"));
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The two oracles

    // Looks through what an action handed back for a mark: strings, bytes and streams, collections, dictionaries,
    // the app's own objects and anonymous objects, and the MVC result types; framework internals are not entered.
    private sealed class LeakScan
    {
        private readonly string _mark;
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);

        public LeakScan(string mark) => _mark = mark;

        public List<string> Found { get; } = new();

        public void Scan(object? value, string path, int depth = 0)
        {
            if (value == null || depth > 10 || Found.Count > 5) return;
            switch (value)
            {
                case string text:
                    if (text.Contains(_mark, StringComparison.OrdinalIgnoreCase)) Found.Add($"{path} (\"{Cut(text)}\")");
                    return;
                case byte[] bytes:
                    Scan(Encoding.UTF8.GetString(bytes), path, depth);
                    return;
                case MemoryStream stream:
                    Scan(stream.ToArray(), path, depth);
                    return;
                case Stream or Delegate or MemberInfo or Assembly:
                    return;
            }
            var type = value.GetType();
            if (type.IsPrimitive || type.IsEnum || value is decimal or DateTime or DateTimeOffset or TimeSpan or Guid) return;
            if (!type.IsValueType && !_seen.Add(value)) return;
            if (value is ViewDataDictionary viewData) Scan(viewData.Model, path + ".Model", depth + 1);
            if (value is IEnumerable sequence)
            {
                var index = 0;
                try
                {
                    foreach (var item in sequence)
                    {
                        if (index >= 500) break;
                        Scan(item, $"{path}[{index++}]", depth + 1);
                    }
                }
                catch (Exception)
                {
                    // A sequence that cannot be read here shows nothing.
                }
                return;
            }
            if (!Inspectable(type)) return;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0) continue;
                object? inner;
                try { inner = property.GetValue(value); }
                catch (Exception) { continue; }
                Scan(inner, path + "." + property.Name, depth + 1);
            }
        }

        private static bool Inspectable(Type type)
        {
            var space = type.Namespace ?? string.Empty;
            if (space.StartsWith("IPRO.", StringComparison.Ordinal)) return true;
            if (type.Name.Contains("AnonymousType", StringComparison.Ordinal)) return true;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)) return true;
            if (space == "System" && (type.Name.StartsWith("ValueTuple", StringComparison.Ordinal) || type.Name.StartsWith("Tuple", StringComparison.Ordinal))) return true;
            return space == "Microsoft.AspNetCore.Mvc" && type.Name.Contains("Result", StringComparison.Ordinal);
        }

        private static string Cut(string text) => text.Length <= 80 ? text : text[..80] + "...";
    }

    // A's rows (the rows that came with A's seed) and A's ids per table, and the check run after every call.
    private sealed class Ownership
    {
        private readonly Dictionary<string, HashSet<string>> _rowKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _ids = new(StringComparer.OrdinalIgnoreCase);

        public Ownership(TableSnapshot withoutA, TableSnapshot withA)
        {
            foreach (var table in AgentDataEraser.CoveredTables)
            {
                var rows = withA.RowsNotIn(withoutA, table);
                _rowKeys[table] = rows.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
                _ids[table] = rows.Where(r => r.Columns.ContainsKey("Id")).Select(r => r.Columns["Id"]).ToHashSet(StringComparer.Ordinal);
            }
        }

        public List<string> Problems(TableSnapshot before, TableSnapshot after)
        {
            var problems = new List<string>();
            foreach (var table in AgentDataEraser.CoveredTables)
            {
                if (_rowKeys[table].Any(key => !after.Contains(table, key)))
                    problems.Add($"a row of adviser A's in {table} was changed or removed");
                foreach (var row in after.RowsNotIn(before, table))
                {
                    if (row.Columns.Values.Any(v => v.Contains(AlphaMark, StringComparison.OrdinalIgnoreCase)))
                        problems.Add($"a new or changed row in {table} carries adviser A's text");
                    foreach (var (column, value) in row.Columns)
                    {
                        if (column.Equals("Id", StringComparison.OrdinalIgnoreCase) || !column.EndsWith("Id", StringComparison.Ordinal)) continue;
                        var target = TableOf(column);
                        if (target != null && _ids.TryGetValue(target, out var ids) && ids.Contains(value))
                            problems.Add($"a new or changed row in {table} now points at adviser A's {target} row ({column} = {value})");
                    }
                }
            }
            return problems;
        }

        // The table an ...Id column points at: the join table's two columns and a page's parent by name, the rest by
        // the plural of the column's stem (ClientId -> Clients, ClientCategoryId -> ClientCategories).
        private static string? TableOf(string column)
        {
            var named = column switch
            {
                "ClientsId" => "Clients",
                "CategoriesId" => "ClientCategories",
                "ParentPageId" => "WebsitePages",
                "FriendAgentUserId" => "AgentUsers",
                _ => null
            };
            if (named != null) return named;
            var stem = column[..^2];
            var candidates = new List<string> { stem + "s", stem };
            if (stem.EndsWith('y')) candidates.Add(stem[..^1] + "ies");
            return candidates.FirstOrDefault(c => AgentDataEraser.CoveredTables.Contains(c, StringComparer.OrdinalIgnoreCase));
        }
    }
}
