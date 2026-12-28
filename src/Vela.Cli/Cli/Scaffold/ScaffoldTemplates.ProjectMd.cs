using System.Collections.Generic;
using System.Text;

namespace Vela.Cli;

/// <summary>The generated <c>PROJECT.md</c>: the project values the commands take as flags.</summary>
internal static partial class ScaffoldTemplates
{
    /// <summary>The version of the <c>PROJECT.md</c> front matter format. A reader that finds another version stops
    /// instead of misreading the file.</summary>
    public const int ProjectMdSchemaVersion = 1;

    /// <summary>
    /// <c>PROJECT.md</c>, for people and agents only: the CLI never reads it. Its YAML front matter records the
    /// publisher prefix (<c>--publisher-prefix</c>) and maps every generated plugin package id to the solution it
    /// deploys into (<c>--solution</c>); a value that was not given is left empty with a comment. <c>vela init</c>
    /// writes it once, tracked in the scaffold manifest like every generated file, and no command edits it.
    /// </summary>
    public static string ProjectMd(ScaffoldOptions options)
    {
        List<string> packageIds = [options.PluginsPackageId];
        if (options.IncludeIntegrations)
        {
            packageIds.Add(options.IntegrationsPackageId);
        }

        return ProjectMd(options.KnownPublisherPrefix, packageIds, options.SolutionUniqueName);
    }

    /// <summary>
    /// <c>PROJECT.md</c> from its values: the publisher prefix (null leaves it empty with a comment), the plugin
    /// package ids, and the solution every package deploys into (null or empty leaves each one empty with a comment).
    /// Shared by <c>vela init</c> and <c>vela add project-file</c>, so both write the same format.
    /// </summary>
    public static string ProjectMd(string? publisherPrefix, IEnumerable<string> packageIds, string? solutionUniqueName)
    {
        StringBuilder text = new();
        text.Append("---\n");
        text.Append($"schemaVersion: {ProjectMdSchemaVersion}\n");
        text.Append(string.IsNullOrEmpty(publisherPrefix)
            ? "publisherPrefix:  # the publisher prefix of your solution: vela solution show <solution> --json\n"
            : $"publisherPrefix: {publisherPrefix}\n");
        text.Append("packages:\n");
        foreach (string packageId in packageIds)
        {
            text.Append(string.IsNullOrEmpty(solutionUniqueName)
                ? $"  {packageId}:  # the unique name of the solution this package deploys into\n"
                : $"  {packageId}: {solutionUniqueName}\n");
        }

        text.Append("---\n");
        text.Append('\n');
        text.Append("# Project\n");
        text.Append('\n');
        text.Append("Values the Vela commands need. Pass them as flags: `--solution` on plan/apply, `--prefix` on\n");
        text.Append("add customapi. Check a solution's prefix with `vela solution show <solution> --json`. The\n");
        text.Append("environment URL is per user and never lives in the repo.\n");
        text.Append('\n');
        text.Append("Vela writes this file once, at `vela init`, and never edits it afterwards. Everything below the\n");
        text.Append("front matter belongs to the team.\n");
        return text.ToString();
    }
}
