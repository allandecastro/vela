using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Vela.Cli;
using Vela.Cli.Tests.TestSupport;
using Xunit;

namespace Vela.Cli.Tests;

/// <summary>
/// Tests for the execution-order (rank) collision advisory: the pure <see cref="RankCollisionDetector"/>,
/// the local/environment projections, and the end-to-end <c>BuildRankCollisionDiagnostics</c> orchestration.
/// </summary>
public sealed class RankCollisionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static RankStep Step(string message, string entity, int stage, int mode, int rank, string label)
        => new(message, entity, stage, mode, rank, label);

    // ---- RankCollisionDetector (pure) --------------------------------------------------------------

    [Fact]
    public void Detect_flags_two_steps_that_share_a_rank_on_the_same_coordinate()
    {
        IReadOnlyList<string> warnings = RankCollisionDetector.Detect(
        [
            Step("Update", "account", 40, 0, 1, "PluginA"),
            Step("Update", "account", 40, 0, 1, "PluginB"),
        ]);

        string warning = Assert.Single(warnings);
        Assert.Contains("rank 1", warning);
        Assert.Contains("Update of account", warning);
        Assert.Contains("PostOpSync", warning);
        Assert.Contains("PluginA", warning);
        Assert.Contains("PluginB", warning);
    }

    [Fact]
    public void Detect_is_silent_when_ranks_differ()
    {
        IReadOnlyList<string> warnings = RankCollisionDetector.Detect(
        [
            Step("Update", "account", 40, 0, 1, "PluginA"),
            Step("Update", "account", 40, 0, 2, "PluginB"),
        ]);

        Assert.Empty(warnings);
    }

    [Fact]
    public void Detect_treats_different_stage_or_mode_as_different_coordinates()
    {
        IReadOnlyList<string> warnings = RankCollisionDetector.Detect(
        [
            Step("Update", "account", 40, 0, 1, "PostSync"),
            Step("Update", "account", 20, 0, 1, "PreSync"),   // different stage
            Step("Update", "account", 40, 1, 1, "PostAsync"), // different mode
        ]);

        Assert.Empty(warnings);
    }

    [Fact]
    public void Detect_collapses_identical_steps_so_the_same_registration_twice_is_not_a_collision()
    {
        IReadOnlyList<string> warnings = RankCollisionDetector.Detect(
        [
            Step("Update", "account", 40, 0, 1, "PluginA"),
            Step("Update", "account", 40, 0, 1, "PluginA"),
        ]);

        Assert.Empty(warnings);
    }

    [Fact]
    public void Detect_reports_the_count_for_three_or_more_colliding_steps()
    {
        IReadOnlyList<string> warnings = RankCollisionDetector.Detect(
        [
            Step("Create", "contact", 20, 0, 3, "A"),
            Step("Create", "contact", 20, 0, 3, "B"),
            Step("Create", "contact", 20, 0, 3, "C"),
        ]);

        string warning = Assert.Single(warnings);
        Assert.Contains("3 steps share rank 3", warning);
    }

    [Fact]
    public void Detect_groups_global_message_steps_with_empty_entity()
    {
        IReadOnlyList<string> warnings = RankCollisionDetector.Detect(
        [
            Step("Associate", "", 40, 0, 1, "A"),
            Step("Associate", "", 40, 0, 1, "B"),
        ]);

        Assert.Single(warnings);
    }

    // ---- ExtractLocalRankSteps ---------------------------------------------------------------------

    private static RegistrationItem LocalStep(string message, string entity, int stage, int mode, int order, bool enabled, string name)
    {
        JsonElement shape = DefinitionNormalizer.BuildStepShape(
            "Zava.Plugins.AccountPlugin", message, entity, "key", name, name, stage, mode, order,
            [], [], [], enabled, string.Empty, string.Empty, null, 0, Json);
        return new RegistrationItem("step", "Zava.Plugins.AccountPlugin", shape);
    }

    [Fact]
    public void ExtractLocalRankSteps_projects_enabled_steps_and_skips_disabled_and_non_steps()
    {
        var apiShape = JsonSerializer.SerializeToElement(new { uniqueName = "zava_DoThing" }, Json);
        var state = new RegistrationState(
            SourceAssemblies: ["Zava.Plugins"],
            SourceAssemblyPayloads: [],
            PackagePayloads: [],
            GeneratedAtUtc: DateTime.UtcNow,
            Items:
            [
                LocalStep("Update", "account", 40, 0, 7, enabled: true, name: "Enabled"),
                LocalStep("Update", "account", 40, 0, 9, enabled: false, name: "Disabled"),
                new RegistrationItem("custom-api", "zava_DoThing", apiShape),
            ],
            Diagnostics: []);

        List<RankStep> steps = DataverseRegistration.ExtractLocalRankSteps(state);

        RankStep only = Assert.Single(steps);
        Assert.Equal("Update", only.Message);
        Assert.Equal("account", only.EntityLogicalName);
        Assert.Equal(40, only.Stage);
        Assert.Equal(7, only.Rank);
        Assert.Contains("Enabled", only.Label);
    }

    // ---- GetEnvironmentRankSteps -------------------------------------------------------------------

    private static Entity EnvStep(Guid handler, string message, string entity, int stage, int mode, int rank, string name)
    {
        var e = new Entity("sdkmessageprocessingstep", Guid.NewGuid())
        {
            ["eventhandler"] = new EntityReference("plugintype", handler),
            ["stage"] = new OptionSetValue(stage),
            ["mode"] = new OptionSetValue(mode),
            ["rank"] = rank,
            ["name"] = name,
        };
        e["msg.name"] = new AliasedValue("sdkmessage", "name", message);
        e["filter.primaryobjecttypecode"] = new AliasedValue("sdkmessagefilter", "primaryobjecttypecode", entity);
        return e;
    }

    [Fact]
    public void GetEnvironmentRankSteps_excludes_our_plugin_types_and_maps_the_rest()
    {
        Guid ours = Guid.NewGuid();
        Guid other = Guid.NewGuid();
        var service = new FakeOrgService
        {
            // The entity-scoped read returns the account-bound steps; the filter-less supplement (sdkmessagefilterid
            // Null) returns nothing here.
            OnRetrieveMultiple = q => q.Criteria.Conditions.Any(c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null)
                ? new EntityCollection()
                : FakeOrgService.Collection(
                    EnvStep(ours, "Update", "account", 40, 0, 1, "OurStep"),
                    EnvStep(other, "Update", "account", 40, 0, 1, "OtherStep")),
        };

        List<RankStep> steps = DataverseRegistration.GetEnvironmentRankSteps(
            service, ["Update"], new HashSet<Guid> { ours }, ["account"], hasGlobalCoordinate: false);

        RankStep only = Assert.Single(steps);
        Assert.Equal("OtherStep", only.Label);
        Assert.Equal(1, only.Rank);
    }

    [Fact]
    public void GetEnvironmentRankSteps_returns_empty_without_querying_when_no_messages()
    {
        var service = new FakeOrgService();
        List<RankStep> steps = DataverseRegistration.GetEnvironmentRankSteps(service, [], new HashSet<Guid>(), [], hasGlobalCoordinate: false);

        Assert.Empty(steps);
        Assert.Empty(service.Queries);
    }

    // ---- GetEnvironmentRankSteps query SHAPE (row-scoping optimization) ----------------------------

    private static LinkEntity FilterLink(QueryExpression query)
        => query.LinkEntities.Single(l => l.LinkToEntityName == "sdkmessagefilter");

    [Fact]
    public void GetEnvironmentRankSteps_scopes_the_filter_link_to_touched_entities_when_no_global_coordinate()
    {
        var service = new FakeOrgService();

        DataverseRegistration.GetEnvironmentRankSteps(
            service, ["Update", "Create"], new HashSet<Guid>(), ["account", "contact"], hasGlobalCoordinate: false);

        // Two queries in the entity-scoped path: the entity-bound read, plus a supplement for filter-less global
        // steps (which the Inner join drops) that also collide with the touched entity coordinates (#305).
        Assert.Equal(2, service.Queries.Count);

        QueryExpression entityScoped = service.Queries[0];
        LinkEntity filterLink = FilterLink(entityScoped);
        Assert.Equal(JoinOperator.Inner, filterLink.JoinOperator);
        ConditionExpression condition = Assert.Single(
            filterLink.LinkCriteria.Conditions,
            c => c.AttributeName == "primaryobjecttypecode");
        Assert.Equal(ConditionOperator.In, condition.Operator);
        Assert.Equal(new object[] { "account", "contact" }, condition.Values);

        // The supplement reads steps with no sdkmessagefilter (filter-less globals).
        QueryExpression global = service.Queries[1];
        Assert.Single(global.Criteria.Conditions, c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null);
    }

    [Fact]
    public void GetEnvironmentRankSteps_keeps_leftouter_unrestricted_when_a_global_coordinate_is_present()
    {
        var service = new FakeOrgService();

        DataverseRegistration.GetEnvironmentRankSteps(
            service, ["Update"], new HashSet<Guid>(), ["account"], hasGlobalCoordinate: true);

        QueryExpression query = Assert.Single(service.Queries);
        LinkEntity filterLink = FilterLink(query);

        Assert.Equal(JoinOperator.LeftOuter, filterLink.JoinOperator);
        Assert.DoesNotContain(filterLink.LinkCriteria.Conditions, c => c.AttributeName == "primaryobjecttypecode");
    }

    [Fact]
    public void GetEnvironmentRankSteps_keeps_leftouter_unrestricted_when_no_touched_entities()
    {
        var service = new FakeOrgService();

        DataverseRegistration.GetEnvironmentRankSteps(
            service, ["Update"], new HashSet<Guid>(), [], hasGlobalCoordinate: false);

        QueryExpression query = Assert.Single(service.Queries);
        LinkEntity filterLink = FilterLink(query);

        Assert.Equal(JoinOperator.LeftOuter, filterLink.JoinOperator);
        Assert.DoesNotContain(filterLink.LinkCriteria.Conditions, c => c.AttributeName == "primaryobjecttypecode");
    }

    // ---- BuildRankCollisionDiagnostics (orchestration) ---------------------------------------------

    [Fact]
    public void BuildRankCollisionDiagnostics_warns_when_a_local_step_collides_with_a_foreign_env_step()
    {
        Guid other = Guid.NewGuid();
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = _ => FakeOrgService.Collection(
                EnvStep(other, "Update", "account", 40, 0, 1, "ForeignStep")),
        };

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 1, "LocalStep")],
            new HashSet<Guid>());

        string warning = Assert.Single(warnings);
        Assert.Contains("ForeignStep", warning);
        Assert.Contains("LocalStep", warning);
    }

    [Fact]
    public void BuildRankCollisionDiagnostics_warns_when_a_global_env_step_collides_with_an_entity_bound_local_step()   // #305
    {
        Guid other = Guid.NewGuid();
        // A filter-less foreign step (empty entity) fires for every entity on Update, so it collides with the local
        // account step at the same stage/mode/rank even though its coordinate is global. It is read by the filter-less
        // supplement query and projected onto the touched account coordinate.
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = q => q.Criteria.Conditions.Any(c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null)
                ? FakeOrgService.Collection(EnvStep(other, "Update", "", 40, 0, 1, "GlobalForeignStep"))
                : new EntityCollection(),
        };

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 1, "LocalAccountStep")],
            new HashSet<Guid>());

        string warning = Assert.Single(warnings);
        Assert.Contains("GlobalForeignStep", warning);
        Assert.Contains("LocalAccountStep", warning);
        Assert.Contains("of account", warning);
    }

    // #720: a step registered with no table filter runs on every table; its label says so, so the warning does not
    // read as naming an unrelated table.
    [Fact]
    public void A_step_with_no_table_filter_is_labelled_as_running_on_every_table()
    {
        Guid other = Guid.NewGuid();
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = q => q.Criteria.Conditions.Any(c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null)
                ? FakeOrgService.Collection(EnvStep(other, "Create", "", 10, 0, 1, "Microsoft.Validation: Create of solutioncomponent"))
                : new EntityCollection(),
        };

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Create", "account", 10, 0, 1, "AccountPlugin - PreValSync")],
            new HashSet<Guid>());

        Assert.Equal(
            "Execution-order collision: 2 steps share rank 1 on Create of account at PreValSync. Their execution order is " +
            "undefined. Steps: AccountPlugin - PreValSync; Microsoft.Validation: Create of solutioncomponent (every table: " +
            "no table filter). Yours: AccountPlugin - PreValSync. If its order relative to the other steps " +
            "matters, give it a WithExecutionOrder(...) value no other step uses here.",
            Assert.Single(warnings));
    }

    // #720: when every colliding step is the deployment's own, the fix is the usual one.
    [Fact]
    public void A_collision_between_your_own_steps_asks_for_distinct_execution_orders()
    {
        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            new FakeOrgService(),
            [Step("Update", "account", 40, 0, 1, "LocalA"), Step("Update", "account", 40, 0, 1, "LocalB")],
            new HashSet<Guid>());

        Assert.Equal(
            "Execution-order collision: 2 steps share rank 1 on Update of account at PostOpSync. Their execution order is " +
            "undefined; give them distinct WithExecutionOrder(...) values. Steps: LocalA; LocalB.",
            Assert.Single(warnings));
    }

    // #720 review: several of the deployment's steps sharing the rank with a step from elsewhere.
    [Fact]
    public void Several_of_your_steps_colliding_with_another_step_are_all_named()
    {
        Guid other = Guid.NewGuid();
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = _ => FakeOrgService.Collection(EnvStep(other, "Update", "account", 40, 0, 1, "ForeignStep")),
        };

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 1, "LocalA"), Step("Update", "account", 40, 0, 1, "LocalB")],
            new HashSet<Guid>());

        Assert.Equal(
            "Execution-order collision: 3 steps share rank 1 on Update of account at PostOpSync. Their execution order is " +
            "undefined. Steps: ForeignStep; LocalA; LocalB. Yours: LocalA; LocalB. If their order relative to the other " +
            "steps matters, give them WithExecutionOrder(...) values no other step uses here.",
            Assert.Single(warnings));
    }

    // #720 review: a live step of another plugin type with the same name as the deployment's is a second registration
    // that runs too; it is not collapsed into the deployment's step.
    [Fact]
    public void A_live_step_of_another_plugin_type_with_the_same_name_is_still_a_collision()
    {
        Guid other = Guid.NewGuid();
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = _ => FakeOrgService.Collection(EnvStep(other, "Update", "account", 40, 0, 1, "X")),
        };

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 1, "X")],
            new HashSet<Guid>());

        Assert.Contains("2 steps share rank 1", Assert.Single(warnings));
    }

    // #720: two steps the deployment does not own sharing a rank on a coordinate it touches are not its to order.
    [Fact]
    public void A_collision_between_steps_you_do_not_own_is_not_reported()
    {
        Guid other = Guid.NewGuid();
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = _ => FakeOrgService.Collection(
                EnvStep(other, "Update", "account", 40, 0, 1, "ForeignA"),
                EnvStep(other, "Update", "account", 40, 0, 1, "ForeignB")),
        };

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 2, "LocalStep")],
            new HashSet<Guid>());

        Assert.Empty(warnings);
    }

    [Fact]
    public void BuildRankCollisionDiagnostics_stays_silent_for_untouched_coordinates()
    {
        Guid other = Guid.NewGuid();
        // Two foreign steps collide on a coordinate the deployment does not touch (different stage) -> silent.
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = _ => FakeOrgService.Collection(
                EnvStep(other, "Update", "account", 20, 0, 1, "ForeignA"),
                EnvStep(other, "Update", "account", 20, 0, 1, "ForeignB")),
        };

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 1, "LocalStep")],
            new HashSet<Guid>());

        Assert.Empty(warnings);
    }

    [Fact]
    public void BuildRankCollisionDiagnostics_returns_empty_when_nothing_local()
    {
        var service = new FakeOrgService();
        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service, [], new HashSet<Guid>());

        Assert.Empty(warnings);
        Assert.Empty(service.Queries);
    }

    [Fact]
    public void BuildRankCollisionDiagnostics_scopes_the_env_read_to_touched_entities_when_all_local_steps_are_entity_bound()
    {
        var service = new FakeOrgService();

        DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 1, "A"), Step("Create", "contact", 20, 0, 1, "B")],
            new HashSet<Guid>());

        // Entity-scoped path: the entity-bound read (Inner join to the touched entities) plus the filter-less
        // supplement for global steps that also collide there (#305).
        Assert.Equal(2, service.Queries.Count);
        QueryExpression query = service.Queries[0];
        LinkEntity filterLink = FilterLink(query);

        Assert.Equal(JoinOperator.Inner, filterLink.JoinOperator);
        ConditionExpression condition = Assert.Single(
            filterLink.LinkCriteria.Conditions,
            c => c.AttributeName == "primaryobjecttypecode");
        Assert.Equal(ConditionOperator.In, condition.Operator);
        Assert.Equal(new[] { "account", "contact" }, condition.Values.Cast<string>().OrderBy(x => x));
        Assert.Single(service.Queries[1].Criteria.Conditions, c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null);
    }

    [Fact]
    public void BuildRankCollisionDiagnostics_keeps_unrestricted_read_when_a_global_coordinate_is_present()
    {
        var service = new FakeOrgService();

        // "Associate" is a global message (no primary entity), so scoping by entity would be lossy: keep LeftOuter.
        DataverseRegistration.BuildRankCollisionDiagnostics(
            service,
            [Step("Update", "account", 40, 0, 1, "A"), Step("Associate", "", 40, 0, 1, "B")],
            new HashSet<Guid>());

        QueryExpression query = Assert.Single(service.Queries);
        LinkEntity filterLink = FilterLink(query);

        Assert.Equal(JoinOperator.LeftOuter, filterLink.JoinOperator);
        Assert.DoesNotContain(filterLink.LinkCriteria.Conditions, c => c.AttributeName == "primaryobjecttypecode");
    }

    // ---- vela#804: hidden platform steps and managed solutions ------------------------------------

    // A hidden step (ishidden) is the platform's own: live, RetrieveMultiple on account has three at stages 10/20/40,
    // rank 1, which collided with any step of ours at the default rank.
    [Fact]
    public void GetEnvironmentRankSteps_skips_hidden_steps_and_reads_managed()
    {
        Entity hidden = EnvStep(Guid.NewGuid(), "Update", "account", 40, 0, 1, "Platform");
        hidden["ishidden"] = new BooleanManagedProperty(true);
        Entity managed = EnvStep(Guid.NewGuid(), "Update", "account", 40, 0, 1, "ActivityAnalysis");
        managed["ishidden"] = new BooleanManagedProperty(false);
        managed["ismanaged"] = true;
        Entity unmanaged = EnvStep(Guid.NewGuid(), "Update", "account", 40, 0, 1, "Contoso");
        unmanaged["ismanaged"] = false;
        // An unmanaged step of a managed assembly (ActivityFeeds on Create of account, seen live) counts as managed.
        Entity managedAssembly = EnvStep(Guid.NewGuid(), "Update", "account", 40, 0, 1, "ActivityFeeds");
        managedAssembly["ismanaged"] = false;
        managedAssembly["asm.ismanaged"] = new AliasedValue("pluginassembly", "ismanaged", true);
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = q => q.Criteria.Conditions.Any(c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null)
                ? new EntityCollection()
                : FakeOrgService.Collection(hidden, managed, unmanaged, managedAssembly),
        };

        List<RankStep> steps = DataverseRegistration.GetEnvironmentRankSteps(service, ["Update"], new HashSet<Guid>(), ["account"], hasGlobalCoordinate: false);

        Assert.Equal(new[] { "ActivityAnalysis:True", "ActivityFeeds:True", "Contoso:False" }, steps.Select(s => $"{s.Label}:{s.Managed}").OrderBy(x => x, StringComparer.Ordinal));
        Assert.Contains("ishidden", service.Queries[0].ColumnSet.Columns);
        Assert.Contains("ismanaged", service.Queries[0].ColumnSet.Columns);
        LinkEntity assembly = service.Queries[0].LinkEntities.Single(l => l.LinkToEntityName == "plugintype").LinkEntities.Single();
        Assert.Equal(("pluginassembly", "asm"), (assembly.LinkToEntityName, assembly.EntityAlias));
    }

    [Fact]
    public void A_collision_only_with_managed_steps_is_info_not_a_warning()
    {
        RankStep ours = new("Update", "account", 40, 0, 1, "Zava.Stamp", Ours: true);
        List<string> info = [];

        IReadOnlyList<string> warnings = RankCollisionDetector.Detect([ours, new("Update", "account", 40, 0, 1, "ActivityAnalysis", Managed: true), new("Update", "account", 40, 0, 1, "Segment", Managed: true)], oursOnly: true, info);

        Assert.Empty(warnings);
        string line = Assert.Single(info);
        Assert.Contains("share rank 1 on Update of account", line);
        Assert.Contains("Yours: Zava.Stamp.", line);
        Assert.EndsWith("Every other step here is managed (the step or its plugin assembly), so only yours can move.", line);
    }

    // An unmanaged step can be reordered (customer code), and two steps of ours are ours to order: both stay warnings.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void A_collision_with_an_unmanaged_step_or_between_our_steps_stays_a_warning(bool otherManaged, bool secondOurs)
    {
        List<RankStep> steps =
        [
            new("Update", "account", 40, 0, 1, "Zava.Stamp", Ours: true),
            new("Update", "account", 40, 0, 1, "Other", Ours: secondOurs, Managed: otherManaged),
            new("Update", "account", 40, 0, 1, "ActivityAnalysis", Managed: true),
        ];
        List<string> info = [];

        IReadOnlyList<string> warnings = RankCollisionDetector.Detect(steps, oursOnly: true, info);

        Assert.Single(warnings);
        Assert.Empty(info);
    }

    // Without an info list (the default), every collision is a warning, as before.
    [Fact]
    public void Without_an_info_list_a_managed_collision_is_still_a_warning()
    {
        Assert.Single(RankCollisionDetector.Detect([new("Update", "account", 40, 0, 1, "Zava.Stamp", Ours: true), new("Update", "account", 40, 0, 1, "ActivityAnalysis", Managed: true)], oursOnly: true));
    }

    // End to end through the live read: the managed collision lands in the state's info, the hidden one nowhere.
    [Fact]
    public void BuildRankCollisionDiagnostics_routes_managed_collisions_to_info_and_ignores_hidden_steps()
    {
        Entity hidden = EnvStep(Guid.NewGuid(), "RetrieveMultiple", "account", 20, 0, 1, "Platform");
        hidden["ishidden"] = new BooleanManagedProperty(true);
        Entity managed = EnvStep(Guid.NewGuid(), "Update", "account", 40, 0, 1, "ActivityAnalysis");
        managed["ismanaged"] = true;
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = q => q.Criteria.Conditions.Any(c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null)
                ? new EntityCollection()
                : FakeOrgService.Collection(hidden, managed),
        };
        List<string> info = [];

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(
            service, [new("Update", "account", 40, 0, 1, "Zava.Stamp"), new("RetrieveMultiple", "account", 20, 0, 1, "Zava.Filter")], new HashSet<Guid>(), info);

        Assert.Empty(warnings);
        Assert.Contains("ActivityAnalysis", Assert.Single(info));
    }

    // Review of #805: a webhook / Service Bus step carries the platform's relay plugin type, whose assembly
    // (Microsoft.Crm.ServiceBus) is managed: that must not make a customer's unmanaged webhook step "managed".
    [Fact]
    public void An_unmanaged_service_endpoint_step_is_not_managed_through_the_relay_assembly()
    {
        Entity webhook = EnvStep(Guid.NewGuid(), "Update", "account", 40, 0, 1, "Customer webhook");
        webhook["eventhandler"] = new EntityReference("serviceendpoint", Guid.NewGuid());
        webhook["ismanaged"] = false;
        webhook["asm.ismanaged"] = new AliasedValue("pluginassembly", "ismanaged", true);
        var service = new FakeOrgService
        {
            OnRetrieveMultiple = q => q.Criteria.Conditions.Any(c => c.AttributeName == "sdkmessagefilterid" && c.Operator == ConditionOperator.Null)
                ? new EntityCollection()
                : FakeOrgService.Collection(webhook),
        };
        List<string> info = [];

        IReadOnlyList<string> warnings = DataverseRegistration.BuildRankCollisionDiagnostics(service, [new("Update", "account", 40, 0, 1, "Zava.Stamp")], new HashSet<Guid>(), info);

        Assert.Contains("Customer webhook", Assert.Single(warnings));
        Assert.Empty(info);
    }

    // Review of #805: the real query against the stateful fake (rows joined like the platform, plugintype ->
    // pluginassembly nested), through ReadDataverseState: the managed collision lands in the state's Info, the
    // unmanaged one in its Diagnostics, the hidden step nowhere.
    [Fact]
    public void ReadDataverseState_reports_managed_collisions_as_info_and_unmanaged_ones_as_warnings()
    {
        StatefulOrgService org = new();
        org.SeedMessage("Update", "account");
        org.SeedMessage("Create", "account");
        org.SeedMessage("Delete", "account");
        Guid Assembly(string name, bool managed) => org.Create(new Entity("pluginassembly") { ["name"] = name, ["ismanaged"] = managed });
        Guid Type(Guid assembly, string name) => org.Create(new Entity("plugintype") { ["typename"] = name, ["pluginassemblyid"] = new EntityReference("pluginassembly", assembly) });
        Guid microsoft = Type(Assembly("ActivityFeeds.Plugins", managed: true), "ActivityFeeds.Plugins.OpportunityCreate");
        Guid contoso = Type(Assembly("Contoso.Plugins", managed: false), "Contoso.Plugins.Audit");
        Guid platform = Type(Assembly("Microsoft.Crm.Platform", managed: true), "Microsoft.Crm.Platform.Core");
        void Step(string message, Guid type, string name, bool hidden = false)
        {
            Entity filter = org.Rows("sdkmessagefilter").Single(f => org.Rows("sdkmessage").Single(m => m.Id == f.GetAttributeValue<EntityReference>("sdkmessageid").Id).GetAttributeValue<string>("name") == message);
            org.Create(new Entity("sdkmessageprocessingstep")
            {
                ["name"] = name,
                ["sdkmessageid"] = filter.GetAttributeValue<EntityReference>("sdkmessageid"),
                ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", filter.Id),
                ["plugintypeid"] = new EntityReference("plugintype", type),
                ["eventhandler"] = new EntityReference("plugintype", type),
                ["stage"] = new OptionSetValue(40),
                ["mode"] = new OptionSetValue(0),
                ["rank"] = 1,
                ["statecode"] = new OptionSetValue(0),
                ["ismanaged"] = false, // unmanaged step of a managed assembly, as ActivityFeeds live
                ["ishidden"] = new BooleanManagedProperty(hidden),
            });
        }

        Step("Create", microsoft, "ActivityFeeds on Create");
        Step("Update", contoso, "Contoso audit on Update");
        Step("Delete", platform, "Platform on Delete", hidden: true);
        List<RankStep> local = [new("Create", "account", 40, 0, 1, "Zava.OnCreate"), new("Update", "account", 40, 0, 1, "Zava.OnUpdate"), new("Delete", "account", 40, 0, 1, "Zava.OnDelete")];

        RegistrationState state = DataverseRegistration.ReadDataverseState(org, ["Zava.Plugins"], new SharedOptions([], null, null, null, null, null, null, null, false, false, false, false), new JsonSerializerOptions(JsonSerializerDefaults.Web), local);

        Assert.Contains("Contoso audit on Update", Assert.Single(state.Diagnostics));
        string managedLine = Assert.Single(state.Info!, i => i.Contains("Execution-order collision", StringComparison.Ordinal));
        Assert.Contains("ActivityFeeds on Create", managedLine);
        Assert.DoesNotContain(state.Diagnostics.Concat(state.Info!), line => line.Contains("Platform on Delete", StringComparison.Ordinal));
    }
}
