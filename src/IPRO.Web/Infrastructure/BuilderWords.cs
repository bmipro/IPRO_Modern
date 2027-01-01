namespace IPRO.Web.Infrastructure;

// 823 (decision 101, 2027-01-01): the word "Beta" beside the builder's name, in the adviser's portal. It is one
// setting, Builder:BetaLabel: left out or anything but "false", the portal says "the new builder (Beta)" and the card
// on My Website carries its Beta badge, as before; set to "false", both are gone, with no release. The builder has its
// own switch for its side (Hosting:BetaLabel), and the two are turned together. Who HAS the builder is another
// matter (BuilderBeta, Builder:ForEveryone); SuperAdmin's own screen keeps its wording.
public static class BuilderWords
{
    public const string Setting = "Builder:BetaLabel";

    public static bool IsOn(string? setting) => !string.Equals(setting?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
    public static string Name(bool beta) => beta ? "the new builder (Beta)" : "the new builder";

    // Read once at start-up (Program.cs); a change of the setting restarts the app.
    public static bool Beta { get; private set; } = true;
    public static void Configure(string? setting) => Beta = IsOn(setting);

    // As it is written inside a sentence: "a draft of your website in the new builder (Beta)".
    public static string TheBuilder => Name(Beta);
}
