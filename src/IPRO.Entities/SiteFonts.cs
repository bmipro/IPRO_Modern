using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace IPRO.Entities;

// 808 (decision 83, the owner 2026-12-27: "Can we introduce more common fonts?"): the fonts a website may use. The
// first four are fonts a visitor's own device has. The nine after them are well-known open-licence families (SIL Open
// Font Licence 1.1) that iPro serves ITSELF from wwwroot/fonts/site: a site asks no other company for its font (the
// pages' policy allows fonts from iPro alone, font-src 'self'), and only the one font a site uses is ever fetched.
// The files were made from the publishers' own sources (github.com/google/fonts, ofl/<family>) by
// iPro_tools/scripts/fonts808.py: Latin letters with French and other European accents; each family's licence text
// sits beside its file. A stored font is the whole list (the family first, then what a device falls back on).
public static class SiteFonts
{
    public sealed record Font(string Name, string List, string Family = "", string[]? Files = null, string Weights = "");

    public const string Folder = "/fonts/site/";

    public static readonly IReadOnlyList<Font> All = new Font[]
    {
        new("Clean Sans", "Arial, Helvetica, sans-serif"),
        new("Editorial Serif", "Georgia, 'Times New Roman', serif"),
        new("Modern UI", "'Segoe UI', Arial, Helvetica, sans-serif"),
        new("Times New Roman", "'Times New Roman', Times, serif"),
        new("Open Sans", "'Open Sans', Arial, Helvetica, sans-serif", "Open Sans", new[] { "open-sans.woff2" }, "400 800"),
        new("Lato", "Lato, Arial, Helvetica, sans-serif", "Lato", new[] { "lato-400.woff2", "lato-700.woff2" }),
        new("Roboto", "Roboto, Arial, Helvetica, sans-serif", "Roboto", new[] { "roboto.woff2" }, "400 800"),
        new("Montserrat", "Montserrat, Arial, Helvetica, sans-serif", "Montserrat", new[] { "montserrat.woff2" }, "400 800"),
        new("Poppins", "Poppins, Arial, Helvetica, sans-serif", "Poppins", new[] { "poppins-400.woff2", "poppins-700.woff2" }),
        new("Source Sans", "'Source Sans 3', Arial, Helvetica, sans-serif", "Source Sans 3", new[] { "source-sans-3.woff2" }, "400 800"),
        new("Nunito", "Nunito, Arial, Helvetica, sans-serif", "Nunito", new[] { "nunito.woff2" }, "400 800"),
        new("Merriweather", "Merriweather, Georgia, 'Times New Roman', serif", "Merriweather", new[] { "merriweather.woff2" }, "400 800"),
        new("Playfair Display", "'Playfair Display', Georgia, 'Times New Roman', serif", "Playfair Display", new[] { "playfair-display.woff2" }, "400 800"),
    };

    // The font iPro serves that a list starts with, or null: a device's own font needs no file.
    public static Font? Served(string? fontList)
    {
        var first = (fontList ?? string.Empty).Split(',')[0].Trim().Trim('\'', '"').Trim();
        if (first.Length == 0) return null;
        return All.FirstOrDefault(f => f.Files != null && string.Equals(f.Family, first, StringComparison.OrdinalIgnoreCase));
    }

    // The @font-face rules for the font a list starts with, as a whole <style> element; "" when the device has the font.
    // Made of this file's own words only, so it is written into a page as it is. `swap`: the words show at once in the
    // device's font and change when the file has come.
    public static string FaceStyle(string? fontList)
    {
        var font = Served(fontList);
        if (font?.Files == null) return string.Empty;
        var css = new StringBuilder("<style>");
        foreach (var file in font.Files)
        {
            var weight = font.Weights.Length > 0 ? font.Weights
                : file.Contains("-700", StringComparison.Ordinal) ? "600 900" : "100 500";
            css.Append("@font-face{font-family:'").Append(font.Family).Append("';src:url('").Append(Folder).Append(file)
               .Append("') format('woff2');font-weight:").Append(weight).Append(";font-style:normal;font-display:swap}");
        }
        return css.Append("</style>").ToString();
    }
}
