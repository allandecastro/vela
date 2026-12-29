using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Vela.Cli.Tests.TestSupport;
using Xunit;

namespace Vela.Cli.Tests;

// vela table show, second half of vela#773: the logic outside plugin steps (workflows, business rules, cloud flows,
// Custom APIs bound to the table). The shapes below are those read live on a dev environment.
public class TableLogicReaderTests
{
    private static string Flow(string triggers, string actions) =>
        "{\"properties\":{\"definition\":{\"triggers\":{" + triggers + "},\"actions\":{" + actions + "}}}}";

    private const string AccountTrigger = "\"When_updated\":{\"type\":\"OpenApiConnectionWebhook\",\"inputs\":{\"host\":{\"connectionName\":\"shared_commondataserviceforapps\",\"operationId\":\"SubscribeWebhookTrigger\"},\"parameters\":{\"subscriptionRequest/message\":3,\"subscriptionRequest/entityname\":\"Account\",\"subscriptionRequest/scope\":4,\"subscriptionRequest/filteringattributes\":\"statecode, name\"}}}";

    private static string Action(string name, string operation, string entitySet, string connection = "shared_commondataserviceforapps_1") =>
        $"\"{name}\":{{\"type\":\"OpenApiConnection\",\"inputs\":{{\"host\":{{\"connectionName\":\"{connection}\",\"operationId\":\"{operation}\"}},\"parameters\":{{\"entityName\":\"{entitySet}\"}}}}}}";

    [Fact]
    public void A_dataverse_trigger_on_the_table_is_read_with_its_change_type_scope_and_columns()
    {
        (TableFlowTrigger? trigger, string[] actions) = TableLogicReader.ParseFlow(Flow(AccountTrigger, string.Empty), "account", "accounts")!.Value;

        Assert.NotNull(trigger);
        Assert.Equal(("Modified", "Organization"), (trigger.ChangeType, trigger.Scope));
        Assert.Equal(new[] { "name", "statecode" }, trigger.FilteringAttributes);
        Assert.Empty(actions);
    }

    // The choices of callbackregistration.message and .scope, read live; a value given as a string is read too.
    [Theory]
    [InlineData("1", "Added")]
    [InlineData("2", "Deleted")]
    [InlineData("3", "Modified")]
    [InlineData("4", "Added or Modified")]
    [InlineData("5", "Added or Deleted")]
    [InlineData("6", "Modified or Deleted")]
    [InlineData("7", "Added or Modified or Deleted")]
    [InlineData("\"4\"", "Added or Modified")]
    [InlineData("9", "9")]
    public void Each_change_type_is_named(string message, string expected)
    {
        string trigger = AccountTrigger.Replace("\"subscriptionRequest/message\":3", $"\"subscriptionRequest/message\":{message}", StringComparison.Ordinal);

        Assert.Equal(expected, TableLogicReader.ParseFlow(Flow(trigger, string.Empty), "account", null)!.Value.Trigger!.ChangeType);
    }

    [Theory]
    [InlineData(1, "User")]
    [InlineData(2, "BusinessUnit")]
    [InlineData(3, "ParentChildBusinessUnit")]
    [InlineData(4, "Organization")]
    public void Each_scope_is_named(int scope, string expected)
    {
        string trigger = AccountTrigger.Replace("\"subscriptionRequest/scope\":4", $"\"subscriptionRequest/scope\":{scope}", StringComparison.Ordinal);

        Assert.Equal(expected, TableLogicReader.ParseFlow(Flow(trigger, string.Empty), "account", null)!.Value.Trigger!.Scope);
    }

    // Actions name the table by its entity set name, at any depth: a scope, a condition's branches, a switch's cases
    // and default. Another table, another connector or a dynamic table are not counted.
    [Fact]
    public void Dataverse_actions_on_the_table_are_found_at_any_depth()
    {
        string actions = string.Join(",",
            Action("Get", "GetItem", "accounts"),
            "\"Scope\":{\"type\":\"Scope\",\"actions\":{" + Action("Update", "UpdateRecord", "Accounts") + "}}",
            "\"Condition\":{\"type\":\"If\",\"actions\":{" + Action("List", "ListRecords", "accounts") + "},\"else\":{\"actions\":{" + Action("Delete", "DeleteRecord", "accounts") + "}}}",
            "\"Switch\":{\"type\":\"Switch\",\"cases\":{\"A\":{\"actions\":{" + Action("Create", "CreateRecord", "accounts") + "}}},\"default\":{\"actions\":{" + Action("Bound", "PerformBoundAction", "accounts") + "}}}",
            Action("Other", "UpdateOnlyRecord", "contacts"),
            Action("Sql", "PatchItem", "accounts", connection: "shared_sql"),
            Action("Dynamic", "GetItem", "@variables('table')"));

        (TableFlowTrigger? trigger, string[] found) = TableLogicReader.ParseFlow(Flow(string.Empty, actions), "account", "accounts")!.Value;

        Assert.Null(trigger);
        Assert.Equal(new[] { "CreateRecord", "DeleteRecord", "GetItem", "ListRecords", "PerformBoundAction", "UpdateRecord" }, found);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"properties\":{}}")]
    public void A_definition_that_cannot_be_read_gives_nothing(string? clientData)
    {
        Assert.Null(TableLogicReader.ParseFlow(clientData, "account", "accounts"));
    }

    // The definition named the table only in passing (another table's trigger, a string): not a flow on the table.
    [Fact]
    public void A_flow_that_only_mentions_the_table_is_not_listed()
    {
        string trigger = AccountTrigger.Replace("\"Account\"", "\"contact\"", StringComparison.Ordinal);

        Assert.Null(TableLogicReader.ParseFlow(Flow(trigger, Action("Compose", "GetItem", "contacts")), "account", "accounts"));
    }

    [Fact]
    public void Flows_reads_the_cloud_flows_naming_the_table_by_either_name()
    {
        FakeOrgService service = new()
        {
            OnRetrieveMultiple = _ => FakeOrgService.Collection(
                FlowRow("On account", 1, Flow(AccountTrigger, string.Empty)),
                FlowRow("Mentions only", 0, Flow(string.Empty, Action("Get", "GetItem", "contacts"))),
                FlowRow("Acts on accounts", 0, Flow(string.Empty, Action("Get", "GetItem", "accounts")))),
        };

        TableFlow[] flows = TableLogicReader.Flows(service, "account", "accounts");

        Assert.Equal(new[] { "Acts on accounts:False", "On account:True" }, flows.Select(f => $"{f.Name}:{f.Enabled}"));
        QueryExpression query = Assert.Single(service.Queries);
        Assert.Equal("workflow", query.EntityName);
        Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "category" && (int)c.Values.Single() == 5);
        Assert.Equal(new object[] { "%\"account\"%", "%\"accounts\"%" }, query.Criteria.Filters.Single().Conditions.Select(c => c.Values.Single()));
    }

    [Fact]
    public void Workflows_reads_each_kind_with_the_triggers_of_a_classic_workflow()
    {
        FakeOrgService service = new()
        {
            OnRetrieveMultiple = _ => FakeOrgService.Collection(
                Workflow("Stamp on create", category: 0, state: 1, mode: 1, create: true, updateColumns: "statecode,name", createStage: 20, updateStage: 40),
                Workflow("Notify", category: 0, state: 0, mode: 0, delete: true, onDemand: true),
                Workflow("Lock fields", category: 2, state: 1),
                Workflow("Recalculate", category: 3, state: 1),
                Workflow("Sales process", category: 4, state: 1)),
        };

        TableWorkflow[] workflows = TableLogicReader.Workflows(service, "account");

        Assert.Equal(new[] { "action:Recalculate", "businessProcessFlow:Sales process", "businessRule:Lock fields", "workflow:Notify", "workflow:Stamp on create" }, workflows.Select(w => $"{w.Kind}:{w.Name}"));

        TableWorkflow realTime = workflows.Single(w => w.Name == "Stamp on create");
        Assert.Equal(("realtime", true, false), (realTime.Mode, realTime.Enabled, realTime.OnDemand));
        Assert.Equal(new[] { "Create PreOperation ", "Update PostOperation name,statecode" }, realTime.Triggers.Select(t => $"{t.Message} {t.Stage} {string.Join(",", t.Columns)}"));

        TableWorkflow background = workflows.Single(w => w.Name == "Notify");
        Assert.Equal(("background", false, true), (background.Mode, background.Enabled, background.OnDemand));
        Assert.Equal("Delete", Assert.Single(background.Triggers).Message);
        Assert.Null(background.Triggers[0].Stage);

        TableWorkflow rule = workflows.Single(w => w.Kind == "businessRule");
        Assert.Null(rule.Mode);
        Assert.Empty(rule.Triggers);

        QueryExpression query = Assert.Single(service.Queries);
        Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "primaryentity" && (string)c.Values.Single() == "account");
        Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "type" && (int)c.Values.Single() == 1);
        Assert.Equal(new object[] { 0, 2, 3, 4 }, query.Criteria.Conditions.Single(c => c.AttributeName == "category").Values);
    }

    [Fact]
    public void CustomApis_reads_the_apis_bound_to_the_table_with_their_plugin()
    {
        Entity bound = new("customapi", Guid.NewGuid())
        {
            ["uniquename"] = "zava_Recalculate",
            ["isfunction"] = false,
            ["bindingtype"] = new OptionSetValue(1),
            ["isprivate"] = false,
            ["ismanaged"] = false,
            ["statecode"] = new OptionSetValue(0),
            ["type.typename"] = new AliasedValue("plugintype", "typename", "Zava.Plugins.RecalculateCustomApi"),
            ["type.assemblyname"] = new AliasedValue("plugintype", "assemblyname", "Zava.Plugins"),
        };
        Entity collection = new("customapi", Guid.NewGuid())
        {
            ["uniquename"] = "msdyn_Score",
            ["isfunction"] = true,
            ["bindingtype"] = new OptionSetValue(2),
            ["isprivate"] = true,
            ["ismanaged"] = true,
            ["statecode"] = new OptionSetValue(1),
        };
        FakeOrgService service = new() { OnRetrieveMultiple = _ => FakeOrgService.Collection(bound, collection) };

        TableCustomApi[] apis = TableLogicReader.CustomApis(service, "account");

        Assert.Equal(new TableCustomApi("msdyn_Score", "function", "entityCollection", null, null, true, true, false), apis[0]);
        Assert.Equal(new TableCustomApi("zava_Recalculate", "action", "entity", "Zava.Plugins.RecalculateCustomApi", "Zava.Plugins", false, false, true), apis[1]);
        QueryExpression query = Assert.Single(service.Queries);
        Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "boundentitylogicalname" && (string)c.Values.Single() == "account");
        Assert.Equal(new object[] { 1, 2 }, query.Criteria.Conditions.Single(c => c.AttributeName == "bindingtype").Values);
    }

    private static Entity FlowRow(string name, int state, string clientData) => new("workflow", Guid.NewGuid())
    {
        ["name"] = name,
        ["statecode"] = new OptionSetValue(state),
        ["ismanaged"] = true,
        ["clientdata"] = clientData,
    };

    private static Entity Workflow(string name, int category, int state, int? mode = null, bool create = false, bool delete = false, string? updateColumns = null, int? createStage = null, int? updateStage = null, bool onDemand = false)
    {
        Entity row = new("workflow", Guid.NewGuid())
        {
            ["name"] = name,
            ["category"] = new OptionSetValue(category),
            ["statecode"] = new OptionSetValue(state),
            ["ismanaged"] = false,
            ["triggeroncreate"] = create,
            ["triggerondelete"] = delete,
            ["ondemand"] = onDemand,
        };
        if (mode is { } m)
        {
            row["mode"] = new OptionSetValue(m);
        }

        if (updateColumns is not null)
        {
            row["triggeronupdateattributelist"] = updateColumns;
        }

        if (createStage is { } cs)
        {
            row["createstage"] = new OptionSetValue(cs);
        }

        if (updateStage is { } us)
        {
            row["updatestage"] = new OptionSetValue(us);
        }

        return row;
    }
}
