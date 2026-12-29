using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Entities;
using Xunit;

namespace IPRO.IntegrationTests.Accessibility;

// TODO 811 (the review of the designs, 2026-12-29): three trade designs now send plumbers and builders to the side
// column, and a trade wants its phone number and a button in the header. Read from the style sheet, three header
// settings broke the column: a transparent header that also sticks left the column for the page's flow, a centred logo
// made the column a grid of three, and the phone, email and button were one row wider than the column. Measured here
// in headless Edge on the page the real view renders, at a computer's width.
public class Rail811Tests : IClassFixture<EdgeFixture>
{
    private readonly EdgeFixture _edge;
    public Rail811Tests(EdgeFixture edge) => _edge = edge;

    [Theory]
    [InlineData("standard", false, "left", false)]
    [InlineData("transparent", true, "left", true)]
    [InlineData("standard", false, "center", true)]
    [InlineData("transparent", true, "center", true)]
    public async Task In_the_side_column_the_header_stays_put_and_nothing_runs_past_its_edge(string style, bool sticky, string logo, bool email)
    {
        var site = PublicSitePages.Build(PublicSitePages.Classic, tweak: w =>
        {
            Assert.Contains("\"sidebar\"", w.Template.LayoutJson);
            var header = WebsiteHeaderSettings.FromJson(w.HeaderSettingsJson);
            header.Style = style;
            header.Sticky = sticky;
            header.LogoPosition = logo;
            header.ShowPhone = true;
            header.ShowEmail = email;
            header.ButtonText = "Book a free consultation today";
            header.ButtonUrl = "/contact";
            w.HeaderSettingsJson = header.ToJson();
        });
        await _edge.OpenAsync(await PublicSitePages.RenderAsync(site.Model("home")), $"rail-{style}-{logo}", 1280);

        var json = await _edge.Edge.EvaluateAsync<string>(@"(function(){
            var h = document.querySelector('.public-site-header'); var r = h.getBoundingClientRect();
            var inner = h.querySelector('.public-site-header__inner'); var cs = getComputedStyle(inner);
            var past = [];
            h.querySelectorAll('.public-site-brand, .public-site-nav a, .public-site-actions, .public-site-actions *').forEach(function(e){
                var b = e.getBoundingClientRect();
                if (b.width > 0 && (b.right > r.right + 0.5 || b.left < r.left - 0.5)) past.push((e.className || e.tagName) + ' ' + Math.round(b.left) + '-' + Math.round(b.right));
            });
            var actions = h.querySelector('.public-site-actions');
            return JSON.stringify({ position: getComputedStyle(h).position, left: Math.round(r.left), top: Math.round(r.top), width: Math.round(r.width),
                sideways: h.scrollWidth - h.clientWidth, display: cs.display, direction: cs.flexDirection, past: past,
                actions: actions ? actions.children.length : 0, bodyPad: getComputedStyle(document.body).paddingLeft });
        })()");
        using var seen = JsonDocument.Parse(json!);
        var root = seen.RootElement;
        var what = $"{style}, sticky {sticky}, logo {logo}, email {email}: {json}";
        Assert.True(root.GetProperty("position").GetString() == "fixed", "the header left the side column: " + what);
        Assert.True(root.GetProperty("left").GetInt32() == 0 && root.GetProperty("top").GetInt32() == 0, "the side column is not at the page's edge: " + what);
        Assert.True(root.GetProperty("width").GetInt32() == 240, "the side column is not 240 px wide: " + what);
        Assert.Equal("240px", root.GetProperty("bodyPad").GetString());
        Assert.True(root.GetProperty("display").GetString() == "flex" && root.GetProperty("direction").GetString() == "column", "the column is not one column: " + what);
        Assert.True(root.GetProperty("actions").GetInt32() >= 2, "the phone and the button were not drawn: " + what);
        Assert.True(root.GetProperty("sideways").GetInt32() <= 0, "the side column scrolls sideways: " + what);
        Assert.True(root.GetProperty("past").GetArrayLength() == 0, "something runs past the side column's edge: " + what);
    }
}
