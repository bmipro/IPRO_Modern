namespace IPRO.Entities;

// 780 (2026-12-19; the owner, decision 73: "The stock images should be available for all tasks that requires pictures",
// and "make it easy so we could upload a picture from superadmin and it will appear for all agents"). One library of
// stock pictures for every adviser. A row is either a picture that ships with the portal (an address starting with
// "/images/") or one a SuperAdmin uploaded (a storage address). BannerUrl is the same picture as a 3.6 : 1 strip, the
// shape a newsletter's banner is drawn for; for the banners that were always strips it is the picture itself.
public class StockPicture
{
    public const int NameMax = 120;
    public const int CategoryMax = 60;
    public const int SourceMax = 500;
    public const int UrlMax = 500;

    public int Id { get; set; }
    public string Url { get; set; } = string.Empty;
    public string BannerUrl { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;       // where it came from and under which licence (decision 61)
    public bool IsHidden { get; set; }                       // off the choosers; what already uses it keeps working
    public DateTime CreatedAt { get; set; }
    public string AddedBy { get; set; } = string.Empty;

    public bool ShipsWithThePortal => Url.StartsWith("/images/", StringComparison.Ordinal);
}

// The pictures the library starts with: the 56 banners the newsletter and the page editor always offered, and the
// pictures the Template Builder's library added in December 2026 (each with its source; the files are in
// IPRO.Web/wwwroot/images/stock, the strips in its banner folder). Start-up adds the ones the table lacks and never
// changes a row that is there, so a name or a group a SuperAdmin changed stays changed.
public static class StockPictureSeed
{
    public sealed record Entry(string File, string Name, string Category, string Source)
    {
        public string Url => $"/images/stock/{File}";
        public string BannerUrl => $"/images/stock/banner/{System.IO.Path.GetFileNameWithoutExtension(File)}.jpg";
    }

    public const string BannerSource = "iPro starter banner";

    public static IReadOnlyList<Entry> Added { get; } = new List<Entry>
    {
        new("desk-with-flowers-and-keyboards.jpg", "Desk with flowers and keyboards", "Business", "Unsplash free licence: https://unsplash.com/photos/a-vase-of-flowers-sits-on-a-desk-next-to-a-computer-7grabfIKK_g"),
        new("open-plan-office.jpg", "Open plan office", "Business", "Unsplash free licence: https://unsplash.com/photos/an-empty-office-with-computers-Ww5jTiOCcug"),
        new("glass-office-building.jpg", "Glass office building", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/modern-office-building-with-reflective-glass-windows-oBW3JZyaR00"),
        new("city-buildings-blue-sky.jpg", "City buildings blue sky", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/modern-city-buildings-under-a-clear-blue-sky-kPHwmBcBpdY"),
        new("hands-holding-a-house.jpg", "Hands holding a house", "Insurance", "Unsplash free licence: https://unsplash.com/photos/hands-holding-a-silhouette-of-a-house-eXOoLQP6isA"),
        new("house-and-key-icons.jpg", "House and key icons", "Mortgages", "Unsplash free licence: https://unsplash.com/photos/hand-reaching-for-house-and-key-icons-on-blue-background-OApVYe5_STw"),
        new("hands-on-calculator.jpg", "Hands on calculator", "Accounting", "Unsplash free licence: https://unsplash.com/photos/person-using-calculator-at-desk-with-coffee-mug-JhevWHCbVyw"),
        new("notebook-and-calculator.jpg", "Notebook and calculator", "Accounting", "Unsplash free licence: https://unsplash.com/photos/a-person-sitting-at-a-desk-with-a-calculator-and-a-notebook-LNnmSumlwO4"),
        new("charts-and-calculator.jpg", "Charts and calculator", "Accounting", "Unsplash free licence: https://unsplash.com/photos/desk-with-calculator-charts-and-pencil-dspKrJYp644"),
        new("old-library-shelves.jpg", "Old library shelves", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/photo-of-library-shelves-GWCvnsMtiBg"),
        new("white-library.jpg", "White library", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/white-library-QhE0IA1Zo7w"),
        new("library-reading-nook.jpg", "Library reading nook", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/library-interior-z_DkoUqgx6M"),
        new("kitchen-renovation.jpg", "Kitchen renovation", "Renovation", "Unsplash free licence: https://unsplash.com/photos/kitchen-renovation-with-white-cabinets-UqNEbyRQ660"),
        new("tool-board.jpg", "Tool board", "Renovation", "Unsplash free licence: https://unsplash.com/photos/a-bunch-of-tools-hanging-on-a-wall-E5rvwVB8Sto"),
        new("shop-renovation.jpg", "Shop renovation", "Renovation", "Unsplash free licence: https://unsplash.com/photos/person-working-in-shop-renovation-jKb0ilpMBlA"),
        new("house-key-and-calculator.jpg", "House key and calculator", "Mortgages", "Unsplash free licence: https://unsplash.com/photos/house-key-and-calculator-for-real-estate-RVk8EwpRwNs"),
        new("boardroom-with-windows.jpg", "Boardroom with windows", "Business", "Unsplash free licence: https://unsplash.com/photos/photo-of-dining-table-and-chairs-inside-room-eHD8Y1Znfpk"),
        new("laptop-at-a-desk.jpg", "Laptop at a desk", "Business", "Unsplash free licence: https://unsplash.com/photos/person-working-on-a-laptop-at-a-desk-pPpUCaudT5Q"),
        new("laptop-and-notebook.jpg", "Laptop and notebook", "Business", "Unsplash free licence: https://unsplash.com/photos/person-is-working-on-a-laptop-and-writing-in-a-notebook-45u1mboQtQE"),
        new("long-meeting-table.jpg", "Long meeting table", "Business", "Unsplash free licence: https://unsplash.com/photos/long-table-with-eiffel-chair-inside-room-ULh0i2txBCY"),
        new("conference-hall.jpg", "Conference hall", "Business", "Unsplash free licence: https://unsplash.com/photos/empty-conference-room-with-chairs-arranged-in-a-circle-Bx7nJG0x6xo"),
        new("white-office-building.jpg", "White office building", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/striking-modern-architecture-with-strong-lines-and-shadows-E04IKAUIKuM"),
        new("team-meeting-by-the-window.jpg", "Team meeting by the window", "Business", "Unsplash free licence: https://unsplash.com/photos/diverse-business-team-collaborating-in-a-modern-office-_4tpElFQemQ"),
        new("meeting-room-with-laptops.jpg", "Meeting room with laptops", "Business", "Unsplash free licence: https://unsplash.com/photos/people-sitting-near-table-with-laptop-computer-qCi_MzVODoU"),
        new("talk-to-a-room.jpg", "Talk to a room", "Business", "Unsplash free licence: https://unsplash.com/photos/man-presenting-in-office-workspace-wMRIcT86SWU"),
        new("presentation-in-a-meeting-room.jpg", "Presentation in a meeting room", "Business", "Unsplash free licence: https://unsplash.com/photos/business-people-in-a-modern-conference-room-during-a-presentation-l0E0Y1TdzxE"),
        new("small-planet-city.jpg", "Small planet city", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/fish-eye-photography-of-city-KRELIShKxTM"),
        new("earth-at-night-from-space.jpg", "Earth at night from space", "General", "Unsplash free licence: https://unsplash.com/photos/photo-of-outer-space-Q1p7bh3SHj8"),
        new("tree-lined-street.jpg", "Tree lined street", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/a-quiet-residential-street-lined-with-trees-KQv2ahklj7c"),
        new("people-crossing-a-striped-street.jpg", "People crossing a striped street", "Cities and places", "Unsplash free licence: https://unsplash.com/photos/aerial-view-photography-of-group-of-people-walking-on-gray-and-white-pedestrian-lane-n31JPLu8_Pw"),
        new("hands-reaching-toward-each-other.jpg", "Hands reaching toward each other", "General", "Unsplash free licence: https://unsplash.com/photos/two-persons-connecting-fingers-ukDEbYnyDsU"),
        new("black-cat-in-the-dark.jpg", "Black cat in the dark", "Nature and landscapes", "Unsplash free licence: https://unsplash.com/photos/black-cat-in-close-up-photography-sfp4jUfgLhg"),
        new("light-bulb-sticky-note.jpg", "Light bulb sticky note", "General", "Unsplash free licence: https://unsplash.com/photos/photo-of-bulb-artwork-82TpEld0_e4"),
        new("open-sign-on-a-door.jpg", "Open sign on a door", "Business", "Unsplash free licence: https://unsplash.com/photos/open-sign-hanging-on-a-glass-door-XhP6VnOr-zg"),
        new("team-at-computers.jpg", "Team at computers", "Business", "Unsplash free licence: https://unsplash.com/photos/a-group-of-people-sitting-at-a-table-with-computers--JUlfa5fAIg"),
        new("dreaming-is-a-form-of-planning.jpg", "Dreaming is a form of planning", "General", "Unsplash free licence: https://unsplash.com/photos/a-close-up-of-a-piece-of-paper-with-writing-on-it-A43t7VD3ZAA"),
        new("umbrella-silhouettes.jpg", "Umbrella silhouettes", "Family and lifestyle", "Unsplash free licence: https://unsplash.com/photos/girl-holding-umbrella-on-grass-field-Ju-ITc1Cc0w"),
        new("ask-for-help-tiles.jpg", "Ask for help tiles", "General", "Unsplash free licence: https://unsplash.com/photos/ask-for-help-wooden-letter-tiles-erLrY4aKztg"),
        new("hand-holding-a-light-bulb.jpg", "Hand holding a light bulb", "General", "Unsplash free licence: https://unsplash.com/photos/person-holding-light-bulb-fIq0tET6llw"),
        new("thoughtful-monkey.jpg", "Thoughtful monkey", "Nature and landscapes", "Unsplash free licence: https://unsplash.com/photos/gray-monkey-in-bokeh-photography-nLXOatvTaLo"),
        new("thinking-emoji-on-a-phone.jpg", "Thinking emoji on a phone", "General", "Unsplash free licence: https://unsplash.com/photos/black-flat-screen-tv-turned-on-displaying-yellow-emoji-wpOa2i3MUrY"),
        new("roadmap-on-a-whiteboard.jpg", "Roadmap on a whiteboard", "Business", "Unsplash free licence: https://unsplash.com/photos/person-writing-on-white-board-iW9oP7Ljkbg"),
        new("drawing-on-a-glass-wall.jpg", "Drawing on a glass wall", "Business", "Unsplash free licence: https://unsplash.com/photos/person-writing-on-glass-whiteboard-with-diagrams-5Q07sS54D0Q"),
        new("difficult-roads-sign.jpg", "Difficult roads sign", "General", "Unsplash free licence: https://unsplash.com/photos/difficult-roads-lead-to-beautiful-destinations-desk-decor-z1d-LP8sjuI"),
        new("birds-over-the-sea.jpg", "Birds over the sea", "Nature and landscapes", "Unsplash free licence: https://unsplash.com/photos/five-birds-flying-on-the-sea-OD9EOzfSOh0"),
        new("open-sea.jpg", "Open sea", "Nature and landscapes", "Unsplash free licence: https://unsplash.com/photos/a-large-body-of-water-with-a-cloud-in-the-sky-Z370FezrkxA"),
        new("open-24-hours-neon.jpg", "Open 24 hours neon", "Business", "Unsplash free licence: https://unsplash.com/photos/man-standing-beside-open-24-hours-signage-during-nighttime-kF-oviewaEU"),
        new("doorway-to-the-sky.jpg", "Doorway to the sky", "General", "Unsplash free licence: https://unsplash.com/photos/open-door-with-blue-sky-sEUAJeFn5mE"),
        new("orange-room-doorway.jpg", "Orange room doorway", "General", "Unsplash free licence: https://unsplash.com/photos/orange-room-with-open-door-DIewyzpUbRc")
    };

    public static IReadOnlyList<StockPicture> All { get; } =
        WebsiteStarterBannerCatalog.All
            .Select(b => new StockPicture { Url = b.Url, BannerUrl = b.Url, Name = b.Name, Category = b.Category, Source = BannerSource })
            .Concat(Added.Select(e => new StockPicture { Url = e.Url, BannerUrl = e.BannerUrl, Name = e.Name, Category = e.Category, Source = e.Source }))
            .ToList();
}
