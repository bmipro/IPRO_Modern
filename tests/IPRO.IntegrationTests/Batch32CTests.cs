using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 32 group C (the sweeps of 2026-12-10):
//   X02-06  the portal checked a POST's antiforgery token only where the action said so; an action that named no verb
//           (about 100 of them, BillingController.PayPalReturn and Cancel among them) answered a POST from any site
//           with no check. Every POST, PUT, PATCH and DELETE is now checked by default (AutoValidateAntiforgeryToken in
//           Program.cs, as SuperAdmin's); the few that cannot carry a token say so ([IgnoreAntiforgeryToken]) and are
//           listed with their reason in Batch24AccountTests.PostsWithoutAToken.
// These tests run the filter itself, made by the same services and options Program.cs sets up, against the actions'
// own attributes placed as MVC places them (the global filter first, then the controller's, then the action's).
public class Batch32CTests
{
    [Fact]
    public async Task A_POST_with_no_token_to_an_action_that_names_no_verb_is_refused()
    {
        await using var services = Services();
        var global = GlobalFilter(services);

        // The finding's own examples: verb-less, so they answer a POST, and before X02-06 nothing checked one.
        foreach (var action in new[] { nameof(BillingController.PayPalReturn), nameof(BillingController.Cancel) })
        {
            var result = await RunAsync(global, Pipeline(global, typeof(BillingController), Unique(typeof(BillingController), action)), Request(services, "POST"));
            var refused = Assert.IsAssignableFrom<BadRequestResult>(result);
            Assert.Equal(StatusCodes.Status400BadRequest, refused.StatusCode);
        }

        // The other unsafe verbs too; a GET, a HEAD and an OPTIONS are never checked.
        var payPalReturn = Pipeline(global, typeof(BillingController), Unique(typeof(BillingController), nameof(BillingController.PayPalReturn)));
        foreach (var verb in new[] { "PUT", "PATCH", "DELETE" })
            Assert.IsAssignableFrom<BadRequestResult>(await RunAsync(global, payPalReturn, Request(services, verb)));
        foreach (var verb in new[] { "GET", "HEAD", "OPTIONS" })
            Assert.Null(await RunAsync(global, payPalReturn, Request(services, verb)));
    }

    [Fact]
    public async Task A_POST_that_carries_the_token_passes_as_the_portal_sends_it_in_a_header_or_a_form_field()
    {
        await using var services = Services();
        var global = GlobalFilter(services);
        var antiforgery = services.GetRequiredService<IAntiforgery>();
        var options = services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;

        // The page the adviser opened: it set the cookie and wrote the token into the page.
        var page = Request(services, "GET");
        var tokens = antiforgery.GetAndStoreTokens(page);
        Assert.False(string.IsNullOrEmpty(tokens.CookieToken));
        // The name the portal's fetch calls send (domain-guide.js, WebsitePages/Edit, Register's promo check).
        Assert.Equal("RequestVerificationToken", tokens.HeaderName);
        Assert.Equal("__RequestVerificationToken", tokens.FormFieldName);

        var pipeline = Pipeline(global, typeof(BillingController), Unique(typeof(BillingController), nameof(BillingController.PayPalReturn)));

        var byHeader = Request(services, "POST");
        byHeader.Request.Headers.Cookie = options.Cookie.Name + "=" + tokens.CookieToken;
        byHeader.Request.Headers[tokens.HeaderName!] = tokens.RequestToken;
        Assert.Null(await RunAsync(global, pipeline, byHeader));

        var byForm = Request(services, "POST");
        byForm.Request.Headers.Cookie = options.Cookie.Name + "=" + tokens.CookieToken;
        byForm.Request.ContentType = "application/x-www-form-urlencoded";
        byForm.Features.Set<IFormFeature>(new FormFeature(new FormCollection(new Dictionary<string, StringValues>
        {
            [tokens.FormFieldName] = tokens.RequestToken
        })));
        Assert.Null(await RunAsync(global, pipeline, byForm));

        // The cookie alone is not enough: that is what another site's form would bring.
        var cookieOnly = Request(services, "POST");
        cookieOnly.Request.Headers.Cookie = options.Cookie.Name + "=" + tokens.CookieToken;
        Assert.IsAssignableFrom<BadRequestResult>(await RunAsync(global, pipeline, cookieOnly));
    }

    [Fact]
    public async Task Every_listed_exemption_lets_a_POST_with_no_token_through_and_nothing_else_does()
    {
        await using var services = Services();
        var global = GlobalFilter(services);

        foreach (var (name, _) in Batch24AccountTests.PostsWithoutAToken)
        {
            var parts = name.Split('.');
            var type = typeof(AccountController).Assembly.GetType("IPRO.Web.Controllers." + parts[0]);
            Assert.True(type != null, name + ": the controller exists");
            var answering = type!.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.Name == parts[1] && AnswersAPost(m))
                .ToList();
            var method = Assert.Single(answering);
            Assert.Null(await RunAsync(global, Pipeline(global, type, method), Request(services, "POST")));
        }

        // The webhooks and the invoice link's buttons, which carried no attribute at all before X02-06, are among them.
        var listed = Batch24AccountTests.PostsWithoutAToken.Select(p => p.Action).ToHashSet(StringComparer.Ordinal);
        foreach (var name in new[]
                 {
                     "BillingController.Webhook", "PaymentsWebhookController.Stripe", "ClientDocumentController.Seen",
                     "ClientDocumentController.Approve", "ClientDocumentController.Decline", "ErrorController.Status"
                 })
            Assert.Contains(name, listed);

        // An action that says nothing about the token or its verb is checked: every such page of the client list, for example.
        var silent = typeof(ClientsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => AnswersAPost(m)
                        && !m.GetCustomAttributes(true).OfType<IActionHttpMethodProvider>().Any()
                        && !m.IsDefined(typeof(IgnoreAntiforgeryTokenAttribute), true)
                        && !m.IsDefined(typeof(ValidateAntiForgeryTokenAttribute), true))
            .ToList();
        Assert.NotEmpty(silent);
        foreach (var method in silent)
            Assert.IsAssignableFrom<BadRequestResult>(await RunAsync(global, Pipeline(global, typeof(ClientsController), method), Request(services, "POST")));
    }

    // The services the filter needs, with the antiforgery options Program.cs sets (W10-12). The key ring lives in memory.
    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddControllersWithViews();
        services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);
        return services.BuildServiceProvider();
    }

    // The filter Program.cs adds for every action (o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute())), made as MVC makes it.
    private static IFilterMetadata GlobalFilter(IServiceProvider services)
    {
        var made = new AutoValidateAntiforgeryTokenAttribute().CreateInstance(services);
        Assert.IsAssignableFrom<IAsyncAuthorizationFilter>(made);
        return made;
    }

    // MVC's order for filters of the same Order: the global one, then the controller's, then the action's. The token
    // policy that counts is the last one (IgnoreAntiforgeryToken on the action or its controller wins over the global check).
    private static List<IFilterMetadata> Pipeline(IFilterMetadata global, Type controller, MethodInfo action)
    {
        var filters = new List<IFilterMetadata> { global };
        filters.AddRange(controller.GetCustomAttributes(true).OfType<IFilterMetadata>());
        filters.AddRange(action.GetCustomAttributes(true).OfType<IFilterMetadata>());
        return filters;
    }

    private static MethodInfo Unique(Type controller, string name) =>
        Assert.Single(controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), m => m.Name == name);

    // An unsafe verb named, or no verb named at all (then the action answers every verb).
    private static bool AnswersAPost(MethodInfo method)
    {
        if (method.IsSpecialName || method.IsDefined(typeof(NonActionAttribute), true)) return false;
        var verbs = method.GetCustomAttributes(true).OfType<IActionHttpMethodProvider>().SelectMany(a => a.HttpMethods).ToList();
        return verbs.Count == 0 || verbs.Any(m => !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m));
    }

    private static DefaultHttpContext Request(IServiceProvider services, string method)
    {
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = method;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("portal.example.test");
        return http;
    }

    private static async Task<IActionResult?> RunAsync(IFilterMetadata global, List<IFilterMetadata> filters, HttpContext http)
    {
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), filters);
        await ((IAsyncAuthorizationFilter)global).OnAuthorizationAsync(context);
        return context.Result;
    }
}
