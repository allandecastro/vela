namespace Vela
{
    /// <summary>
    /// The help link of each Vela diagnostic: its section on the analyzers reference page. The anchor is the rule id
    /// in lowercase, which docfx derives from the section's <c>## VELAxxx</c> heading, so a new rule gets its link
    /// from its id alone.
    /// </summary>
    internal static class HelpLinks
    {
        internal const string AnalyzersPage = "https://allandecastro.github.io/vela/reference/analyzers.html";

        /// <summary>The documentation URL of the rule <paramref name="diagnosticId"/>, e.g. <c>...analyzers.html#vela013</c>.</summary>
        internal static string For(string diagnosticId) => AnalyzersPage + "#" + diagnosticId.ToLowerInvariant();
    }
}
