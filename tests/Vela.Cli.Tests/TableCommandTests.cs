using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Vela.Cli.Tests.TestSupport;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

// vela table show (vela#773): what already runs on a table, read from the live registrations of any assembly.
public class TableInventoryReaderTests
{
    private static readonly Guid VisibleStep = Guid.NewGuid();
    private static readonly Guid HiddenStep = Guid.NewGuid();
    private static readonly Guid AllTablesStep = Guid.NewGuid();
    private static readonly Guid WebhookStep = Guid.NewGuid();

    internal static FakeOrgService Org(params AttributeMetadata[] attributes)
    {
        FakeOrgService service = new()
        {
            OnExecute = request => request is RetrieveEntityRequest { LogicalName: "account" }
                ? new RetrieveEntityResponse { Results = { ["EntityMetadata"] = Metadata("account", attributes) } }
                : request is RetrieveEntityRequest
                    ? throw new InvalidOperationException("Could not find an entity with the specified name.")
                    : null,
        };
        service.OnRetrieveMultiple = q => q.EntityName switch
        {
            "sdkmessagefilter" => FakeOrgService.Collection(Aliased(new Entity("sdkmessagefilter", Guid.NewGuid()), "msg.name", "Update"), Aliased(new Entity("sdkmessagefilter", Guid.NewGuid()), "msg.name", "Create")),
            "sdkmessageprocessingstep" when q.Criteria.Conditions.Any(c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null) =>
                FakeOrgService.Collection(
                    Step(AllTablesStep, "Create", 10, 0, 2, "Any table validation", hidden: false, managed: true, type: ("Contoso.Validate", "Contoso.Plugins")),
                    Step(Guid.NewGuid(), "Associate", 40, 1, 1, "Sync any association", hidden: false, managed: true, type: ("Contoso.Sync", "Contoso.Plugins")),
                    Step(Guid.NewGuid(), "Create", 30, 0, 0, "Platform any table", hidden: true, managed: true, type: null),
                    Step(Guid.NewGuid(), "Update", 30, 0, 0, "Platform any table update", hidden: true, managed: true, type: null)),
            "sdkmessageprocessingstep" => FakeOrgService.Collection(
                Step(VisibleStep, "Update", 20, 0, 10, "Stamp region", hidden: false, managed: false, type: ("Zava.RegionStamp", "Zava.Plugins"), filtering: "address1_country,address1_city", enabled: true),
                Step(HiddenStep, "Update", 30, 0, 0, "Platform core", hidden: true, managed: true, type: null),
                // Like the platform: a service endpoint step also carries the relay plugin type (seen live).
                Step(WebhookStep, "Create", 40, 1, 1, "Notify ERP", hidden: false, managed: false, type: ("Microsoft.Crm.ServiceBus.ServiceBusPlugin", "Microsoft.Crm.ServiceBus"), handler: new EntityReference("serviceendpoint", Guid.NewGuid()) { Name = "ERP hook" }, enabled: false)),
            "sdkmessageprocessingstepimage" => FakeOrgService.Collection(
                new Entity("sdkmessageprocessingstepimage", Guid.NewGuid())
                {
                    ["sdkmessageprocessingstepid"] = new EntityReference("sdkmessageprocessingstep", VisibleStep),
                    ["entityalias"] = "PreImage",
                    ["imagetype"] = new OptionSetValue(0),
                    ["attributes"] = "name,address1_country",
                }),
            // vela#773 second half: one of each, so the command's output covers every section.
            "workflow" when q.Criteria.Conditions.Any(c => c.AttributeName == "category" && c.Operator == ConditionOperator.In) => FakeOrgService.Collection(
                new Entity("workflow", Guid.NewGuid()) { ["name"] = "Stamp", ["primaryentity"] = "account", ["category"] = new OptionSetValue(0), ["statecode"] = new OptionSetValue(1), ["mode"] = new OptionSetValue(1), ["scope"] = new OptionSetValue(4), ["triggeroncreate"] = true, ["createstage"] = new OptionSetValue(20), ["triggeronupdateattributelist"] = "name", ["updatestage"] = new OptionSetValue(40), ["ismanaged"] = false }),
            "workflow" when q.LinkEntities.Any(l => l.LinkToEntityName == "processstage") => FakeOrgService.Collection(
                new Entity("workflow", Guid.NewGuid()) { ["name"] = "Lead to Account", ["primaryentity"] = "lead", ["category"] = new OptionSetValue(4), ["statecode"] = new OptionSetValue(1), ["ismanaged"] = true }),
            "workflow" => FakeOrgService.Collection(
                new Entity("workflow", Guid.NewGuid())
                {
                    ["name"] = "Notify sales",
                    ["statecode"] = new OptionSetValue(1),
                    ["ismanaged"] = false,
                    ["clientdata"] = "{\"properties\":{\"definition\":{\"triggers\":{\"t\":{\"inputs\":{\"parameters\":{\"subscriptionRequest/message\":3,\"subscriptionRequest/entityname\":\"account\",\"subscriptionRequest/scope\":4,\"subscriptionRequest/filteringattributes\":\"name\"}}}},\"actions\":{\"Get\":{\"inputs\":{\"host\":{\"connectionName\":\"shared_commondataserviceforapps\",\"operationId\":\"GetItem\"},\"parameters\":{\"entityName\":\"accounts\"}}}}}}}",
                }),
            "customapi" => FakeOrgService.Collection(
                new Entity("customapi", Guid.NewGuid()) { ["uniquename"] = "zava_Recalculate", ["isfunction"] = false, ["bindingtype"] = new OptionSetValue(1), ["statecode"] = new OptionSetValue(0) }),
            _ => new EntityCollection(),
        };
        return service;
    }

    [Fact]
    public void Lists_the_steps_of_every_assembly_and_endpoint_and_counts_the_hidden_ones()
    {
        FakeOrgService service = Org();

        TableDocument document = TableInventoryReader.Read(service, "account", "dev");

        Assert.Equal("account", document.Table);
        Assert.Equal(1, document.HiddenSteps);
        Assert.Equal(2, document.HiddenAllTablesSteps); // review of #803: counted apart from the table's own
        Assert.Equal(new[] { "Associate/40/Sync any association", "Create/10/Any table validation", "Create/40/Notify ERP", "Update/20/Stamp region" }, document.Steps.Select(s => $"{s.Message}/{s.Stage}/{s.Name}"));
        Assert.True(document.Steps[0].AllTables);

        TableStep validation = document.Steps[1];
        Assert.True(validation.AllTables);
        Assert.Equal("PreValidation", validation.StageName);
        Assert.True(validation.Managed);
        Assert.Equal("Contoso.Plugins", validation.Assembly);

        // Review of #803: the endpoint is named, not the platform's relay plugin.
        TableStep webhook = document.Steps[2];
        Assert.False(webhook.Enabled);
        Assert.Equal("async", webhook.Mode);
        Assert.Equal("serviceendpoint", webhook.HandlerType);
        Assert.Equal("ERP hook", webhook.Handler);
        Assert.Null(webhook.Assembly);

        TableStep stamp = document.Steps[3];
        Assert.False(stamp.AllTables);
        Assert.Equal("sync", stamp.Mode);
        Assert.Equal(10, stamp.Rank);
        Assert.Equal(new[] { "address1_city", "address1_country" }, stamp.FilteringAttributes);
        Assert.Equal("Zava.RegionStamp", stamp.Handler);
        TableStepImage image = Assert.Single(stamp.Images);
        Assert.Equal(("PreImage", "pre"), (image.Alias, image.Type));
        Assert.Equal(new[] { "address1_country", "name" }, image.Attributes);

        // Images are read for the listed steps only, and the unfiltered read is limited to the table's messages.
        QueryExpression imageQuery = service.Queries.Single(q => q.EntityName == "sdkmessageprocessingstepimage");
        Assert.DoesNotContain(HiddenStep, imageQuery.Criteria.Conditions.Single().Values.Cast<Guid>());
        QueryExpression unfiltered = service.Queries.Single(q => q.EntityName == "sdkmessageprocessingstep" && q.Criteria.Conditions.Any(c => c.Operator == ConditionOperator.Null));
        // Review of #803: Associate / Disassociate have no table filter, so their unfiltered steps are read too.
        Assert.Equal(new object[] { "Associate", "Create", "Disassociate", "Update" }, unfiltered.LinkEntities.Single(l => l.EntityAlias == "msg").LinkCriteria.Conditions.Single().Values);
        QueryExpression filtered = service.Queries.First(q => q.EntityName == "sdkmessageprocessingstep");
        Assert.Equal("account", filtered.LinkEntities.Single(l => l.EntityAlias == "filter").LinkCriteria.Conditions.Single().Values.Single());
    }

    // Review of #803: one In condition with thousands of step ids exceeds the server's limit; read in chunks.
    [Fact]
    public void Images_are_read_in_chunks_of_step_ids()
    {
        FakeOrgService service = Org();
        Entity[] many = Enumerable.Range(0, TableInventoryReader.ImageQueryChunk + 3)
            .Select(i => Step(Guid.NewGuid(), "Update", 40, 0, i, "S" + i, hidden: false, managed: false, type: ("T", "A")))
            .ToArray();
        Func<QueryExpression, EntityCollection> inner = service.OnRetrieveMultiple;
        service.OnRetrieveMultiple = q => q.EntityName == "sdkmessageprocessingstep" && !q.Criteria.Conditions.Any() ? FakeOrgService.Collection(many) : inner(q);

        TableInventoryReader.Read(service, "account", null);

        int[] sizes = service.Queries.Where(q => q.EntityName == "sdkmessageprocessingstepimage").Select(q => q.Criteria.Conditions.Single().Values.Count).ToArray();
        // 503 table steps and the 2 visible steps of the unfiltered read: 505 ids, in chunks of 500 and 5.
        Assert.Equal(new[] { TableInventoryReader.ImageQueryChunk, 5 }, sizes);
    }

    [Fact]
    public void Lists_the_columns_a_write_cannot_set()
    {
        FakeOrgService service = Org(
            Attribute("name", validForUpdate: true, source: 0),
            Attribute("createdon", validForUpdate: false, source: null),
            Attribute("owneridname", validForUpdate: false, source: null, attributeOf: "ownerid"),
            Attribute("openrevenue", validForUpdate: false, source: 2),
            Attribute("zava_score", validForUpdate: false, source: 1),
            Attribute("zava_total", validForUpdate: false, source: 3));

        TableColumns columns = TableInventoryReader.Read(service, "account", null).Columns;

        Assert.Equal(new[] { "createdon", "openrevenue", "zava_score", "zava_total" }, columns.NotValidForUpdate);
        Assert.Equal(new[] { "openrevenue:rollup", "zava_score:calculated", "zava_total:formula" }, columns.Computed.Select(c => $"{c.Name}:{c.Kind}"));
    }

    [Fact]
    public void An_unknown_table_fails_before_any_step_query()
    {
        FakeOrgService service = Org();

        Assert.ThrowsAny<Exception>(() => TableInventoryReader.Read(service, "nosuchtable", null));
        Assert.Empty(service.Queries);
    }

    private static Entity Step(Guid id, string message, int stage, int mode, int rank, string name, bool hidden, bool managed, (string Type, string Assembly)? type, string? filtering = null, EntityReference? handler = null, bool enabled = true)
    {
        Entity step = new("sdkmessageprocessingstep", id)
        {
            ["name"] = name,
            ["stage"] = new OptionSetValue(stage),
            ["mode"] = new OptionSetValue(mode),
            ["rank"] = rank,
            ["statecode"] = new OptionSetValue(enabled ? 0 : 1),
            ["ishidden"] = new BooleanManagedProperty(hidden),
            ["ismanaged"] = managed,
            ["eventhandler"] = handler ?? new EntityReference("plugintype", Guid.NewGuid()),
        };
        if (filtering is not null)
        {
            step["filteringattributes"] = filtering;
        }

        Aliased(step, "msg.name", message);
        if (type is { } t)
        {
            Aliased(step, "type.typename", t.Type);
            Aliased(step, "type.assemblyname", t.Assembly);
        }

        return step;
    }

    private static Entity Aliased(Entity entity, string alias, string value)
    {
        entity[alias] = new AliasedValue("x", alias.Split('.')[1], value);
        return entity;
    }

    private static EntityMetadata Metadata(string logicalName, AttributeMetadata[] attributes)
    {
        EntityMetadata metadata = new() { LogicalName = logicalName };
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.Attributes))!.SetValue(metadata, attributes);
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.EntitySetName))!.SetValue(metadata, logicalName + "s"); // actions name it
        return metadata;
    }

    private static AttributeMetadata Attribute(string name, bool validForUpdate, int? source, string? attributeOf = null)
    {
        StringAttributeMetadata attribute = new() { LogicalName = name, SourceType = source };
        Set(attribute, nameof(AttributeMetadata.IsValidForUpdate), validForUpdate);
        if (attributeOf is not null)
        {
            Set(attribute, nameof(AttributeMetadata.AttributeOf), attributeOf);
        }

        return attribute;
    }

    private static void Set(object target, string property, object value) =>
        typeof(AttributeMetadata).GetProperty(property, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
}

[Collection("ConsoleRedirect")]
public class TableCommandTests
{
    [Fact]
    public void Show_prints_the_inventory_and_writes_the_json_document()
    {
        (int exit, string stdout, _) = Run(["show", "Account", "--connection-string", Connection, "--json"]);

        Assert.Equal(ExitSuccess, exit);
        using JsonDocument json = JsonDocument.Parse(stdout);
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("account", json.RootElement.GetProperty("table").GetString());
        Assert.Equal(4, json.RootElement.GetProperty("steps").GetArrayLength());
        Assert.Equal(1, json.RootElement.GetProperty("hiddenSteps").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("hiddenAllTablesSteps").GetInt32());
        Assert.Equal("realtime", json.RootElement.GetProperty("workflows").EnumerateArray().Single(w => w.GetProperty("name").GetString() == "Stamp").GetProperty("mode").GetString());
        Assert.Equal("Modified", json.RootElement.GetProperty("flows")[0].GetProperty("trigger").GetProperty("changeType").GetString());
        Assert.Equal("entity", json.RootElement.GetProperty("customApis")[0].GetProperty("binding").GetString());

        (exit, stdout, _) = Run(["show", "account", "--connection-string", Connection]);
        Assert.Equal(ExitSuccess, exit);
        Assert.Contains("Steps (4; hidden platform steps not listed: 1 on the table, 2 on all tables):", stdout);
        Assert.Contains("Create PreValidation sync rank 2 (all tables, managed)", stdout);
        Assert.Contains("Create PostOperation async rank 1 (disabled)", stdout);
        Assert.Contains("handler: serviceendpoint ERP hook", stdout);
        Assert.DoesNotContain("ServiceBusPlugin", stdout);
        Assert.Contains("Update PreOperation sync rank 10 on address1_city, address1_country", stdout);
        Assert.Contains("image PreImage (pre): address1_country, name", stdout);
        Assert.Contains("Workflows, business rules, classic actions, business process flows (2):", stdout);
        Assert.Contains("  Stamp (workflow, realtime, scope Organization, activated)", stdout);
        Assert.Contains("    on Create PreOperation", stdout);
        Assert.Contains("    on Update PostOperation (name)", stdout);
        Assert.Contains("  Lead to Account (businessProcessFlow, activated, starts on lead, managed)", stdout);
        Assert.Contains("  Notify sales (on)", stdout);
        Assert.Contains("    trigger: Modified (name), scope Organization", stdout);
        Assert.Contains("    actions: GetItem", stdout);
        Assert.Contains("  zava_Recalculate (action, bound to a row)", stdout);
    }

    // Review of #803: --out writes the document instead of stdout, as inspect does.
    [Fact]
    public void Out_writes_the_document_and_nothing_on_stdout()
    {
        string file = Path.Combine(Path.GetTempPath(), "vela-table-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            (int exit, string stdout, _) = Run(["show", "account", "--connection-string", Connection, "--out", file]);

            Assert.Equal(ExitSuccess, exit);
            Assert.Equal(string.Empty, stdout);
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(file));
            Assert.Equal("account", json.RootElement.GetProperty("table").GetString());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(new[] { "list", "account" }, "Usage: vela table show")]
    [InlineData(new[] { "show", "--connection-string", Connection }, "Specify the table's logical name")]
    [InlineData(new[] { "show", "account", "--package", "a.nupkg" }, "--package")]
    public void Invalid_arguments_exit_2(string[] args, string message)
    {
        (int exit, _, string stderr) = Run(args);

        Assert.Equal(ExitInvalidArguments, exit);
        Assert.Contains(message, stderr);
    }

    [Fact]
    public void An_unknown_table_exits_4_with_its_name()
    {
        (int exit, _, string stderr) = Run(["show", "nosuchtable", "--connection-string", Connection]);

        Assert.Equal(ExitError, exit);
        Assert.Contains("Could not read table 'nosuchtable'", stderr);
    }

    // A connection string, so no credential is acquired (CI has no Azure login): the read is replaced anyway.
    private const string Connection = "AuthType=ClientSecret;Url=https://x.crm.dynamics.com;ClientId=00000000-0000-0000-0000-000000000001;ClientSecret=s";

    private static (int Exit, string Stdout, string Stderr) Run(string[] args)
    {
        var original = TableCommand.ReadWith;
        TextWriter outWriter = Console.Out, errWriter = Console.Error;
        StringWriter stdout = new(), stderr = new();
        try
        {
            TableCommand.ReadWith = (_, read) => read(TableInventoryReaderTests.Org());
            Console.SetOut(stdout);
            Console.SetError(stderr);
            int exit = TableCommand.Run(args, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            TableCommand.ReadWith = original;
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
        }
    }
}
