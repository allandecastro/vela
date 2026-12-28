using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace Vela.Cli;

/// <summary>
/// Reads what already runs on a table in an environment, for <c>vela table show</c> (vela#773): the steps of every
/// assembly and service endpoint registered on the table's messages, with their images, and the columns a write
/// cannot set. Read-only.
/// </summary>
internal static class TableInventoryReader
{
    internal static TableDocument Read(IOrganizationService service, string table, string? environment)
    {
        // The metadata first: an unknown table fails here, before any step query.
        EntityMetadata metadata = ((RetrieveEntityResponse)service.Execute(new RetrieveEntityRequest
        {
            LogicalName = table,
            EntityFilters = EntityFilters.Attributes,
        })).EntityMetadata;

        List<(Entity Row, bool AllTables)> rows = service.RetrieveAll(StepQuery(table, filtered: true)).Select(r => (r, false)).ToList();

        // A step registered without a table (no message filter) runs for every table the message applies to: the
        // unfiltered steps of the messages this table has a filter for.
        string[] messages = MessagesOf(service, table);
        if (messages.Length > 0)
        {
            QueryExpression unfiltered = StepQuery(table, filtered: false);
            unfiltered.LinkEntities.Single(l => l.EntityAlias == "msg").LinkCriteria.AddCondition("name", ConditionOperator.In, messages.Cast<object>().ToArray());
            rows.AddRange(service.RetrieveAll(unfiltered).Select(r => (r, true)));
        }

        // Hidden steps are the platform's own (the Plugin Registration Tool hides them too): counted, not listed.
        List<(Entity Row, bool AllTables)> visible = rows.Where(r => r.Row.GetAttributeValue<BooleanManagedProperty>("ishidden")?.Value != true).ToList();
        Dictionary<Guid, List<TableStepImage>> images = ImagesOf(service, visible.Select(r => r.Row.Id).ToArray());

        TableStep[] steps = visible
            .Select(r => ToStep(r.Row, r.AllTables, images.TryGetValue(r.Row.Id, out List<TableStepImage>? list) ? list : []))
            .OrderBy(s => s.Message, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Stage)
            .ThenBy(s => s.Mode, StringComparer.Ordinal)
            .ThenBy(s => s.Rank)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToArray();

        return new TableDocument(table, environment, steps, rows.Count - visible.Count, Columns(metadata));
    }

    private static QueryExpression StepQuery(string table, bool filtered)
    {
        QueryExpression query = new("sdkmessageprocessingstep")
        {
            ColumnSet = new ColumnSet("sdkmessageprocessingstepid", "name", "stage", "mode", "rank", "statecode", "filteringattributes", "ishidden", "ismanaged", "eventhandler"),
        };

        LinkEntity message = query.AddLink("sdkmessage", "sdkmessageid", "sdkmessageid", JoinOperator.Inner);
        message.EntityAlias = "msg";
        message.Columns = new ColumnSet("name");

        if (filtered)
        {
            LinkEntity filter = query.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid", JoinOperator.Inner);
            filter.EntityAlias = "filter";
            filter.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, table);
        }
        else
        {
            query.Criteria.AddCondition("sdkmessagefilterid", ConditionOperator.Null);
        }

        // The plugin type behind a step, when its handler is one (a service endpoint has none).
        LinkEntity type = query.AddLink("plugintype", "plugintypeid", "plugintypeid", JoinOperator.LeftOuter);
        type.EntityAlias = "type";
        type.Columns = new ColumnSet("typename", "assemblyname");
        return query;
    }

    private static string[] MessagesOf(IOrganizationService service, string table)
    {
        QueryExpression query = new("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
        query.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, table);
        LinkEntity message = query.AddLink("sdkmessage", "sdkmessageid", "sdkmessageid", JoinOperator.Inner);
        message.EntityAlias = "msg";
        message.Columns = new ColumnSet("name");
        return service.RetrieveAll(query)
            .Select(r => JsonReaderAliased(r, "msg.name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
    }

    private static Dictionary<Guid, List<TableStepImage>> ImagesOf(IOrganizationService service, Guid[] stepIds)
    {
        Dictionary<Guid, List<TableStepImage>> images = [];
        if (stepIds.Length == 0)
        {
            return images;
        }

        QueryExpression query = new("sdkmessageprocessingstepimage")
        {
            ColumnSet = new ColumnSet("sdkmessageprocessingstepid", "name", "entityalias", "imagetype", "attributes"),
        };
        query.Criteria.AddCondition("sdkmessageprocessingstepid", ConditionOperator.In, stepIds.Cast<object>().ToArray());
        foreach (Entity row in service.RetrieveAll(query))
        {
            Guid stepId = row.GetAttributeValue<EntityReference>("sdkmessageprocessingstepid")?.Id ?? Guid.Empty;
            if (!images.TryGetValue(stepId, out List<TableStepImage>? list))
            {
                images[stepId] = list = [];
            }

            list.Add(new TableStepImage(
                row.GetAttributeValue<string>("entityalias") ?? row.GetAttributeValue<string>("name") ?? string.Empty,
                (row.GetAttributeValue<OptionSetValue>("imagetype")?.Value ?? -1) switch { 0 => "pre", 1 => "post", 2 => "both", var v => v.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                Split(row.GetAttributeValue<string>("attributes"))));
        }

        foreach (List<TableStepImage> list in images.Values)
        {
            list.Sort((a, b) => string.CompareOrdinal(a.Alias, b.Alias));
        }

        return images;
    }

    private static TableStep ToStep(Entity row, bool allTables, List<TableStepImage> images)
    {
        int stage = row.GetAttributeValue<OptionSetValue>("stage")?.Value ?? 0;
        EntityReference? handler = row.GetAttributeValue<EntityReference>("eventhandler");
        return new TableStep(
            Name: row.GetAttributeValue<string>("name") ?? string.Empty,
            Message: JsonReaderAliased(row, "msg.name") ?? string.Empty,
            Stage: stage,
            StageName: stage switch { 10 => "PreValidation", 20 => "PreOperation", 30 => "MainOperation", 40 => "PostOperation", _ => stage.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            Mode: row.GetAttributeValue<OptionSetValue>("mode")?.Value == 1 ? "async" : "sync",
            Rank: row.GetAttributeValue<int?>("rank") ?? 0,
            Enabled: (row.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0) == 0,
            AllTables: allTables,
            FilteringAttributes: Split(row.GetAttributeValue<string>("filteringattributes")),
            HandlerType: handler?.LogicalName ?? string.Empty,
            Handler: JsonReaderAliased(row, "type.typename") ?? handler?.Name,
            Assembly: JsonReaderAliased(row, "type.assemblyname"),
            Managed: row.GetAttributeValue<bool?>("ismanaged") ?? false,
            Images: images.ToArray());
    }

    private static TableColumns Columns(EntityMetadata metadata)
    {
        AttributeMetadata[] attributes = metadata.Attributes ?? [];

        // AttributeOf names a column that only mirrors another (a lookup's name, a choice's label): not listed.
        string[] notValidForUpdate = attributes
            .Where(a => a.IsValidForUpdate == false && string.IsNullOrEmpty(a.AttributeOf))
            .Select(a => a.LogicalName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        // AttributeMetadata.SourceType: 0 simple, 1 calculated, 2 rollup, 3 formula, 4 prompt (Learn,
        // AttributeMetadata.SourceType).
        TableComputedColumn[] computed = attributes
            .Where(a => a.SourceType is >= 1 and <= 4)
            .Select(a => new TableComputedColumn(a.LogicalName, a.SourceType switch { 1 => "calculated", 2 => "rollup", 3 => "formula", _ => "prompt" }))
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToArray();

        return new TableColumns(notValidForUpdate, computed);
    }

    private static string[] Split(string? csv) => string.IsNullOrWhiteSpace(csv)
        ? []
        : csv!.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).OrderBy(s => s, StringComparer.Ordinal).ToArray();

    private static string? JsonReaderAliased(Entity row, string alias) =>
        row.Contains(alias) && row[alias] is AliasedValue { Value: var value } ? value?.ToString() : null;
}
