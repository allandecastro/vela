using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using static Vela.Cli.CliExitCodes;
using static Vela.Cli.CommandLineOptions;
using static Vela.Cli.OutputWriter;

namespace Vela.Cli;

/// <summary>
/// <c>vela env show</c> (vela#781): a read-only command that reports the facts about an environment an agent or a
/// developer would otherwise guess (version, languages, base currency, installed solutions, model-driven apps).
/// </summary>
internal static class EnvCommand
{
    private static readonly HashSet<string> ValueOptions = CliCommands.ValueOptions("env");

    private static readonly HashSet<string> FlagOptions = CliCommands.FlagOptions("env");

    /// <summary>Connects and reads; replaced in tests.</summary>
    internal static Func<SharedOptions, Func<IOrganizationService, EnvDocument>, EnvDocument> ReadWith { get; set; } = (options, read) =>
    {
        using ServiceClient client = ConsoleStatus.Run("Connecting to Dataverse...", () => DataverseRegistration.CreateDataverseClient(options));
        return read(client);
    };

    public static int Run(string[] args, JsonSerializerOptions jsonOptions)
    {
        if ((args.Length > 0 && args[0] is "help") || IsHelpRequested(args))
        {
            CliCommands.PrintCommandHelp("env");
            return ExitSuccess;
        }

        string? sub = args.Length > 0 && !args[0].StartsWith("-", StringComparison.Ordinal) ? args[0] : null;
        if (!string.Equals(sub, "show", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("Usage: vela env show [connection options] [--json].", ExitInvalidArguments, includeUsage: false);
        }

        string[] rest = args.Skip(1).ToArray();
        if (!TryTokenize(rest, ValueOptions, FlagOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out rest, out int optExit))
        {
            return optExit;
        }

        if (TryReadFirstPositional(rest) is { } extra)
        {
            return Fail($"vela env show takes no argument: '{extra}'.", ExitInvalidArguments, includeUsage: false);
        }

        bool interactive = HasFlag(rest, "--interactive") || HasFlag(rest, "-i");
        bool json = HasFlag(rest, "--json");
        bool verbose = HasFlag(rest, "--verbose") || HasFlag(rest, "-v");
        string? outPath = TryReadOption(rest, "--out");
        if (!TryResolveConnection(rest, interactive, out string? connectionString, out string? oauthUrl, out DataverseTokenProvider? oauthToken, out string? url, out int exitCode))
        {
            return exitCode;
        }

        if (!TryReadTimeoutMinutes(rest, out int? timeoutMinutes, out int timeoutExit))
        {
            return timeoutExit;
        }

        string? environment = TryReadOption(rest, "--environment") ?? url;
        SharedOptions options = new(
            PackagePaths: [],
            PackageAssembly: null,
            ConnectionString: connectionString,
            OAuthUrl: oauthUrl,
            OAuthToken: oauthToken,
            SolutionUniqueName: null,
            Environment: environment,
            OutPath: outPath,
            AutoApprove: false,
            Interactive: interactive,
            Strict: false,
            Verbose: verbose,
            TimeoutMinutes: timeoutMinutes);

        EnvDocument document;
        try
        {
            document = ReadWith(options, service => EnvInventoryReader.Read(service, environment));
        }
        catch (Exception ex) when (DataverseConnectionException.IsConnectionFailure(ex))
        {
            return FailWithException(ex, ExitConnectionFailure, verbose);
        }
        catch (Exception ex)
        {
            return Fail($"Could not read the environment: {ex.Message}", ExitError, includeUsage: false);
        }

        if (json || outPath is not null)
        {
            string output = JsonSerializer.Serialize(document, jsonOptions);
            // --out writes the document instead of stdout, as inspect does: nothing else on stdout.
            if (outPath is not null)
            {
                WriteOutput(outPath, output, "Environment inventory");
            }
            else
            {
                Console.WriteLine(output);
            }

            return ExitSuccess;
        }

        WriteHuman(document, Console.Out);
        return ExitSuccess;
    }

    internal static void WriteHuman(EnvDocument document, TextWriter writer)
    {
        EnvOrganization org = document.Organization;
        writer.WriteLine($"Environment {org.Name}{(document.Environment is { } env ? $" ({env})" : string.Empty)}");
        writer.WriteLine($"  version: {org.Version}");
        writer.WriteLine($"  base language: {Describe(org.BaseLanguage)}");
        writer.WriteLine($"  languages: {string.Join(", ", org.Languages.Select(Describe))}");
        if (org.BaseCurrency is { } currency)
        {
            writer.WriteLine($"  base currency: {currency.IsoCode} ({currency.Name})");
        }

        writer.WriteLine();
        writer.WriteLine($"Installed packages ({document.Packages.Length}):");
        foreach (EnvPackage package in document.Packages)
        {
            writer.WriteLine($"  {package.Application} {package.Version} ({package.UniqueName})");
        }

        writer.WriteLine();
        EnvSolution[] unmanaged = document.Solutions.Where(s => !s.Managed).ToArray();
        EnvSolution[] managed = document.Solutions.Where(s => s.Managed).ToArray();
        writer.WriteLine($"Solutions ({document.Solutions.Length}: {unmanaged.Length} unmanaged, {managed.Length} managed):");
        foreach (EnvSolution solution in unmanaged.Concat(managed))
        {
            string publisher = solution.Publisher is { } p ? $", {p}{(solution.Prefix is { } prefix ? $" ({prefix})" : string.Empty)}" : string.Empty;
            string patch = solution.PatchOf is { } parent ? $", patch of {parent}" : string.Empty;
            writer.WriteLine($"  {solution.UniqueName} {solution.Version} ({(solution.Managed ? "managed" : "unmanaged")}{publisher}{patch}): {solution.Name}");
        }

        writer.WriteLine();
        writer.WriteLine($"Model-driven apps ({document.Apps.Length}):");
        if (document.Apps.Length == 0)
        {
            writer.WriteLine("  (none)");
        }

        foreach (EnvApp app in document.Apps)
        {
            List<string> notes = [app.Managed ? "managed" : "unmanaged"];
            if (!app.Enabled)
            {
                notes.Add("inactive");
            }

            writer.WriteLine($"  {app.UniqueName} ({string.Join(", ", notes)}): {app.Name}");
            writer.WriteLine($"    tables: {app.Tables switch { null => "(no site map found)", [] => "(none in its site map)", var tables => string.Join(", ", tables) }}");
        }
    }

    private static string Describe(EnvLanguage language) =>
        language.Code is { } code ? $"{code} ({language.Lcid})" : language.Lcid.ToString(CultureInfo.InvariantCulture);
}
