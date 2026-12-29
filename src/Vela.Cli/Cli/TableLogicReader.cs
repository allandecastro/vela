using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Vela.Cli;

/// <summary>
/// The logic that runs on a table outside plugin steps, for <c>vela table show</c> (vela#773): classic workflows,
/// business rules, classic actions and business process flows (the <c>workflow</c> rows whose primary table it is),
/// cloud flows that trigger on it or act on it (read from their definition: a cloud flow has no primary table), and
/// the Custom APIs bound to it. Read-only.
/// </summary>
internal static class TableLogicReader
{
    internal static TableWorkflow[] Workflows(IOrganizationService service, string table)
    {
        QueryExpression query = new("workflow")
        {
            ColumnSet = WorkflowColumns,
        };
        query.Criteria.AddCondition("type", ConditionOperator.Equal, 1); // the definition, not its activations
        query.Criteria.AddCondition("primaryentity", ConditionOperator.Equal, table);
        query.Criteria.AddCondition("category", ConditionOperator.In, 0, 2, 3, 4);
        List<Entity> rows = service.RetrieveAll(query);

        // A business process flow also runs on the tables of its other stages (Lead to Opportunity Sales Process has
        // three stages on opportunity, seen live): the ones with a stage on the table are added.
        QueryExpression staged = new("workflow") { ColumnSet = WorkflowColumns, Distinct = true };
        staged.Criteria.AddCondition("type", ConditionOperator.Equal, 1);
        staged.Criteria.AddCondition("category", ConditionOperator.Equal, 4);
        LinkEntity stage = staged.AddLink("processstage", "workflowid", "processid", JoinOperator.Inner);
        stage.LinkCriteria.AddCondition("primaryentitytypecode", ConditionOperator.Equal, table);
        HashSet<Guid> seen = rows.Select(r => r.Id).ToHashSet();
        rows.AddRange(service.RetrieveAll(staged).Where(r => seen.Add(r.Id)));

        return rows
            .Select(ToWorkflow)
            .OrderBy(w => w.Kind, StringComparer.Ordinal)
            .ThenBy(w => w.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static readonly ColumnSet WorkflowColumns = new("name", "category", "statecode", "ismanaged", "primaryentity", "mode", "scope", "ondemand", "triggeroncreate", "triggerondelete", "triggeronupdateattributelist", "createstage", "updatestage", "deletestage");

    private static TableWorkflow ToWorkflow(Entity row)
    {
        int category = row.GetAttributeValue<OptionSetValue>("category")?.Value ?? -1;
        bool classic = category == 0;
        bool realTime = classic && row.GetAttributeValue<OptionSetValue>("mode")?.Value == 1;

        // A real-time workflow runs in the pipeline, before or after the operation, like a sync step.
        string? Stage(string column) => realTime ? StageName(row.GetAttributeValue<OptionSetValue>(column)?.Value) : null;

        List<TableTrigger> triggers = [];
        if (classic)
        {
            if (row.GetAttributeValue<bool?>("triggeroncreate") == true)
            {
                triggers.Add(new TableTrigger("Create", Stage("createstage"), []));
            }

            string[] updateColumns = Split(row.GetAttributeValue<string>("triggeronupdateattributelist"));
            if (updateColumns.Length > 0)
            {
                triggers.Add(new TableTrigger("Update", Stage("updatestage"), updateColumns));
            }

            if (row.GetAttributeValue<bool?>("triggerondelete") == true)
            {
                triggers.Add(new TableTrigger("Delete", Stage("deletestage"), []));
            }
        }

        return new TableWorkflow(
            Name: row.GetAttributeValue<string>("name") ?? string.Empty,
            Kind: category switch { 0 => "workflow", 2 => "businessRule", 3 => "action", 4 => "businessProcessFlow", _ => category.ToString(CultureInfo.InvariantCulture) },
            PrimaryTable: row.GetAttributeValue<string>("primaryentity") ?? string.Empty,
            State: State(row.GetAttributeValue<OptionSetValue>("statecode")?.Value, "draft", "activated"),
            Managed: row.GetAttributeValue<bool?>("ismanaged") ?? false,
            Mode: classic ? (realTime ? "realtime" : "background") : null,
            Scope: classic ? ScopeName(row.GetAttributeValue<OptionSetValue>("scope")?.Value) : null,
            OnDemand: classic && row.GetAttributeValue<bool?>("ondemand") == true,
            Triggers: triggers.ToArray());
    }

    // workflow.statecode: 0 Draft, 1 Activated, 2 Suspended (a cloud flow's 0 and 1 read off and on).
    private static string State(int? state, string draft, string activated) => state switch
    {
        0 => draft,
        1 => activated,
        2 => "suspended",
        null => draft,
        _ => state.Value.ToString(CultureInfo.InvariantCulture),
    };

    // workflow.scope and callbackregistration.scope share these values.
    private static string? ScopeName(int? scope) => scope switch
    {
        null => null,
        1 => "User",
        2 => "BusinessUnit",
        3 => "ParentChildBusinessUnit",
        4 => "Organization",
        _ => scope.Value.ToString(CultureInfo.InvariantCulture),
    };

    private static string? StageName(int? stage) => stage switch
    {
        null => null,
        20 => "PreOperation",
        40 => "PostOperation",
        _ => stage.Value.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The cloud flows that trigger on the table (the Dataverse "When a row is added, modified or deleted" trigger) or
    /// act on it (a Dataverse connector action whose table is it). A cloud flow sets no primary table, so the
    /// definitions that name the table are read and parsed.
    /// </summary>
    internal static TableFlow[] Flows(IOrganizationService service, string table, string? entitySetName, string? organizationUrl = null)
    {
        QueryExpression query = new("workflow") { ColumnSet = new ColumnSet("name", "statecode", "ismanaged", "clientdata") };
        query.Criteria.AddCondition("type", ConditionOperator.Equal, 1);
        query.Criteria.AddCondition("category", ConditionOperator.Equal, 5);

        // A trigger names the table by its logical name, an action by its entity set name: a definition naming neither
        // is never read. The match is refined after parsing.
        FilterExpression names = new(LogicalOperator.Or);
        names.AddCondition("clientdata", ConditionOperator.Like, $"%\"{table}\"%");
        if (!string.IsNullOrEmpty(entitySetName))
        {
            names.AddCondition("clientdata", ConditionOperator.Like, $"%\"{entitySetName}\"%");
        }

        query.Criteria.AddFilter(names);

        List<TableFlow> flows = [];
        foreach (Entity row in service.RetrieveAll(query))
        {
            if (ParseFlow(row.GetAttributeValue<string>("clientdata"), table, entitySetName, organizationUrl) is not { } parsed)
            {
                continue;
            }

            flows.Add(new TableFlow(
                Name: row.GetAttributeValue<string>("name") ?? string.Empty,
                State: State(row.GetAttributeValue<OptionSetValue>("statecode")?.Value, "off", "on"),
                Managed: row.GetAttributeValue<bool?>("ismanaged") ?? false,
                Trigger: parsed.Trigger,
                Actions: parsed.Actions));
        }

        return flows.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
    }

    // The trigger on the table and the operations of the actions on it, or null when the definition has neither.
    internal static (TableFlowTrigger? Trigger, string[] Actions)? ParseFlow(string? clientData, string table, string? entitySetName, string? organizationUrl = null)
    {
        if (string.IsNullOrWhiteSpace(clientData))
        {
            return null;
        }

        JsonElement definition;
        try
        {
            using JsonDocument document = JsonDocument.Parse(clientData!);
            if (Child(document.RootElement, "properties") is not { } properties || Child(properties, "definition") is not { } found)
            {
                return null;
            }

            definition = found.Clone();
        }
        catch (JsonException)
        {
            return null; // not a definition this reader can tell anything about
        }

        TableFlowTrigger? trigger = null;
        if (Child(definition, "triggers") is { } triggers)
        {
            foreach (JsonProperty t in triggers.EnumerateObject())
            {
                if (Parameters(t.Value) is not { } p
                    || !p.TryGetProperty("subscriptionRequest/entityname", out JsonElement entity)
                    || entity.ValueKind != JsonValueKind.String
                    || !string.Equals(entity.GetString(), table, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // "When an action is performed" (business events) names the message the flow runs on, not a change type.
                if (p.TryGetProperty("subscriptionRequest/sdkmessagename", out JsonElement action) && action.ValueKind == JsonValueKind.String)
                {
                    trigger = new TableFlowTrigger("Action performed", null, [], action.GetString());
                    break;
                }

                trigger = new TableFlowTrigger(
                    ChangeType: Number(p, "subscriptionRequest/message") switch
                    {
                        // The choices of callbackregistration.message (the trigger's "Change type").
                        1 => "Added",
                        2 => "Deleted",
                        3 => "Modified",
                        4 => "Added or Modified",
                        5 => "Added or Deleted",
                        6 => "Modified or Deleted",
                        7 => "Added or Modified or Deleted",
                        var other => other?.ToString(CultureInfo.InvariantCulture) ?? Raw(p, "subscriptionRequest/message"),
                    },
                    Scope: ScopeName(Number(p, "subscriptionRequest/scope")), // the choices of callbackregistration.scope
                    FilteringAttributes: p.TryGetProperty("subscriptionRequest/filteringattributes", out JsonElement filter) && filter.ValueKind == JsonValueKind.String
                        ? Split(filter.GetString())
                        : [],
                    Action: null);
                break;
            }
        }

        SortedSet<string> actions = new(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(entitySetName) && Child(definition, "actions") is { } root)
        {
            CollectActions(root, entitySetName!, organizationUrl, actions);
        }

        return trigger is null && actions.Count == 0 ? null : (trigger, actions.ToArray());
    }

    // Every Dataverse connector action on the table, at any depth (scopes, conditions, switches, loops).
    private static void CollectActions(JsonElement actions, string entitySetName, string? organizationUrl, SortedSet<string> found)
    {
        if (actions.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty action in actions.EnumerateObject())
        {
            JsonElement a = action.Value;
            if (a.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (Child(a, "inputs") is { } inputs
                && Child(inputs, "host") is { } host
                && IsDataverse(host)
                && Parameters(a) is { } p
                && p.TryGetProperty("entityName", out JsonElement entity) && entity.ValueKind == JsonValueKind.String
                && string.Equals(entity.GetString(), entitySetName, StringComparison.OrdinalIgnoreCase)
                && SameOrganization(p, organizationUrl)
                && host.TryGetProperty("operationId", out JsonElement operation) && operation.ValueKind == JsonValueKind.String)
            {
                // A bound or unbound action is named after what it calls: PerformBoundAction(zava_Recalculate).
                found.Add(p.TryGetProperty("actionName", out JsonElement called) && called.ValueKind == JsonValueKind.String
                    ? $"{operation.GetString()}({called.GetString()})"
                    : operation.GetString()!);
            }

            if (a.TryGetProperty("actions", out JsonElement nested))
            {
                CollectActions(nested, entitySetName, organizationUrl, found);
            }

            if (a.TryGetProperty("else", out JsonElement otherwise) && otherwise.ValueKind == JsonValueKind.Object && otherwise.TryGetProperty("actions", out JsonElement elseActions))
            {
                CollectActions(elseActions, entitySetName, organizationUrl, found);
            }

            if (a.TryGetProperty("default", out JsonElement fallback) && fallback.ValueKind == JsonValueKind.Object && fallback.TryGetProperty("actions", out JsonElement defaultActions))
            {
                CollectActions(defaultActions, entitySetName, organizationUrl, found);
            }

            if (a.TryGetProperty("cases", out JsonElement cases) && cases.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty c in cases.EnumerateObject())
                {
                    if (c.Value.ValueKind == JsonValueKind.Object && c.Value.TryGetProperty("actions", out JsonElement caseActions))
                    {
                        CollectActions(caseActions, entitySetName, organizationUrl, found);
                    }
                }
            }
        }
    }

    private static bool IsDataverse(JsonElement host) =>
        (host.TryGetProperty("connectionName", out JsonElement name) && name.ValueKind == JsonValueKind.String && name.GetString()!.StartsWith("shared_commondataservice", StringComparison.OrdinalIgnoreCase))
        || (host.TryGetProperty("apiId", out JsonElement api) && api.ValueKind == JsonValueKind.String && api.GetString()!.EndsWith("/shared_commondataserviceforapps", StringComparison.OrdinalIgnoreCase));

    // The *WithOrganization actions name an environment: one other than this one acts on another table.
    private static bool SameOrganization(JsonElement parameters, string? organizationUrl)
    {
        if (!parameters.TryGetProperty("organization", out JsonElement organization) || organization.ValueKind != JsonValueKind.String)
        {
            return true;
        }

        string value = organization.GetString()!;
        return string.Equals(value, "current", StringComparison.OrdinalIgnoreCase)
            || (Uri.TryCreate(value, UriKind.Absolute, out Uri? target) && Uri.TryCreate(organizationUrl, UriKind.Absolute, out Uri? connected)
                && string.Equals(target.Host, connected.Host, StringComparison.OrdinalIgnoreCase));
    }

    // A property that holds an object, or null (any other shape: a definition this reader cannot tell anything about).
    private static JsonElement? Child(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out JsonElement child) && child.ValueKind == JsonValueKind.Object
            ? child
            : null;

    private static JsonElement? Parameters(JsonElement node) =>
        Child(node, "inputs") is { } inputs ? Child(inputs, "parameters") : null;

    private static string Raw(JsonElement parameters, string name) =>
        parameters.TryGetProperty(name, out JsonElement value) ? value.ToString() : string.Empty;

    private static int? Number(JsonElement parameters, string name) =>
        !parameters.TryGetProperty(name, out JsonElement value) ? null
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) ? n
        : value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double d) && d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d
        : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) ? s
        : null;

    /// <summary>The Custom APIs bound to the table (binding Entity or EntityCollection), with their plugin.</summary>
    internal static TableCustomApi[] CustomApis(IOrganizationService service, string table)
    {
        QueryExpression query = new("customapi") { ColumnSet = new ColumnSet("uniquename", "isfunction", "bindingtype", "isprivate", "ismanaged", "statecode") };
        query.Criteria.AddCondition("boundentitylogicalname", ConditionOperator.Equal, table);
        query.Criteria.AddCondition("bindingtype", ConditionOperator.In, 1, 2);
        LinkEntity type = query.AddLink("plugintype", "plugintypeid", "plugintypeid", JoinOperator.LeftOuter);
        type.EntityAlias = "type";
        type.Columns = new ColumnSet("typename", "assemblyname");

        return service.RetrieveAll(query)
            .Select(row => new TableCustomApi(
                UniqueName: row.GetAttributeValue<string>("uniquename") ?? string.Empty,
                Kind: row.GetAttributeValue<bool?>("isfunction") == true ? "function" : "action",
                Binding: row.GetAttributeValue<OptionSetValue>("bindingtype")?.Value == 2 ? "entityCollection" : "entity",
                Handler: Aliased(row, "type.typename"),
                Assembly: Aliased(row, "type.assemblyname"),
                Private: row.GetAttributeValue<bool?>("isprivate") ?? false,
                Managed: row.GetAttributeValue<bool?>("ismanaged") ?? false,
                Enabled: (row.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0) == 0))
            .OrderBy(c => c.UniqueName, StringComparer.Ordinal)
            .ToArray();
    }

    private static string? Aliased(Entity row, string alias) =>
        row.Contains(alias) && row[alias] is AliasedValue { Value: var value } ? value?.ToString() : null;

    private static string[] Split(string? csv) => string.IsNullOrWhiteSpace(csv)
        ? []
        : csv!.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).OrderBy(s => s, StringComparer.Ordinal).ToArray();
}
