using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 686: the SuperAdmin Audit Log never listed a row. Its search box is a parameter named "action", and MVC fills
// a parameter from the ROUTE before the query string: on /AdminUsers/AuditLog the route's "action" is the word
// "AuditLog", so the page searched the log for that word on every visit, whatever was typed, and said
// "0 matching" from the day it was written (2026-07-19). Seen on production on 2026-11-29, the first time the
// page was opened after 683's A01-07 changed how it reads the table; the tests of that change called the action
// as a method, where the route never takes part.
//
// These bind the parameters the way a request does (MVC's own ParameterBinder and value providers), and keep
// the route's names out of every other action of both apps.
public class RouteNameBinding686Tests
{
    [Fact]
    public async Task The_audit_logs_search_box_is_read_from_the_address_not_from_the_pages_own_name()
    {
        await using var app = BuildApp();
        var auditLog = Actions(app).Single(a => a.ControllerTypeInfo == typeof(AdminUsersController) && a.ActionName == nameof(AdminUsersController.AuditLog));

        // The menu link: nothing asked for, so nothing is filtered.
        var plain = await BindAsync(app, auditLog, "");
        Assert.Null(plain["action"]);
        Assert.Null(plain["adminUserId"]);

        // What the Filter button and the page links send.
        var asked = await BindAsync(app, auditLog, "?adminUserId=4&action=Login&from=2026-11-01&to=&page=2");
        Assert.Equal("Login", asked["action"]);
        Assert.Equal(4, asked["adminUserId"]);
        Assert.Equal(2, asked["page"]);
        Assert.Equal(new DateTime(2026, 11, 1), asked["from"]);
        Assert.Null(asked["to"]);

        // An empty box is no filter.
        Assert.Null((await BindAsync(app, auditLog, "?adminUserId=&action=&from=&to="))["action"]);
    }

    [Fact]
    public void No_screen_takes_a_value_named_like_the_route()
    {
        using var app = BuildApp();
        var actions = Actions(app);
        // Both apps were read, and the one known case is among them (so this is not a scan of nothing).
        Assert.Contains(actions, a => a.ControllerTypeInfo == typeof(AdminUsersController));
        Assert.Contains(actions, a => a.ControllerTypeInfo == typeof(ClientsController));
        Assert.True(actions.Count > 400, $"only {actions.Count} actions were found");

        var routeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "action", "controller", "area" };
        var named = new List<string>();
        var wrong = new List<string>();
        foreach (var action in actions)
        {
            var where = $"{action.ControllerTypeInfo.Name}.{action.ActionName}";
            // A posted form is read before the route, so a posted field of that name is the field.
            var methods = action.EndpointMetadata.OfType<IHttpMethodMetadata>().SelectMany(m => m.HttpMethods).ToList();
            var postedOnly = methods.Count > 0 && methods.All(m => !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m));
            foreach (var parameter in action.Parameters.OfType<ControllerParameterDescriptor>())
            {
                var source = parameter.BindingInfo?.BindingSource;
                if (routeNames.Contains(parameter.Name))
                {
                    named.Add($"{where}({parameter.Name})");
                    var said = source == BindingSource.Query || source == BindingSource.Form || source == BindingSource.Body || source == BindingSource.Header;
                    if (!said) wrong.Add($"{where}: the parameter '{parameter.Name}' is filled from the route (the action's own name); say [FromQuery] or [FromForm], or rename it");
                    continue;
                }

                // A model's own top-level field of that name, on a page that can be opened with GET.
                var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
                if (!type.IsClass || type == typeof(string) || type.Namespace?.StartsWith("IPRO", StringComparison.Ordinal) != true) continue;
                if (source != null && source != BindingSource.ModelBinding && source != BindingSource.Query) continue;
                foreach (var property in type.GetProperties().Where(p => p.CanWrite && p.SetMethod!.IsPublic && routeNames.Contains(p.Name)))
                {
                    named.Add($"{where}({type.Name}.{property.Name})");
                    if (!postedOnly) wrong.Add($"{where}: {type.Name}.{property.Name} is filled from the route on a GET; rename the field");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
        // The two that exist, both safe: the Audit Log's box says [FromQuery], the pop-up card's field is posted.
        Assert.Contains("AdminUsersController.AuditLog(action)", named);
        Assert.Contains("WebsitePagesController.SavePopup(WebsitePopupForm.Action)", named);
    }

    // The rows of this page were never drawn on production (it always said "0 matching"), so the first sight
    // of them is here: the real view, with rows, a searched word and twelve pages.
    [Fact]
    public async Task The_audit_log_page_draws_its_rows_on_the_admin_clock_and_escapes_the_search_in_its_links()
    {
        var rows = new List<IPRO.Entities.AdminAuditLogEntry>
        {
            new() { Id = 3, AdminUserId = 1, AdminUsername = "superadmin", Action = "PackageEdit", Details = "Package 'R&D #1' pricing updated", CreatedAt = new DateTime(2026, 11, 29, 14, 35, 5) },
            new() { Id = 2, AdminUserId = 1, AdminUsername = "superadmin", Action = "LoginSucceeded", Details = "Signed in from 198.51.100.7", CreatedAt = new DateTime(2026, 11, 29, 3, 10, 0) },
            new() { Id = 1, AdminUserId = 1, AdminUsername = "superadmin", Action = "LoginFailed", Details = "<b>wrong password</b>", CreatedAt = new DateTime(2026, 7, 4, 16, 0, 0) }
        };
        var html = await RenderAdminAsync("~/Views/AdminUsers/AuditLog.cshtml", (IEnumerable<IPRO.Entities.AdminAuditLogEntry>)rows, new Dictionary<string, object?>
        {
            ["AdminUsers"] = new List<IPRO.Entities.AdminUser> { new() { Id = 1, Username = "superadmin", FullName = "Owner" } },
            ["AdminUserId"] = (int?)1, ["Action"] = "R&D #1", ["From"] = "2026-11-01", ["To"] = null,
            ["Zone"] = "(GMT-05:00) Eastern Time (US & Canada)",
            ["Page"] = 5, ["TotalPages"] = 12, ["TotalCount"] = 575, ["UnfilteredCount"] = 600, ["IsFiltered"] = true
        });
        var outFolder = Environment.GetEnvironmentVariable("BUILDER_SCREENS_OUT");
        if (!string.IsNullOrWhiteSpace(outFolder))
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(outFolder, "audit-log-686.html"), BuilderImportScreens571Tests.Shell(html));

        Assert.Contains("<strong>575</strong> matching &middot; <strong>600</strong> total", html);
        // Times on the SuperAdmin clock, with its label: 14:35 UTC is 9:35 in the morning in Toronto, 03:10 UTC
        // is the evening before, and a summer row is on daylight time.
        Assert.Contains("Nov 29, 2026 9:35 AM ET", html);
        Assert.Contains("Nov 28, 2026 10:10 PM ET", html);
        Assert.Contains("Jul 4, 2026 12:00 PM ET", html);
        Assert.DoesNotContain("2:35 PM", html);
        // What a row says is text, never markup.
        Assert.Contains("&lt;b&gt;wrong password&lt;/b&gt;", html);
        Assert.Contains("Package &#x27;R&amp;D #1&#x27; pricing updated", html);
        // The filter keeps what was asked.
        Assert.Contains("value=\"R&amp;D #1\"", html);
        Assert.Contains("<option value=\"1\" selected=\"selected\">superadmin</option>", html);
        // A window of page links: first, the three either side of this one, last, and gaps said as such.
        string Link(int p) => $"href=\"/AdminUsers/AuditLog?adminUserId=1&amp;action=R%26D%20%231&amp;from=2026-11-01&amp;to=&amp;page={p}\"";
        foreach (var p in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 12 }) Assert.Contains(Link(p), html);
        foreach (var p in new[] { 9, 10, 11 }) Assert.DoesNotContain(Link(p), html);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(html, "&hellip;").Count);
        Assert.Contains("<li class=\"page-item active\">", html);
    }

    // The admin app's own compiled view (no layout), drawn by the real Razor engine with the values the action sets.
    internal static async Task<string> RenderAdminAsync<TModel>(string viewPath, TModel model, IDictionary<string, object?> data)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminUsersController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Production"
        });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(AdminUsersController).Assembly);
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "render"));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var engine = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Mvc.Razor.IRazorViewEngine>();
        var found = engine.GetView(executingFilePath: null, viewPath: viewPath, isMainPage: false);
        Assert.True(found.Success, $"{viewPath} was not found among the admin app's compiled views");
        var viewData = new Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary<TModel>(new EmptyModelMetadataProvider(), new ModelStateDictionary()) { Model = model };
        foreach (var pair in data) viewData[pair.Key] = pair.Value;
        var tempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(http, new NoTempData());
        await using var writer = new System.IO.StringWriter();
        await found.View!.RenderAsync(new Microsoft.AspNetCore.Mvc.Rendering.ViewContext(
            actionContext, found.View, viewData, tempData, writer, new Microsoft.AspNetCore.Mvc.ViewFeatures.HtmlHelperOptions()));
        return writer.ToString();
    }

    private sealed class NoTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static WebApplication BuildApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminUsersController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Production"
        });
        builder.Services.AddControllersWithViews()
            .AddApplicationPart(typeof(AdminUsersController).Assembly)
            .AddApplicationPart(typeof(ClientsController).Assembly);
        return builder.Build();
    }

    private static List<ControllerActionDescriptor> Actions(WebApplication app) =>
        app.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .Where(a => a.ControllerTypeInfo.Namespace?.StartsWith("IPRO.", StringComparison.Ordinal) == true)
            .ToList();

    // The action's parameters as a request to its conventional address would fill them: the route holds the
    // controller's and the action's names, and the value providers are the ones MVC is configured with.
    private static async Task<Dictionary<string, object?>> BindAsync(WebApplication app, ControllerActionDescriptor action, string query)
    {
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = "GET";
        http.Request.QueryString = new QueryString(query);
        var route = new RouteData();
        route.Values["controller"] = action.ControllerName;
        route.Values["action"] = action.ActionName;
        var context = new ControllerContext(new ActionContext(http, route, action));
        foreach (var factory in services.GetRequiredService<IOptions<MvcOptions>>().Value.ValueProviderFactories)
            context.ValueProviderFactories.Add(factory);
        var values = await CompositeValueProvider.CreateAsync(context);
        var binder = services.GetRequiredService<ParameterBinder>();
        var binders = services.GetRequiredService<IModelBinderFactory>();
        var metadataProvider = (ModelMetadataProvider)services.GetRequiredService<IModelMetadataProvider>();

        var bound = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters.OfType<ControllerParameterDescriptor>())
        {
            var metadata = metadataProvider.GetMetadataForParameter(parameter.ParameterInfo);
            var modelBinder = binders.CreateBinder(new ModelBinderFactoryContext
            {
                BindingInfo = parameter.BindingInfo, Metadata = metadata, CacheToken = parameter
            });
            var result = await binder.BindModelAsync(context, modelBinder, values, parameter, metadata, value: null);
            bound[parameter.Name] = result.IsModelSet ? result.Model : null;
        }
        return bound;
    }
}
