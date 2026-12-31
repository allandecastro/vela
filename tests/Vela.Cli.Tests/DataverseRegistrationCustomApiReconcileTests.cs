using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Vela.Cli;
using Xunit;
using static Vela.Cli.Tests.TestSupport.RegistrationFactory;
using TestSupport = Vela.Cli.Tests.TestSupport;

namespace Vela.Cli.Tests;

/// <summary>
/// What the Custom API reconciliation reports and reads (vela#680, the cli-customapi mutation survivors): the apply
/// log lines, the columns it asks Dataverse for, the tables it writes the parameters to, its error messages, and the
/// edge cases of an existing row with missing or blank columns.
/// </summary>
public sealed class DataverseRegistrationCustomApiReconcileTests
{
    private const string Plugin = "Zava.Plugins.MyApi";

    private static readonly CustomApiParameterApplyDefinition Amount = new("Amount", IsOptional: true, ParameterTypeName: "System.Int32", IsCollection: false, LogicalEntityName: null);

    private static List<string> CaptureLog(Action action)
    {
        List<string> lines = new();
        Action<string>? original = DataverseRegistration.LogSink;
        DataverseRegistration.LogSink = lines.Add;
        try
        {
            action();
        }
        finally
        {
            DataverseRegistration.LogSink = original;
        }

        return lines;
    }

    private static TestSupport.FakeOrgService Service(Entity? existingApi = null, params Entity[] existingParameters) => new()
    {
        OnRetrieveMultiple = q => q.EntityName switch
        {
            "customapi" when existingApi != null => TestSupport.FakeOrgService.Collection(existingApi),
            "customapirequestparameter" or "customapiresponseproperty" => TestSupport.FakeOrgService.Collection(existingParameters.Where(p => p.LogicalName == q.EntityName).ToArray()),
            _ => new EntityCollection(),
        },
        OnRetrieve = (entity, id, _) => entity == "customapi" && existingApi != null && id == existingApi.Id ? existingApi : new Entity(entity, id),
    };

    private static JsonElement Definition(object? inputs = null, object? outputs = null, bool bound = false) => Json(new
    {
        pluginTypeName = Plugin,
        uniqueName = "zava_DoThing",
        isFunction = false,
        isBound = bound,
        boundEntityLogicalName = bound ? "account" : null,
        bindingType = bound ? 1 : 0,
        isPrivate = false,
        inputParameters = inputs ?? Array.Empty<object>(),
        outputParameters = outputs ?? Array.Empty<object>(),
    });

    private static Dictionary<string, Guid> Types() => new() { [Plugin] = Guid.NewGuid() };

    // ---- the apply log ------------------------------------------------------------------------------

    [Fact]
    public void Creating_a_custom_api_logs_it_and_each_parameter_with_its_type()
    {
        TestSupport.FakeOrgService service = Service();

        List<string> log = CaptureLog(() => DataverseRegistration.UpsertCustomApi(service, Types(), Definition(
            inputs: new[] { new { name = "Amount", parameterTypeName = "System.Int32", isOptional = true }, new { name = "Code", parameterTypeName = "System.String", isOptional = false } },
            outputs: new[] { new { name = "Total", parameterTypeName = "System.Decimal" } })));

        Assert.Equal(new[]
        {
            "[custom-api] create zava_DoThing",
            "  [input-param] create Amount [System.Int32, optional]",
            "  [input-param] create Code [System.String]",
            "  [output-param] create Total [System.Decimal]",
        }, log);
    }

    [Fact]
    public void Updating_a_custom_api_logs_an_update()
    {
        Entity existing = new("customapi", Guid.NewGuid());

        List<string> log = CaptureLog(() => DataverseRegistration.UpsertCustomApi(Service(existing), Types(), Definition()));

        Assert.Equal(new[] { "[custom-api] update zava_DoThing" }, log);
    }

    // A response property has no optional flag: the log never says optional for it, whatever the definition carries.
    [Fact]
    public void A_response_property_is_logged_without_an_optional_flag()
    {
        List<string> log = CaptureLog(() => DataverseRegistration.SyncCustomApiResponseProperties(Service(), Guid.NewGuid(), "zava_DoThing", [Amount]));

        Assert.Equal(new[] { "  [output-param] create Amount [System.Int32]" }, log);
    }

    [Fact]
    public void A_quiet_apply_logs_nothing()
    {
        List<string> log = CaptureLog(() => DataverseRegistration.UpsertCustomApi(Service(), Types(), Definition(inputs: new[] { new { name = "Amount", parameterTypeName = "System.Int32" } }), verbose: false));

        Assert.Empty(log);
    }

    [Fact]
    public void A_parameter_whose_type_changed_is_logged_as_recreated()
    {
        Entity existing = Parameter("customapirequestparameter", "Amount", type: SdkConstants.CustomApiParameterType.String, optional: true);
        TestSupport.FakeOrgService service = Service(null, existing);

        List<string> log = CaptureLog(() => DataverseRegistration.SyncCustomApiRequestParameters(service, Guid.NewGuid(), "zava_DoThing", [Amount]));

        Assert.Equal(new[] { "  [input-param] recreate Amount [System.Int32, optional]" }, log);
        Assert.Contains(("customapirequestparameter", existing.Id), service.Deleted);
    }

    [Fact]
    public void A_description_change_is_updated_in_place_and_logged()
    {
        Entity existing = Parameter("customapirequestparameter", "Amount", type: SdkConstants.CustomApiParameterType.Integer, optional: true, description: "Old text");
        TestSupport.FakeOrgService service = Service(null, existing);

        List<string> log = CaptureLog(() => DataverseRegistration.SyncCustomApiRequestParameters(service, Guid.NewGuid(), "zava_DoThing", [Amount with { Description = "The amount" }]));

        Assert.Equal(new[] { "  [input-param] update Amount [System.Int32, optional]" }, log);
        Entity update = Assert.Single(service.Updated);
        Assert.Equal(("customapirequestparameter", existing.Id, "The amount"), (update.LogicalName, update.Id, update.GetAttributeValue<string>("description")));
        Assert.Empty(service.Created);
        Assert.Empty(service.Deleted);
    }

    [Fact]
    public void An_unchanged_parameter_is_left_alone_and_not_logged()
    {
        Entity existing = Parameter("customapirequestparameter", "Amount", type: SdkConstants.CustomApiParameterType.Integer, optional: true, description: "Amount");
        TestSupport.FakeOrgService service = Service(null, existing);

        List<string> log = CaptureLog(() => DataverseRegistration.SyncCustomApiRequestParameters(service, Guid.NewGuid(), "zava_DoThing", [Amount]));

        Assert.Empty(log);
        Assert.Empty(service.Updated);
        Assert.Empty(service.Created);
        Assert.Empty(service.Deleted);
    }

    // A row no longer declared is deleted, including one read without a name (it cannot match a declared parameter).
    [Fact]
    public void A_parameter_no_longer_declared_is_deleted_and_logged()
    {
        Entity old = Parameter("customapiresponseproperty", "Old", type: SdkConstants.CustomApiParameterType.String);
        Entity nameless = new("customapiresponseproperty", Guid.NewGuid()) { ["type"] = new OptionSetValue(SdkConstants.CustomApiParameterType.String) };
        TestSupport.FakeOrgService service = Service(null, old, nameless);

        List<string> log = CaptureLog(() => DataverseRegistration.SyncCustomApiResponseProperties(service, Guid.NewGuid(), "zava_DoThing", []));

        Assert.Equal(new[] { "  [output-param] delete Old", "  [output-param] delete " }, log);
        Assert.Equal(new[] { ("customapiresponseproperty", old.Id), ("customapiresponseproperty", nameless.Id) }, service.Deleted);
    }

    // ---- what is read and written where -------------------------------------------------------------

    [Fact]
    public void Request_parameters_are_read_with_their_optional_flag_and_written_to_their_table()
    {
        TestSupport.FakeOrgService service = Service();

        DataverseRegistration.SyncCustomApiRequestParameters(service, Guid.NewGuid(), "zava_DoThing", [Amount], verbose: false);

        QueryExpression query = Assert.Single(service.Queries);
        Assert.Equal("customapirequestparameter", query.EntityName);
        Assert.Equal(new[] { "customapirequestparameterid", "name", "uniquename", "type", "logicalentityname", "description", "isoptional" }, query.ColumnSet.Columns);
        Assert.Equal("customapirequestparameter", Assert.Single(service.Created).LogicalName);
    }

    [Fact]
    public void Response_properties_are_read_without_an_optional_flag_and_written_to_their_table()
    {
        TestSupport.FakeOrgService service = Service();

        DataverseRegistration.SyncCustomApiResponseProperties(service, Guid.NewGuid(), "zava_DoThing", [Amount with { IsOptional = false }], verbose: false);

        QueryExpression query = Assert.Single(service.Queries);
        Assert.Equal("customapiresponseproperty", query.EntityName);
        Assert.Equal(new[] { "customapiresponsepropertyid", "name", "uniquename", "type", "logicalentityname", "description" }, query.ColumnSet.Columns);
        Entity created = Assert.Single(service.Created);
        Assert.Equal("customapiresponseproperty", created.LogicalName);
        Assert.False(created.Contains("isoptional"));
    }

    [Fact]
    public void An_update_reads_the_create_only_columns_of_the_live_api()
    {
        Entity existing = new("customapi", Guid.NewGuid());
        ColumnSet? read = null;
        TestSupport.FakeOrgService service = Service(existing);
        service.OnRetrieve = (entity, id, columns) =>
        {
            read = columns;
            return existing;
        };

        DataverseRegistration.UpsertCustomApi(service, Types(), Definition(), verbose: false);

        Assert.Equal(new[] { "isfunction", "bindingtype", "boundentitylogicalname", "allowedcustomprocessingsteptype", "workflowsdkstepenabled" }, read!.Columns);
    }

    // A bound API applied again with the same table is not a change of its create-only binding.
    [Fact]
    public void An_unchanged_bound_table_is_not_a_change()
    {
        Entity existing = new("customapi", Guid.NewGuid())
        {
            ["bindingtype"] = new OptionSetValue(1),
            ["boundentitylogicalname"] = "account",
        };
        TestSupport.FakeOrgService service = Service(existing);

        DataverseRegistration.UpsertCustomApi(service, Types(), Definition(bound: true), verbose: false);

        Assert.Equal(existing.Id, Assert.Single(service.Updated).Id);
    }

    [Fact]
    public void A_removed_api_is_checked_against_its_plugin_type_before_the_delete()
    {
        Guid apiId = Guid.NewGuid(), ours = Guid.NewGuid();
        ColumnSet? read = null;
        TestSupport.FakeOrgService service = new()
        {
            OnRetrieveMultiple = q => q.EntityName == "customapi" ? TestSupport.FakeOrgService.Collection(new Entity("customapi", apiId)) : new EntityCollection(),
            OnRetrieve = (entity, id, columns) =>
            {
                read = columns;
                return new Entity(entity, id) { ["plugintypeid"] = new EntityReference("plugintype", ours) };
            },
        };

        DataverseRegistration.DeleteCustomApi(service, Definition(), new Dictionary<string, Guid> { [Plugin] = ours });

        Assert.Equal(new[] { "plugintypeid" }, read!.Columns);
        Assert.Contains(("customapi", apiId), service.Deleted);
    }

    // ---- an existing row with missing or blank columns ----------------------------------------------

    // A blank logicalentityname reads as none: no recreate for a parameter that declares no table.
    [Fact]
    public void A_blank_table_on_the_live_parameter_matches_no_table()
    {
        Entity existing = Parameter("customapirequestparameter", "Amount", type: SdkConstants.CustomApiParameterType.Integer, optional: true, description: "Amount");
        existing["logicalentityname"] = "";
        TestSupport.FakeOrgService service = Service(null, existing);

        DataverseRegistration.SyncCustomApiRequestParameters(service, Guid.NewGuid(), "zava_DoThing", [Amount], verbose: false);

        Assert.Empty(service.Deleted);
        Assert.Empty(service.Created);
    }

    // A live parameter read without a type matches no type, so it is recreated, whatever the declared one.
    [Fact]
    public void A_live_parameter_without_a_type_is_recreated()
    {
        Entity existing = Parameter("customapirequestparameter", "When", type: null, optional: false, description: "When");
        TestSupport.FakeOrgService service = Service(null, existing);

        DataverseRegistration.SyncCustomApiRequestParameters(service, Guid.NewGuid(), "zava_DoThing", [new CustomApiParameterApplyDefinition("When", false, "System.DateTime", false, null)], verbose: false);

        Assert.Contains(("customapirequestparameter", existing.Id), service.Deleted);
        Assert.Equal(SdkConstants.CustomApiParameterType.DateTime, Assert.Single(service.Created).GetAttributeValue<OptionSetValue>("type").Value);
    }

    // A live parameter read without isoptional is a required one.
    [Fact]
    public void A_live_parameter_without_an_optional_flag_is_required()
    {
        Entity existing = Parameter("customapirequestparameter", "Amount", type: SdkConstants.CustomApiParameterType.Integer, optional: null, description: "Amount");
        TestSupport.FakeOrgService service = Service(null, existing);

        DataverseRegistration.SyncCustomApiRequestParameters(service, Guid.NewGuid(), "zava_DoThing", [Amount with { IsOptional = false }], verbose: false);

        Assert.Empty(service.Deleted);
        Assert.Empty(service.Created);
    }

    // ---- messages -----------------------------------------------------------------------------------

    [Fact]
    public void The_no_longer_ours_message_says_what_happened_and_what_to_do()
    {
        Assert.Equal(
            "Custom API 'zava_DoThing' is no longer implemented by a plugin type of the assemblies being applied, as when the plan was computed. " +
            "Vela will not delete it; re-run plan/apply against the current environment.",
            DataverseRegistration.CustomApiNoLongerOursMessage("zava_DoThing"));
    }

    [Fact]
    public void A_create_only_change_explains_why_and_how_to_recreate()
    {
        Entity existing = new("customapi", Guid.NewGuid()) { ["isfunction"] = true };

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => DataverseRegistration.UpsertCustomApi(Service(existing), Types(), Definition(), verbose: false));

        Assert.StartsWith(
            "Custom API 'zava_DoThing': isFunction (True -> False) cannot be changed on an existing Custom API. These are set at creation and " +
            "Dataverse ignores such updates, so applying would report success but never converge. Delete the Custom API and re-apply to recreate it with ",
            error.Message);
    }

    [Fact]
    public void Several_create_only_changes_are_listed_together()
    {
        Entity existing = new("customapi", Guid.NewGuid()) { ["isfunction"] = true, ["bindingtype"] = new OptionSetValue(2) };

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => DataverseRegistration.UpsertCustomApi(Service(existing), Types(), Definition(), verbose: false));

        Assert.StartsWith("Custom API 'zava_DoThing': isFunction (True -> False), bindingType (2 -> 0) cannot be changed", error.Message);
    }

    [Fact]
    public void Labels_over_their_limit_are_reported_together()
    {
        CustomApiApplyDefinition definition = DefinitionParser.ParseCustomApiDefinition(Json(new { pluginTypeName = Plugin, uniqueName = "zava_DoThing", isFunction = false, isBound = false, isPrivate = false, displayName = new string('d', 101), description = new string('x', 301) }));

        string? error = DataverseRegistration.GetCustomApiLabelLengthError(definition);

        Assert.Equal(
            "Custom API 'zava_DoThing': the display name has 101 characters (Dataverse stores at most 100); " +
            "the description has 301 characters (Dataverse stores at most 300). Shorten them.",
            error);
    }

    // The prefix is followed by its underscore: "zavaSales_" does not carry the prefix "zava".
    [Fact]
    public void A_name_that_only_starts_with_the_prefix_letters_lacks_the_prefix()
    {
        Assert.Throws<InvalidOperationException>(() => DataverseRegistration.UpsertCustomApi(Service(), Types(), Json(new { pluginTypeName = Plugin, uniqueName = "zavaSales_DoThing", isFunction = false, isBound = false, isPrivate = false }), verbose: false, solutionPrefix: "zava"));
        Assert.Single(DataverseRegistration.FindCustomApiPrefixViolations("zava", new[] { "zavaSales_DoThing" }));
    }

    // ---- type names ---------------------------------------------------------------------------------

    // Every spelling the table resolves: the CLR name, the Custom API label and the C# alias, in any case.
    [Theory]
    [InlineData("System.Boolean", SdkConstants.CustomApiParameterType.Boolean)]
    [InlineData("bool", SdkConstants.CustomApiParameterType.Boolean)]
    [InlineData("System.DateTime", SdkConstants.CustomApiParameterType.DateTime)]
    [InlineData("System.Decimal", SdkConstants.CustomApiParameterType.Decimal)]
    [InlineData("decimal", SdkConstants.CustomApiParameterType.Decimal)]
    [InlineData("Microsoft.Xrm.Sdk.Entity", SdkConstants.CustomApiParameterType.Entity)]
    [InlineData("Microsoft.Xrm.Sdk.EntityCollection", SdkConstants.CustomApiParameterType.EntityCollection)]
    [InlineData("Microsoft.Xrm.Sdk.EntityReference", SdkConstants.CustomApiParameterType.EntityReference)]
    [InlineData("Float", SdkConstants.CustomApiParameterType.Float)]
    [InlineData("System.Double", SdkConstants.CustomApiParameterType.Float)]
    [InlineData("double", SdkConstants.CustomApiParameterType.Float)]
    [InlineData("Integer", SdkConstants.CustomApiParameterType.Integer)]
    [InlineData("System.Int32", SdkConstants.CustomApiParameterType.Integer)]
    [InlineData("int", SdkConstants.CustomApiParameterType.Integer)]
    [InlineData("Microsoft.Xrm.Sdk.Money", SdkConstants.CustomApiParameterType.Money)]
    [InlineData("Microsoft.Xrm.Sdk.OptionSetValue", SdkConstants.CustomApiParameterType.Picklist)]
    [InlineData("Picklist", SdkConstants.CustomApiParameterType.Picklist)]
    [InlineData("System.Guid", SdkConstants.CustomApiParameterType.Guid)]
    [InlineData("guid", SdkConstants.CustomApiParameterType.Guid)]
    [InlineData("System.String", SdkConstants.CustomApiParameterType.String)]
    [InlineData("STRING", SdkConstants.CustomApiParameterType.String)]
    public void Each_spelling_resolves_to_its_type(string typeName, int expected)
    {
        Assert.Equal(expected, DataverseRegistration.ResolveCustomApiTypeCode(typeName, isCollection: false));
    }

    // float and Single have no exact Custom API type: the case-insensitive table would otherwise read "float" as Float.
    [Theory]
    [InlineData("float")]
    [InlineData("System.Single")]
    [InlineData("System.Int64")]
    [InlineData("System.String.")]
    public void A_type_with_no_custom_api_equivalent_is_rejected_with_the_supported_list(string typeName)
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => DataverseRegistration.ResolveCustomApiTypeCode(typeName, isCollection: false));

        Assert.Equal(
            $"Custom API parameter type '{typeName}' has no Dataverse Custom API type. " +
            "Supported: Boolean, Integer (int), Decimal, Float (double), DateTime, Guid, String, StringArray (string[]), Money, Picklist (OptionSetValue), EntityReference, Entity, EntityCollection. " +
            "Rebuild the plugin with a current Vela.Plugins, which rejects other types when the step is built.",
            error.Message);
    }

    private static Entity Parameter(string table, string name, int? type, bool? optional = null, string? description = null)
    {
        Entity row = new(table, Guid.NewGuid()) { ["name"] = name, ["uniquename"] = name };
        if (type is { } t)
        {
            row["type"] = new OptionSetValue(t);
        }

        if (optional is { } o)
        {
            row["isoptional"] = o;
        }

        if (description is not null)
        {
            row["description"] = description;
        }

        return row;
    }
}
