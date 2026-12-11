using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;
using Xunit.Abstractions;

namespace IPRO.IntegrationTests;

// 683/747 (audit 2026-11-26, X06-07): about a quarter of the suite proves a string is present, not that it works. A view
// can keep its pinned AntiForgeryToken() while its form posts to an action that was renamed, and a workflow step can keep
// its pinned text while it no longer refuses anything. This file adds two executable checks for those two areas:
//   1. every posting <form> in both apps' views is resolved to a real controller action, by reflection over the built
//      assemblies, and that action must accept POST;
//   2. the two release guard steps of both production workflows are cut out of the YAML and run with bash, with fake
//      gh, curl and git first on PATH, so each refusal is seen to refuse (and the right commit is seen to pass).
public class Batch33DTests
{
    private readonly ITestOutputHelper _output;

    public Batch33DTests(ITestOutputHelper output) => _output = output;

    // =================================================================================================================
    // Check 1: forms post where they say
    // =================================================================================================================

    // Forms the check finds broken today and that the lead engineer has decided to leave for now, as
    // "relative path with forward slashes|action text". Empty on 2026-12-11: every resolvable form resolved.
    private static readonly HashSet<string> KnownBrokenForms = new(StringComparer.OrdinalIgnoreCase);

    // An opening <form ...> tag; a quoted value may hold '>' (a Razor expression), so quotes are consumed whole.
    private static readonly Regex FormTag = new(@"<form\b(?:[^>""']|""[^""]*""|'[^']*')*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex TagAttribute = new(@"([\w\-:@.]+)\s*=\s*(""[^""]*""|'[^']*'|[^\s>""']+)", RegexOptions.Singleline);
    // @Url.Action("Action") or @Url.Action("Action", "Controller") with plain string arguments.
    private static readonly Regex UrlAction = new(@"^@Url\.Action\(\s*""(\w+)""\s*(?:,\s*""(\w+)""\s*)?\)$");

    private sealed record ActionEndpoint(string? Template, string[]? Verbs);

    private sealed record ActionInfo(string Controller, string Area, string Name, List<ActionEndpoint> Endpoints);

    [Fact]
    public void Every_posting_form_in_both_apps_reaches_a_controller_action_that_accepts_post()
    {
        var root = RepoRoot();
        var apps = new[]
        {
            // Web maps "portal/{controller}/{action}/{id?}" and "{controller}/{action}/{id?}" (Program.cs); Admin maps
            // "{controller}/{action}/{id?}" only. A conventional address may carry either prefix.
            (Name: "IPRO.Web", Assembly: typeof(IPRO.Web.Controllers.AccountController).Assembly, Prefixes: new[] { "", "portal" },
                ViewRoots: new[] { Path.Combine("src", "IPRO.Web", "Views"), Path.Combine("src", "IPRO.Web", "Areas") }),
            (Name: "IPRO.Admin", Assembly: typeof(IPRO.Admin.Controllers.ErrorController).Assembly, Prefixes: new[] { "" },
                ViewRoots: new[] { Path.Combine("src", "IPRO.Admin", "Views") }),
        };

        int found = 0, checkedCount = 0, skippedRazor = 0, defaulted = 0, knownBroken = 0;
        var broken = new List<string>();
        var skippedList = new List<string>();

        foreach (var app in apps)
        {
            var actions = ActionsOf(app.Assembly);
            Assert.True(actions.Count > 50, $"{app.Name}: only {actions.Count} controller actions were found by reflection");

            foreach (var viewRoot in app.ViewRoots)
            {
                var folder = Path.Combine(root, viewRoot);
                if (!Directory.Exists(folder)) continue;   // IPRO.Web has no Areas today
                foreach (var file in Directory.EnumerateFiles(folder, "*.cshtml", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var text = File.ReadAllText(file);
                    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                    var viewFolder = Path.GetFileName(Path.GetDirectoryName(file)) ?? "";

                    foreach (Match tag in FormTag.Matches(text))
                    {
                        var attributes = AttributesOf(tag.Value);
                        if (!attributes.TryGetValue("method", out var method) || !method.Trim().Equals("post", StringComparison.OrdinalIgnoreCase)) continue;

                        found++;
                        var line = 1 + text.Take(tag.Index).Count(c => c == '\n');
                        var where = $"{relative}:{line}";

                        string? controller = null, action = null, area = null, url = null;
                        if (attributes.TryGetValue("asp-action", out var aspAction))
                        {
                            action = aspAction;
                            // asp-controller defaults to the ambient controller; the view's folder names it.
                            controller = attributes.TryGetValue("asp-controller", out var aspController) ? aspController : viewFolder;
                            area = attributes.TryGetValue("asp-area", out var aspArea) ? aspArea : "";
                        }
                        else if (attributes.TryGetValue("action", out var literal))
                        {
                            var urlAction = UrlAction.Match(literal.Trim());
                            if (urlAction.Success)
                            {
                                action = urlAction.Groups[1].Value;
                                controller = urlAction.Groups[2].Success ? urlAction.Groups[2].Value : viewFolder;
                                area = "";
                            }
                            else url = literal.Trim();
                        }
                        else
                        {
                            // No action at all: the form posts back to the address that showed it (the current action).
                            defaulted++;
                            skippedList.Add($"{where} (no action: posts back to the current address)");
                            continue;
                        }

                        bool ok;
                        string detail;
                        if (url != null)
                        {
                            if (url.StartsWith("@", StringComparison.Ordinal) || url.Length == 0
                                || url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || url.StartsWith("//", StringComparison.Ordinal))
                            {
                                skippedRazor++;
                                skippedList.Add($"{where} (action=\"{url}\" cannot be read without running the view)");
                                continue;
                            }
                            var hits = Resolve(actions, url, app.Prefixes);
                            ok = hits.Any(h => AcceptsPost(h.Endpoint.Verbs));
                            detail = $"action=\"{url}\" matches " + (hits.Count == 0 ? "no action"
                                : string.Join(", ", hits.Select(h => $"{h.Action.Controller}.{h.Action.Name} [{VerbText(h.Endpoint.Verbs)}]")));
                            action = url;
                        }
                        else
                        {
                            var ctl = controller ?? "";
                            var a0 = action ?? "";
                            var ar = area ?? "";
                            if (a0.Contains('@') || ctl.Contains('@') || ar.Contains('@') || ctl.Equals("Shared", StringComparison.OrdinalIgnoreCase))
                            {
                                skippedRazor++;
                                skippedList.Add($"{where} (asp-controller \"{ctl}\" asp-action \"{a0}\" cannot be read without running the view)");
                                continue;
                            }
                            var candidates = actions.Where(a => a.Controller.Equals(ctl, StringComparison.OrdinalIgnoreCase)
                                && a.Name.Equals(a0, StringComparison.OrdinalIgnoreCase)
                                && a.Area.Equals(ar, StringComparison.OrdinalIgnoreCase)).ToList();
                            ok = candidates.Any(a => a.Endpoints.Any(e => AcceptsPost(e.Verbs)));
                            detail = $"{ctl}.{a0} " + (candidates.Count == 0 ? "does not exist"
                                : "accepts only " + string.Join(", ", candidates.SelectMany(a => a.Endpoints).Select(e => VerbText(e.Verbs)).Distinct()));
                        }

                        checkedCount++;
                        if (ok) continue;
                        if (KnownBrokenForms.Contains($"{relative}|{action}")) { knownBroken++; continue; }
                        broken.Add($"{where}: {detail}");
                    }
                }
            }
        }

        _output.WriteLine($"posting forms found {found}, checked {checkedCount}, skipped (Razor) {skippedRazor}, posting back to themselves {defaulted}, known broken {knownBroken}");
        foreach (var s in skippedList) _output.WriteLine("  skipped: " + s);

        // Measured by reading the views on 2026-12-11: 327 posting forms, 318 resolvable, 3 whose whole action is a Razor
        // variable (@formAction twice, @Model.Action), 6 with no action. A floor far below the count, and small ceilings
        // on the unreadable ones, so a parser that stops seeing forms fails here instead of passing on nothing.
        Assert.True(found >= 300, $"only {found} posting forms were found: the form reader is broken");
        Assert.True(checkedCount >= 290, $"only {checkedCount} posting forms could be resolved: the form reader is broken");
        Assert.True(skippedRazor <= 8, $"{skippedRazor} posting forms could not be resolved (ceiling 8): {string.Join("; ", skippedList)}");
        Assert.True(defaulted <= 12, $"{defaulted} posting forms have no action (ceiling 12): {string.Join("; ", skippedList)}");
        Assert.True(broken.Count == 0, "these forms post to an action that does not exist or does not accept POST:\n" + string.Join("\n", broken));
    }

    [Fact]
    public void The_form_resolver_tells_a_post_action_from_a_get_only_one_and_a_missing_one()
    {
        // The resolver itself, on actions the apps are known to have, so a resolver that answers yes to everything fails.
        var web = ActionsOf(typeof(IPRO.Web.Controllers.AccountController).Assembly);
        var prefixes = new[] { "", "portal" };

        // ConfirmEmailChange: GET shows the page; the POST is ConfirmEmailChangePost under [ActionName].
        Assert.Contains(web, a => a.Controller == "Account" && a.Name == "ConfirmEmailChange" && a.Endpoints.Any(e => e.Verbs != null && e.Verbs.Contains("POST")));
        Assert.Contains(web, a => a.Controller == "Account" && a.Name == "ConfirmEmailChange" && a.Endpoints.Any(e => e.Verbs != null && !e.Verbs.Contains("POST")));
        Assert.DoesNotContain(web, a => a.Name == "ConfirmEmailChangePost");

        // An attribute route with a Razor segment: [Route("Poll/[action]")] + [HttpPost("{code}")] on Open.
        Assert.Contains(Resolve(web, "/Poll/Open/@Model.Code", prefixes), h => h.Action.Name == "Open" && AcceptsPost(h.Endpoint.Verbs));
        // A conventional portal address with an id.
        Assert.Contains(Resolve(web, "/portal/Clients/Restore/@item.Id", prefixes), h => h.Action.Controller == "Clients" && AcceptsPost(h.Endpoint.Verbs));
        // Nothing for an action that does not exist.
        Assert.Empty(Resolve(web, "/portal/Clients/NoSuchActionB33D", prefixes));
        // A GET-only attribute route resolves, but not to anything that accepts POST.
        var robots = Resolve(web, "/robots.txt", prefixes);
        Assert.NotEmpty(robots);
        Assert.DoesNotContain(robots, h => AcceptsPost(h.Endpoint.Verbs));
    }

    // Every action of every controller in the assembly, the way MVC finds them: public instance methods of a public
    // non-abstract ControllerBase type, minus [NonAction] and what Controller/ControllerBase/object declare.
    private static List<ActionInfo> ActionsOf(Assembly assembly)
    {
        var list = new List<ActionInfo>();
        foreach (var type in assembly.GetTypes())
        {
            if (!type.IsClass || type.IsAbstract || !type.IsPublic || type.ContainsGenericParameters) continue;
            if (!typeof(ControllerBase).IsAssignableFrom(type)) continue;
            if (type.IsDefined(typeof(NonControllerAttribute), true)) continue;

            var controller = type.Name.EndsWith("Controller", StringComparison.Ordinal) ? type.Name[..^"Controller".Length] : type.Name;
            var area = type.GetCustomAttribute<AreaAttribute>(true)?.RouteValue ?? "";
            var classTemplates = type.GetCustomAttributes(true).OfType<IRouteTemplateProvider>()
                .Where(r => r.Template != null).Select(r => r.Template!).ToList();

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.IsSpecialName || method.IsGenericMethodDefinition) continue;
                var declaredBy = method.GetBaseDefinition().DeclaringType;
                if (declaredBy == typeof(object) || declaredBy == typeof(Controller) || declaredBy == typeof(ControllerBase)) continue;
                if (method.IsDefined(typeof(NonActionAttribute), true)) continue;

                var attributes = method.GetCustomAttributes(true);
                var name = attributes.OfType<ActionNameAttribute>().FirstOrDefault()?.Name
                    ?? (method.Name.EndsWith("Async", StringComparison.Ordinal) && method.Name.Length > 5 ? method.Name[..^5] : method.Name);

                var verbProviders = attributes.OfType<IActionHttpMethodProvider>().ToList();
                var allVerbs = verbProviders.Count == 0 ? null : verbProviders.SelectMany(p => p.HttpMethods).Select(v => v.ToUpperInvariant()).Distinct().ToArray();
                var looseVerbs = verbProviders.Where(p => p is not IRouteTemplateProvider t || t.Template == null)
                    .SelectMany(p => p.HttpMethods).Select(v => v.ToUpperInvariant()).Distinct().ToArray();
                var actionTemplates = attributes.OfType<IRouteTemplateProvider>().Where(r => r.Template != null).ToList();

                var endpoints = new List<ActionEndpoint>();
                if (actionTemplates.Count > 0)
                {
                    foreach (var route in actionTemplates)
                    {
                        // [HttpPost("x")] carries its own verb; [Route("x")] takes the method's other verb attributes, or any.
                        var verbs = route is IActionHttpMethodProvider own
                            ? own.HttpMethods.Select(v => v.ToUpperInvariant()).ToArray()
                            : (looseVerbs.Length > 0 ? looseVerbs : null);
                        foreach (var full in Combine(classTemplates, route.Template!))
                            endpoints.Add(new ActionEndpoint(Tokens(full, controller, name, area), verbs));
                    }
                }
                else if (classTemplates.Count > 0)
                {
                    foreach (var c in classTemplates) endpoints.Add(new ActionEndpoint(Tokens(c, controller, name, area), allVerbs));
                }
                else
                {
                    endpoints.Add(new ActionEndpoint(null, allVerbs));   // conventional routes only
                }

                list.Add(new ActionInfo(controller, area, name, endpoints));
            }
        }
        return list;
    }

    private static IEnumerable<string> Combine(List<string> classTemplates, string actionTemplate)
    {
        if (actionTemplate.StartsWith("/", StringComparison.Ordinal) || actionTemplate.StartsWith("~/", StringComparison.Ordinal))
        {
            yield return actionTemplate.TrimStart('~');
            yield break;
        }
        if (classTemplates.Count == 0)
        {
            yield return actionTemplate;
            yield break;
        }
        foreach (var c in classTemplates)
            yield return actionTemplate.Length == 0 ? c : c.TrimEnd('/') + "/" + actionTemplate;
    }

    private static string Tokens(string template, string controller, string action, string area) =>
        template.Replace("[controller]", controller, StringComparison.OrdinalIgnoreCase)
            .Replace("[action]", action, StringComparison.OrdinalIgnoreCase)
            .Replace("[area]", area, StringComparison.OrdinalIgnoreCase);

    // Every action a literal form address can reach. A path segment holding Razor (@item.Id) matches only a route
    // parameter or the conventional {id}; a query string or fragment is ignored.
    private static List<(ActionInfo Action, ActionEndpoint Endpoint)> Resolve(List<ActionInfo> actions, string url, string[] prefixes)
    {
        var path = url;
        var cut = path.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) path = path[..cut];
        if (path.StartsWith("~", StringComparison.Ordinal)) path = path[1..];
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        var hits = new List<(ActionInfo, ActionEndpoint)>();
        foreach (var action in actions)
        {
            foreach (var endpoint in action.Endpoints)
            {
                if (endpoint.Template != null)
                {
                    if (TemplateMatches(endpoint.Template, segments)) hits.Add((action, endpoint));
                    continue;
                }
                if (action.Area.Length > 0) continue;   // no area route is mapped in either app
                foreach (var prefix in prefixes)
                {
                    string[] rest;
                    if (prefix.Length == 0) rest = segments;
                    else if (segments.Length > 0 && segments[0].Equals(prefix, StringComparison.OrdinalIgnoreCase)) rest = segments[1..];
                    else continue;
                    if (rest.Length < 1 || rest.Length > 3) continue;   // {controller}/{action=Index}/{id?}
                    if (rest[0].Contains('@') || (rest.Length > 1 && rest[1].Contains('@'))) continue;
                    var actionName = rest.Length > 1 ? rest[1] : "Index";
                    if (action.Controller.Equals(rest[0], StringComparison.OrdinalIgnoreCase) && action.Name.Equals(actionName, StringComparison.OrdinalIgnoreCase))
                    {
                        hits.Add((action, endpoint));
                        break;
                    }
                }
            }
        }
        return hits;
    }

    private static bool TemplateMatches(string template, string[] segments)
    {
        var parts = template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.StartsWith("{", StringComparison.Ordinal) && part.EndsWith("}", StringComparison.Ordinal))
            {
                var inner = part[1..^1];
                if (inner.StartsWith("*", StringComparison.Ordinal)) return true;   // catch-all takes the rest
                if (i >= segments.Length && !inner.EndsWith("?", StringComparison.Ordinal) && !inner.Contains('=')) return false;
                continue;
            }
            if (i >= segments.Length) return false;
            if (part.Contains('{')) continue;   // a mixed segment such as {token}.gif: any value
            if (segments[i].Contains('@') || !segments[i].Equals(part, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return segments.Length <= parts.Length;
    }

    private static bool AcceptsPost(string[]? verbs) => verbs == null || verbs.Any(v => v.Equals("POST", StringComparison.OrdinalIgnoreCase));

    private static string VerbText(string[]? verbs) => verbs == null ? "any verb" : string.Join("/", verbs);

    private static Dictionary<string, string> AttributesOf(string tag)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TagAttribute.Matches(tag))
        {
            var value = m.Groups[2].Value;
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0]) value = value[1..^1];
            map.TryAdd(m.Groups[1].Value, value);
        }
        return map;
    }

    // =================================================================================================================
    // Check 2: the release guard steps refuse what they say they refuse
    // =================================================================================================================

    private const string OnMainStep = "The commit is on main and is what staging serves";
    private const string TestsPassedStep = "The commit passed the tests on GitHub";
    private const string GoodSha = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherSha = "fedcba9876543210fedcba9876543210fedcba98";

    // What one run of the two guard steps saw and did.
    private sealed record GuardRun(int OnMainExit, int? TestsExit, string Output, string StubLog);

    public static IEnumerable<object[]> ProductionWorkflows() => new[]
    {
        new object[] { "main_ipro-prod-web.yml", "ipro-staging-web-" },
        new object[] { "main_ipro-prod-admin.yml", "ipro-staging-admin-" },
    };

    [Theory]
    [MemberData(nameof(ProductionWorkflows))]
    public void The_guard_steps_are_present_and_unconditional(string workflow, string stagingHost)
    {
        var yml = ReadWorkflow(workflow);
        foreach (var step in new[] { OnMainStep, TestsPassedStep })
        {
            var (keys, script) = StepOf(yml, step, workflow);
            Assert.DoesNotContain(keys, k => k.StartsWith("if:", StringComparison.Ordinal));
            Assert.DoesNotContain(keys, k => k.StartsWith("continue-on-error:", StringComparison.Ordinal));
            Assert.False(string.IsNullOrWhiteSpace(script), $"{workflow}: the step '{step}' has no run script");
        }
        Assert.Contains(stagingHost, StepOf(yml, OnMainStep, workflow).Script, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ProductionWorkflows))]
    public void A_full_sha_on_main_that_staging_serves_and_that_passed_tests_is_released(string workflow, string stagingHost)
    {
        var run = RunGuards(workflow, sha: GoodSha, serving: GoodSha, passedRuns: "1", onMain: true);
        if (run == null) return;

        Assert.True(run.OnMainExit == 0, $"{workflow}: the on-main step refused a good commit:\n{run.Output}");
        Assert.True(run.TestsExit == 0, $"{workflow}: the tests step refused a good commit:\n{run.Output}");
        // The fakes answered, so nothing reached the network, and each was asked the right question.
        Assert.Contains($"git merge-base --is-ancestor {GoodSha} origin/main", run.StubLog, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"^curl .*https://" + Regex.Escape(stagingHost) + @"[^ ]*/health/version", RegexOptions.Multiline), run.StubLog);
        Assert.Contains($"gh api repos/example-owner/example-repo/actions/workflows/tests.yml/runs?head_sha={GoodSha}&status=success --jq .total_count", run.StubLog, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ProductionWorkflows))]
    public void A_short_sha_is_refused_before_anything_is_asked(string workflow, string stagingHost)
    {
        _ = stagingHost;
        var run = RunGuards(workflow, sha: GoodSha[..7], serving: GoodSha[..7], passedRuns: "1", onMain: true);
        if (run == null) return;

        Assert.True(run.OnMainExit != 0, $"{workflow}: a 7-character SHA was accepted:\n{run.Output}");
        Assert.Contains("full 40-character SHA", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("curl ", run.StubLog, StringComparison.Ordinal);
        Assert.DoesNotContain("git ", run.StubLog, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ProductionWorkflows))]
    public void A_value_that_is_not_lower_case_hex_is_refused(string workflow, string stagingHost)
    {
        _ = stagingHost;
        foreach (var value in new[] { new string('z', 40), GoodSha.ToUpperInvariant(), GoodSha[..39] + ";", "main" })
        {
            var run = RunGuards(workflow, sha: value, serving: value, passedRuns: "1", onMain: true);
            if (run == null) return;
            Assert.True(run.OnMainExit != 0, $"{workflow}: '{value}' was accepted as a commit:\n{run.Output}");
            Assert.DoesNotContain("curl ", run.StubLog, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(ProductionWorkflows))]
    public void A_commit_staging_is_not_serving_is_refused(string workflow, string stagingHost)
    {
        _ = stagingHost;
        var other = RunGuards(workflow, sha: GoodSha, serving: OtherSha, passedRuns: "1", onMain: true);
        if (other == null) return;
        Assert.True(other.OnMainExit != 0, $"{workflow}: released while staging serves another commit:\n{other.Output}");
        Assert.Contains("staging serves", other.Output, StringComparison.Ordinal);
        Assert.Contains("curl ", other.StubLog, StringComparison.Ordinal);

        // Staging not answering at all (the fake curl fails as curl -f does) is a refusal too.
        var silent = RunGuards(workflow, sha: GoodSha, serving: "", passedRuns: "1", onMain: true);
        Assert.NotNull(silent);
        Assert.True(silent!.OnMainExit != 0, $"{workflow}: released while staging did not answer:\n{silent.Output}");
    }

    [Theory]
    [MemberData(nameof(ProductionWorkflows))]
    public void A_commit_that_is_not_on_main_is_refused(string workflow, string stagingHost)
    {
        _ = stagingHost;
        var run = RunGuards(workflow, sha: GoodSha, serving: GoodSha, passedRuns: "1", onMain: false);
        if (run == null) return;
        Assert.True(run.OnMainExit != 0, $"{workflow}: released a commit that is not on main:\n{run.Output}");
        Assert.Contains("is not on main", run.Output, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ProductionWorkflows))]
    public void A_commit_whose_tests_run_did_not_succeed_is_refused(string workflow, string stagingHost)
    {
        _ = stagingHost;
        foreach (var answer in new[] { "0", "" })   // no successful run; gh failing (the step's "|| echo 0")
        {
            var run = RunGuards(workflow, sha: GoodSha, serving: GoodSha, passedRuns: answer, onMain: true);
            if (run == null) return;
            Assert.True(run.OnMainExit == 0, $"{workflow}: the on-main step refused a good commit:\n{run.Output}");
            Assert.True(run.TestsExit != 0, $"{workflow}: released a commit with no passed Tests run (gh answered '{answer}'):\n{run.Output}");
            Assert.Contains("no passed run of the Tests workflow", run.Output, StringComparison.Ordinal);
            Assert.Contains("gh api ", run.StubLog, StringComparison.Ordinal);
        }
    }

    // Runs the two guard steps of the workflow in order, as GitHub does (bash --noprofile --norc -eo pipefail), in a new
    // folder whose stubs/ is first on PATH. Returns null (after saying so) only when there is no bash on this machine.
    private GuardRun? RunGuards(string workflow, string sha, string serving, string passedRuns, bool onMain)
    {
        var bash = FindBash();
        if (bash == null)
        {
            _output.WriteLine("SKIPPED: no bash was found (Git for Windows' bin\\bash.exe, or /bin/bash); the release guards were not run.");
            return null;
        }

        var yml = ReadWorkflow(workflow);
        var onMainScript = StepOf(yml, OnMainStep, workflow).Script;
        var testsScript = StepOf(yml, TestsPassedStep, workflow).Script;

        var work = Path.Combine(Path.GetTempPath(), "ipro-b33d-" + Guid.NewGuid().ToString("N"));
        var stubs = Path.Combine(work, "stubs");
        Directory.CreateDirectory(stubs);
        try
        {
            WriteScript(Path.Combine(stubs, "curl"),
                "#!/bin/sh\n" +
                "echo \"curl $*\" >> \"$STUB_LOG\"\n" +
                "if [ -z \"${STUB_SERVING:-}\" ]; then exit 22; fi\n" +
                "printf '%s' \"$STUB_SERVING\"\n");
            WriteScript(Path.Combine(stubs, "gh"),
                "#!/bin/sh\n" +
                "echo \"gh $*\" >> \"$STUB_LOG\"\n" +
                "if [ -z \"${STUB_GH_TOTAL:-}\" ]; then exit 1; fi\n" +
                "printf '%s\\n' \"$STUB_GH_TOTAL\"\n");
            // git too: the steps ask git whether the commit is on main and whether it has tests.yml, and the test must
            // not depend on this checkout's history.
            WriteScript(Path.Combine(stubs, "git"),
                "#!/bin/sh\n" +
                "echo \"git $*\" >> \"$STUB_LOG\"\n" +
                "case \"$1\" in\n" +
                "  merge-base) exit \"${STUB_NOT_ON_MAIN:-0}\" ;;\n" +
                "  cat-file) exit 0 ;;\n" +
                "esac\n" +
                "exit 99\n");

            var output = new StringBuilder();
            var onMainExit = RunStep(bash, work, "on-main.sh", onMainScript, sha, serving, passedRuns, onMain, output);
            int? testsExit = null;
            if (onMainExit == 0) testsExit = RunStep(bash, work, "tests.sh", testsScript, sha, serving, passedRuns, onMain, output);

            var logPath = Path.Combine(work, "stub.log");
            var log = File.Exists(logPath) ? File.ReadAllText(logPath).Replace("\r", "") : "";
            _output.WriteLine($"{workflow} sha='{sha}' serving='{serving}' passed='{passedRuns}' onMain={onMain}: on-main exit {onMainExit}, tests exit {(testsExit?.ToString() ?? "not run")}");
            _output.WriteLine(output.ToString());
            _output.WriteLine("stub log:\n" + log);
            return new GuardRun(onMainExit, testsExit, output.ToString(), log);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static int RunStep(string bash, string work, string fileName, string script, string sha, string serving, string passedRuns, bool onMain, StringBuilder output)
    {
        // $PWD is bash's own spelling of the folder, so no Windows-to-bash path conversion is needed.
        var text = "export PATH=\"$PWD/stubs:$PATH\"\n" +
                   "export STUB_LOG=\"$PWD/stub.log\"\n" +
                   script.Replace("\r", "") + "\n";
        WriteScript(Path.Combine(work, fileName), text);

        var start = new ProcessStartInfo(bash)
        {
            WorkingDirectory = work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "--noprofile", "--norc", "-eo", "pipefail", fileName }) start.ArgumentList.Add(arg);
        start.Environment["RELEASE_SHA"] = sha;
        start.Environment["STUB_SERVING"] = serving;
        start.Environment["STUB_GH_TOTAL"] = passedRuns;
        start.Environment["STUB_NOT_ON_MAIN"] = onMain ? "0" : "1";
        start.Environment["GH_TOKEN"] = "not-a-token";

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            Assert.Fail($"{fileName} did not finish within a minute");
        }
        process.WaitForExit();
        output.Append($"--- {fileName} (exit {process.ExitCode})\n").Append(stdout.Result).Append(stderr.Result);
        return process.ExitCode;
    }

    // The step's other keys (if:, env:, ...) and its run: | block, dedented, with \n line ends. The ${{ }} expressions
    // GitHub fills in are replaced here; any other expression fails the test, so a new one is not run unfilled.
    private static (List<string> Keys, string Script) StepOf(string yml, string stepName, string workflow)
    {
        var lines = yml.Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimStart().Equals("- name: " + stepName, StringComparison.Ordinal));
        Assert.True(start >= 0, $"{workflow}: no step named '{stepName}'");
        var stepIndent = lines[start].Length - lines[start].TrimStart().Length;   // column of the '-'

        var keys = new List<string>();
        string? script = null;
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
            var indent = line.Length - line.TrimStart().Length;
            if (indent <= stepIndent) break;   // the next step, or the end of the steps
            var key = line.Trim();
            if (indent != stepIndent + 2) continue;   // nested under env: or with:
            keys.Add(key);
            if (key == "run: |")
            {
                var block = new List<string>();
                int? blockIndent = null;
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var b = lines[j];
                    if (b.Trim().Length == 0) { block.Add(""); continue; }
                    var bIndent = b.Length - b.TrimStart().Length;
                    if (bIndent <= indent) break;
                    blockIndent ??= bIndent;
                    block.Add(b.Length >= blockIndent.Value ? b[blockIndent.Value..] : b.TrimStart());
                    i = j;
                }
                script = string.Join("\n", block).TrimEnd('\n');
            }
        }
        Assert.True(script != null, $"{workflow}: the step '{stepName}' has no 'run: |' block");
        script = script!.Replace("${{ github.repository }}", "example-owner/example-repo", StringComparison.Ordinal);
        Assert.False(script.Contains("${{", StringComparison.Ordinal), $"{workflow}: the step '{stepName}' uses a GitHub expression this test does not fill in");
        return (keys, script);
    }

    private static string ReadWorkflow(string name) =>
        File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", name)).Replace("\r\n", "\n").Replace("\r", "");

    private static void WriteScript(string path, string text)
    {
        File.WriteAllText(path, text.Replace("\r", ""), new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // On Windows, Git's bash treats a file that starts with #! as executable.
    }

    // Git for Windows' bash (never C:\Windows\System32\bash.exe, which is WSL and a different file system), or /bin/bash.
    private static string? FindBash()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var programFiles in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            {
                if (string.IsNullOrEmpty(programFiles)) continue;
                candidates.Add(Path.Combine(programFiles, "Git", "bin", "bash.exe"));
                candidates.Add(Path.Combine(programFiles, "Git", "usr", "bin", "bash.exe"));
            }
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrEmpty(local)) candidates.Add(Path.Combine(local, "Programs", "Git", "bin", "bash.exe"));
        }
        else
        {
            candidates.Add("/bin/bash");
            candidates.Add("/usr/bin/bash");
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
