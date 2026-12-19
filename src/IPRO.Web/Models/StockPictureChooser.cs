using IPRO.Entities;

namespace IPRO.Web.Models;

// 780: what a screen tells the shared stock-picture grid (Views/Shared/_StockPictureChooser.cshtml).
public sealed class StockPictureChooser
{
    public string Id { get; init; } = "stockChooser";
    public IReadOnlyList<StockPicture> Pictures { get; init; } = Array.Empty<StockPicture>();
    // True where the picture is a banner: the address handed over is the 3.6 : 1 strip, not the whole picture.
    public bool Strips { get; init; }
    public string? SelectedUrl { get; init; }
    public string UseText { get; init; } = "Use this picture";
    // The grid's own look, for a screen that does not already carry it.
    public bool Styles { get; init; }
    public bool Disabled { get; init; }
    // Where a click puts the picture: its address, its number in the library, and a small preview (an element holding
    // an <img>, optionally a [data-stock-name] and a [data-stock-clear]).
    public string? UrlInputId { get; init; }
    public string? IdInputId { get; init; }
    public string? PreviewId { get; init; }
}
