using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using static Vela.Cli.CliExitCodes;
using static Vela.Cli.CommandLineOptions;
using static Vela.Cli.OutputWriter;

namespace Vela.Cli;

/// <summary>
/// <c>vela table show &lt;table&gt;</c> (vela#773): a read-only command that lists what already runs on a table in an
/// environment (the steps of every assembly and service endpoint, with their images) and the columns a write cannot
/// set, so a new step is planned knowing the logic already there.
/// </summary>
internal static class TableCommand
{
    private static readonly HashSet<string> ValueOptions = CliCommands.ValueOptions("table");

    private static readonly HashSet<string> FlagOptions = CliCommands.FlagOptions("table");

    /// <summary>Connects and reads; replaced in tests.</summary>
    internal static Func<SharedOptions, Func<IOrganizationService, TableDocument>, TableDocument> ReadWith { get; set; } = (options, read) =>
    {
        using ServiceClient client = ConsoleStatus.Run("Connecting to Dataverse...", () => DataverseRegistration.CreateDataverseClient(options));
        return read(client);
    };

    public static int Run(string[] args, JsonSerializerOptions jsonOptions)
    {
        if ((args.Length > 0 && args[0] is "help") || IsHelpRequested(args))
        {
            CliCommands.PrintCommandHelp("table");
            return ExitSuccess;
        }

        string? sub = args.Length > 0 && !args[0].StartsWith("-", StringComparison.Ordinal) ? args[0] : null;
        if (!string.Equals(sub, "show", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("Usage: vela table show <table> [connection options] [--json].", ExitInvalidArguments, includeUsage: false);
        }

        string[] rest = args.Skip(1).ToArray();
        if (!TryTokenize(rest, ValueOptions, FlagOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out rest, out int optExit))
        {
            return optExit;
        }

        string? table = TryReadFirstPositional(rest)?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(table))
        {
            return Fail("Specify the table's logical name: vela table show <table> (for example, vela table show account).", ExitInvalidArguments, includeUsage: false);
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

        TableDocument document;
        try
        {
            document = ReadWith(options, service => TableInventoryReader.Read(service, table!, environment, url));
        }
        catch (Exception ex) when (DataverseConnectionException.IsConnectionFailure(ex))
        {
            return FailWithException(ex, ExitConnectionFailure, verbose);
        }
        catch (Exception ex)
        {
            return Fail($"Could not read table '{table}': {ex.Message}", ExitError, includeUsage: false);
        }

        if (json || outPath is not null)
        {
            string output = JsonSerializer.Serialize(document, jsonOptions);
            // --out writes the document instead of stdout, as inspect does: nothing else on stdout.
            if (outPath is not null)
            {
                WriteOutput(outPath, output, "Table inventory");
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

    internal static void WriteHuman(TableDocument document, TextWriter writer)
    {
        writer.WriteLine($"Table {document.Table}{(document.Environment is { } env ? $" in {env}" : string.Empty)}");
        writer.WriteLine();
        writer.WriteLine($"Steps ({document.Steps.Length}; hidden platform steps not listed: {document.HiddenSteps} on the table, {document.HiddenAllTablesSteps} on all tables):");
        if (document.Steps.Length == 0)
        {
            writer.WriteLine("  (none)");
        }

        foreach (TableStep step in document.Steps)
        {
            List<string> notes = [];
            if (!step.Enabled)
            {
                notes.Add("disabled");
            }

            if (step.AllTables)
            {
                notes.Add("all tables");
            }

            if (step.Managed)
            {
                notes.Add("managed");
            }

            string where = step.FilteringAttributes.Length > 0 ? $" on {string.Join(", ", step.FilteringAttributes)}" : string.Empty;
            string tail = notes.Count > 0 ? $" ({string.Join(", ", notes)})" : string.Empty;
            writer.WriteLine($"  {step.Message} {step.StageName} {step.Mode} rank {step.Rank}{where}{tail}");
            writer.WriteLine($"    {step.Name}");
            string handler = step.Assembly is { } assembly ? $"{step.Handler} [{assembly}]" : $"{step.HandlerType} {step.Handler}".Trim();
            if (handler.Length > 0)
            {
                writer.WriteLine($"    handler: {handler}");
            }

            foreach (TableStepImage image in step.Images)
            {
                writer.WriteLine($"    image {image.Alias} ({image.Type}): {(image.Attributes.Length > 0 ? string.Join(", ", image.Attributes) : "all columns")}");
            }
        }

        writer.WriteLine();
        writer.WriteLine($"Workflows, business rules, classic actions, business process flows ({document.Workflows.Length}):");
        if (document.Workflows.Length == 0)
        {
            writer.WriteLine("  (none)");
        }

        foreach (TableWorkflow workflow in document.Workflows)
        {
            List<string> notes = [workflow.Kind];
            if (workflow.Mode is { } mode)
            {
                notes.Add(mode);
            }

            if (workflow.Scope is { } scope)
            {
                notes.Add($"scope {scope}");
            }

            notes.Add(workflow.State);
            if (!string.Equals(workflow.PrimaryTable, document.Table, StringComparison.OrdinalIgnoreCase))
            {
                notes.Add($"starts on {workflow.PrimaryTable}");
            }
            if (workflow.OnDemand)
            {
                notes.Add("on demand");
            }

            if (workflow.Managed)
            {
                notes.Add("managed");
            }

            writer.WriteLine($"  {workflow.Name} ({string.Join(", ", notes)})");
            foreach (TableTrigger trigger in workflow.Triggers)
            {
                string stage = trigger.Stage is { } s ? $" {s}" : string.Empty;
                string columns = trigger.Columns.Length > 0 ? $" ({string.Join(", ", trigger.Columns)})" : string.Empty;
                writer.WriteLine($"    on {trigger.Message}{stage}{columns}");
            }
        }

        writer.WriteLine();
        writer.WriteLine($"Cloud flows ({document.Flows.Length}):");
        if (document.Flows.Length == 0)
        {
            writer.WriteLine("  (none)");
        }

        foreach (TableFlow flow in document.Flows)
        {
            writer.WriteLine($"  {flow.Name} ({flow.State}{(flow.Managed ? ", managed" : string.Empty)})");
            if (flow.Trigger is { } trigger)
            {
                string what = trigger.Action is { } action ? $"{trigger.ChangeType}: {action}" : trigger.ChangeType;
                string columns = trigger.FilteringAttributes.Length > 0 ? $" ({string.Join(", ", trigger.FilteringAttributes)})" : string.Empty;
                string scope = trigger.Scope is { } s ? $", scope {s}" : string.Empty;
                writer.WriteLine($"    trigger: {what}{columns}{scope}");
            }

            if (flow.Actions.Length > 0)
            {
                writer.WriteLine($"    actions: {string.Join(", ", flow.Actions)}");
            }
        }

        writer.WriteLine();
        writer.WriteLine($"Custom APIs bound to the table ({document.CustomApis.Length}):");
        if (document.CustomApis.Length == 0)
        {
            writer.WriteLine("  (none)");
        }

        foreach (TableCustomApi api in document.CustomApis)
        {
            List<string> notes = [api.Kind, api.Binding == "entity" ? "bound to a row" : "bound to the table"];
            if (!api.Enabled)
            {
                notes.Add("disabled");
            }

            if (api.Private)
            {
                notes.Add("private");
            }

            if (api.Managed)
            {
                notes.Add("managed");
            }

            writer.WriteLine($"  {api.UniqueName} ({string.Join(", ", notes)})");
            if (api.Handler is { } handler)
            {
                writer.WriteLine($"    handler: {handler}{(api.Assembly is { } assembly ? $" [{assembly}]" : string.Empty)}");
            }
        }

        writer.WriteLine();
        writer.WriteLine($"Columns an update cannot set ({document.Columns.NotValidForUpdate.Length}): {(document.Columns.NotValidForUpdate.Length > 0 ? string.Join(", ", document.Columns.NotValidForUpdate) : "(none)")}");
        writer.WriteLine($"Computed columns ({document.Columns.Computed.Length}): {(document.Columns.Computed.Length > 0 ? string.Join(", ", document.Columns.Computed.Select(c => $"{c.Name} ({c.Kind})")) : "(none)")}");
    }
}
