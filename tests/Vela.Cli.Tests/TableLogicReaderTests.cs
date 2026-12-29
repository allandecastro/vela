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
    [InlineData("3.0", "Modified")] // review of #806: a whole number written as a decimal
    [InlineData("\"x\"", "x")]
    public void Each_change_type_is_named(string message, string expected)
    {
        string trigger = AccountTrigger.Replace("\"subscriptionRequest/message\":3", $"\"subscriptionRequest/message\":{message}", StringComparison.Ordinal);

        Assert.Equal(expected, TableLogicReader.ParseFlow(Flow(trigger, string.Empty), "account", null)!.Value.Trigger!.ChangeType);
    }

    // Review of #806: "When an action is performed" names the message, and has no change type or scope.
    [Fact]
    public void A_business_event_trigger_names_its_message()
    {
        string trigger = "\"When_action\":{\"inputs\":{\"host\":{\"operationId\":\"BusinessEventsTrigger\"},\"parameters\":{\"subscriptionRequest/entityname\":\"lead\",\"subscriptionRequest/sdkmessagename\":\"zava_Qualify\",\"catalog\":\"all\"}}}";

        TableFlowTrigger found = TableLogicReader.ParseFlow(Flow(trigger, string.Empty), "lead", "leads")!.Value.Trigger!;

        Assert.Equal(("Action performed", "zava_Qualify"), (found.ChangeType, found.Action));
        Assert.Null(found.Scope);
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
    // Review of #806: an action names what it calls; one on another environment acts on another table; the connector
    // is recognised by its apiId too.
    [Theory]
    [InlineData(null, true)]
    [InlineData("current", true)]
    [InlineData("https://zava.crm.dynamics.com/", true)]
    [InlineData("https://other.crm.dynamics.com", false)]
    public void An_action_on_another_environment_is_not_counted(string? organization, bool counted)
    {
        string parameters = "\"entityName\":\"accounts\",\"actionName\":\"zava_Recalculate\"" + (organization is null ? string.Empty : $",\"organization\":\"{organization}\"");
        string action = "\"Run\":{\"inputs\":{\"host\":{\"apiId\":\"/providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps\",\"operationId\":\"PerformBoundActionWithOrganization\"},\"parameters\":{" + parameters + "}}}";

        (TableFlowTrigger? Trigger, string[] Actions)? parsed = TableLogicReader.ParseFlow(Flow(string.Empty, action), "account", "accounts", "https://zava.crm.dynamics.com");

        if (counted)
        {
            Assert.Equal(new[] { "PerformBoundActionWithOrganization(zava_Recalculate)" }, parsed!.Value.Actions);
        }
        else
        {
            Assert.Null(parsed);
        }
    }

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
    // Review of #806: shapes that made TryGetProperty throw and aborted the whole command.
    [InlineData("[]")]
    [InlineData("{\"properties\":null}")]
    [InlineData("{\"properties\":{\"definition\":null}}")]
    [InlineData("{\"properties\":{\"definition\":\"x\"}}")]
    [InlineData("{\"properties\":{\"definition\":{\"triggers\":{\"t\":1},\"actions\":{\"a\":1,\"b\":{\"inputs\":[]},\"c\":{\"inputs\":{\"host\":\"x\"}}}}}}")]
    [InlineData("{\"properties\":{\"definition\":{\"triggers\":[],\"actions\":\"x\"}}}")]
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

        Assert.Equal(new[] { "Acts on accounts:off", "On account:on" }, flows.Select(f => $"{f.Name}:{f.State}"));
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
            OnRetrieveMultiple = q => q.LinkEntities.Any() ? new EntityCollection() : FakeOrgService.Collection(
                Workflow("Stamp on create", category: 0, state: 1, mode: 1, create: true, updateColumns: "statecode,name", createStage: 20, updateStage: 40),
                Workflow("Notify", category: 0, state: 0, mode: 0, delete: true, onDemand: true, scope: 1),
                Workflow("Clean up", category: 0, state: 2, mode: 1, delete: true, deleteStage: 30),
                Workflow("Lock fields", category: 2, state: 1),
                Workflow("Recalculate", category: 3, state: 1),
                Workflow("Sales process", category: 4, state: 1)),
        };

        TableWorkflow[] workflows = TableLogicReader.Workflows(service, "account");

        Assert.Equal(new[] { "action:Recalculate", "businessProcessFlow:Sales process", "businessRule:Lock fields", "workflow:Clean up", "workflow:Notify", "workflow:Stamp on create" }, workflows.Select(w => $"{w.Kind}:{w.Name}"));

        // Review of #806: a suspended workflow is not a draft; an unknown stage is shown as its value.
        TableWorkflow suspended = workflows.Single(w => w.Name == "Clean up");
        Assert.Equal("suspended", suspended.State);
        Assert.Equal("30", Assert.Single(suspended.Triggers).Stage);

        TableWorkflow realTime = workflows.Single(w => w.Name == "Stamp on create");
        Assert.Equal(("realtime", "activated", false, "Organization"), (realTime.Mode, realTime.State, realTime.OnDemand, realTime.Scope));
        Assert.Equal(new[] { "Create PreOperation ", "Update PostOperation name,statecode" }, realTime.Triggers.Select(t => $"{t.Message} {t.Stage} {string.Join(",", t.Columns)}"));

        TableWorkflow background = workflows.Single(w => w.Name == "Notify");
        Assert.Equal(("background", "draft", true, "User"), (background.Mode, background.State, background.OnDemand, background.Scope));
        Assert.Equal("Delete", Assert.Single(background.Triggers).Message);
        Assert.Null(background.Triggers[0].Stage);

        TableWorkflow rule = workflows.Single(w => w.Kind == "businessRule");
        Assert.Null(rule.Mode);
        Assert.Null(rule.Scope);
        Assert.Empty(rule.Triggers);

        QueryExpression query = service.Queries[0];
        Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "primaryentity" && (string)c.Values.Single() == "account");
        Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "type" && (int)c.Values.Single() == 1);
        Assert.Equal(new object[] { 0, 2, 3, 4 }, query.Criteria.Conditions.Single(c => c.AttributeName == "category").Values);
    }

    // Review of #806: a business process flow also runs on the tables of its other stages (Lead to Opportunity Sales
    // Process has three stages on opportunity, seen live); one already read is not listed twice.
    [Fact]
    public void Workflows_adds_the_business_process_flows_with_a_stage_on_the_table()
    {
        Entity own = Workflow("Sales Process", category: 4, state: 1, primary: "opportunity");
        Entity staged = Workflow("Lead to Opportunity Sales Process", category: 4, state: 1, primary: "lead");
        FakeOrgService service = new()
        {
            OnRetrieveMultiple = q => q.LinkEntities.Any(l => l.LinkToEntityName == "processstage")
                ? FakeOrgService.Collection(staged, own)
                : FakeOrgService.Collection(own),
        };

        TableWorkflow[] workflows = TableLogicReader.Workflows(service, "opportunity");

        Assert.Equal(new[] { "Lead to Opportunity Sales Process:lead", "Sales Process:opportunity" }, workflows.Select(w => $"{w.Name}:{w.PrimaryTable}"));
        QueryExpression stages = service.Queries.Single(q => q.LinkEntities.Any());
        LinkEntity link = stages.LinkEntities.Single();
        Assert.Equal(("workflowid", "processid"), (link.LinkFromAttributeName, link.LinkToAttributeName));
        Assert.Equal("opportunity", link.LinkCriteria.Conditions.Single(c => c.AttributeName == "primaryentitytypecode").Values.Single());
        Assert.Equal(4, stages.Criteria.Conditions.Single(c => c.AttributeName == "category").Values.Single());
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
        LinkEntity type = query.LinkEntities.Single();
        Assert.Equal(("plugintype", "type", JoinOperator.LeftOuter), (type.LinkToEntityName, type.EntityAlias, type.JoinOperator));
    }

    private static Entity FlowRow(string name, int state, string clientData) => new("workflow", Guid.NewGuid())
    {
        ["name"] = name,
        ["statecode"] = new OptionSetValue(state),
        ["ismanaged"] = true,
        ["clientdata"] = clientData,
    };

    private static Entity Workflow(string name, int category, int state, int? mode = null, bool create = false, bool delete = false, string? updateColumns = null, int? createStage = null, int? updateStage = null, bool onDemand = false, int? scope = 4, int? deleteStage = null, string primary = "account")
    {
        Entity row = new("workflow", Guid.NewGuid())
        {
            ["name"] = name,
            ["primaryentity"] = primary,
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

        if (deleteStage is { } ds)
        {
            row["deletestage"] = new OptionSetValue(ds);
        }

        if (scope is { } sc)
        {
            row["scope"] = new OptionSetValue(sc);
        }

        return row;
    }
}
