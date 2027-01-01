using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Vela.Constants;
using Vela.Manifest;
using Vela.Plugin;
using Vela.Steps;
using Vela.Testing.Security;
using Xunit;

namespace Vela.Testing.Tests
{
    // Mutation-survivor kills for the in-memory plugin pipeline (PluginPipeline.Stages.cs / .Execution.cs, issue #682):
    // the stage-30 context of a single and a bulk request, the PreValidation shared variables of a bulk request's row,
    // the ParentContext chain of a plugin-issued CreateMultiple and Upsert, the primary entity of a request whose
    // Target names no table, the step rows, an asynchronous step's identity after a SYSTEM write, a step impersonating
    // SYSTEM, and a hand-declared asynchronous PreValidation step. Each test asserts what a handler observes.
    public sealed class PluginPipelineContextMutationTests
    {
        private static readonly Guid Alice = new Guid("a11ce000-0000-0000-0000-000000000682");
        private static readonly Guid Bob = new Guid("b0b00000-0000-0000-0000-000000000682");
        private static readonly Guid SalesBu = new Guid("b0000000-0000-0000-0000-0000000006b1");

        public PluginPipelineContextMutationTests()
        {
            PmRecorder.Reset();
        }

        // ---- The stage-30 context (PluginPipeline.Stages.cs, FireBatchStage) ----------------------------------------

        // A single Update's main operation is on its record; an UpdateMultiple's is on no single record, as its own
        // bulk steps and stage contexts are.
        [Fact]
        public void The_stage_30_context_names_the_record_of_an_Update_and_none_of_an_UpdateMultiple()
        {
            Guid first = Guid.NewGuid();
            Guid second = Guid.NewGuid();
            PluginPipeline pipeline = PluginPipeline.Empty().Register<PcUpdateStages>()
                .Seed(new FakeAccount { Id = first, Name = "One" }, new FakeAccount { Id = second, Name = "Two" });

            pipeline.Service.Update(new FakeAccount { Id = first, Name = "Single" });

            IPluginExecutionContext single = PmRecorder.One("update-pre").PluginExecutionContext;
            Assert.Equal("Update/30", Describe(single.ParentContext));
            Assert.Equal(first, single.ParentContext.PrimaryEntityId);

            PmRecorder.Reset();
            EntityCollection targets = new EntityCollection { EntityName = "account" };
            targets.Entities.Add(new FakeAccount { Id = first, Name = "Bulk one" });
            targets.Entities.Add(new FakeAccount { Id = second, Name = "Bulk two" });
            pipeline.Service.Execute(new UpdateMultipleRequest { Targets = targets });

            IPluginExecutionContext bulk = PmRecorder.One("update-multiple-post").PluginExecutionContext;
            Assert.Equal("UpdateMultiple/30", Describe(bulk.ParentContext));
            Assert.Equal(Guid.Empty, bulk.ParentContext.PrimaryEntityId);
        }

        // ---- A bulk request's rows (FireBatchStage, BulkStageContext) ----------------------------------------------

        // Under a CreateMultiple, each row's Create steps at PreValidation share that row's collection: the second step
        // sees what the first one set (keys set there are not seen at PreOperation, verified live).
        [Fact]
        public void A_rows_PreValidation_steps_under_a_CreateMultiple_share_the_rows_shared_variables()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<PcRowPreValidationPair>();
            EntityCollection targets = new EntityCollection { EntityName = "account" };
            targets.Entities.Add(new FakeAccount { Name = "first" });
            targets.Entities.Add(new FakeAccount { Name = "second" });

            pipeline.Service.Execute(new CreateMultipleRequest { Targets = targets });

            Assert.Equal(new[] { "first", "second" }, PmRecorder.Seen.Where(s => s.Tag == "row-preval-second")
                .Select(s => (string)s.Context.PluginExecutionContext.SharedVariables["row"]).ToArray());
        }

        // A CreateMultiple a plugin issues: a row's PreValidation step has the CreateMultiple/10 context, under the
        // issuing plugin's context (the task's Create/40, under the task's Create/30); a row's PreOperation step has
        // CreateMultiple/20, under the CreateMultiple/30 main operation, itself under the issuing plugin's context.
        [Fact]
        public void A_plugin_issued_CreateMultiple_chains_its_row_contexts_up_to_the_issuing_plugin()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<PmCreateMultipleOnTaskCreate>().Register<PcAccountCreateChain>();

            pipeline.Service.Create(new FakeTask { Subject = "Issue" });

            Assert.Equal(
                new[] { "CreateMultiple/10 > Create/40 > Create/30", "CreateMultiple/10 > Create/40 > Create/30" },
                PmRecorder.Seen.Where(s => s.Tag == "chain-10").Select(s => Chain(s.Context.PluginExecutionContext)).ToArray());
            Assert.Equal(
                new[] { "CreateMultiple/20 > CreateMultiple/30 > Create/40 > Create/30", "CreateMultiple/20 > CreateMultiple/30 > Create/40 > Create/30" },
                PmRecorder.Seen.Where(s => s.Tag == "chain-20").Select(s => Chain(s.Context.PluginExecutionContext)).ToArray());
            Assert.All(PmRecorder.Seen, s => Assert.Equal("task", Root(s.Context.PluginExecutionContext).PrimaryEntityName));
        }

        // ---- The stage-30 context of an Upsert's inner Create (MainStageContext) ----------------------------------

        // An Upsert a plugin issues: the inner Create's main operation is under the Upsert's, itself under the issuing
        // plugin's context (the task's Create/40, under the task's Create/30).
        [Fact]
        public void A_plugin_issued_Upsert_chains_the_inner_Create_through_the_Upsert_main_operation()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<PcUpsertAccountOnTaskCreate>().Register<PcAccountCreateChain>();

            pipeline.Service.Create(new FakeTask { Subject = "Issue" });

            Assert.Equal("Create/30 > Upsert/30 > Create/40 > Create/30", Chain(PmRecorder.One("chain-20").PluginExecutionContext));
            Assert.Equal("task", Root(PmRecorder.One("chain-20").PluginExecutionContext).PrimaryEntityName);
            Assert.Single(pipeline.GetAll("account"));
        }

        // ---- Dispatch -------------------------------------------------------------------------------------------

        // A request whose Target names no table resolves no primary entity: the step sees its own table, so a plugin
        // matching its step on PrimaryEntityName still finds it.
        [Fact]
        public void A_request_whose_Target_names_no_table_gives_the_step_its_own_table()
        {
            Guid id = Guid.NewGuid();
            PluginPipeline pipeline = PluginPipeline.Empty().Register<PcRawSteps>();
            OrganizationRequest request = new OrganizationRequest(PcRawSteps.Message);
            request["Target"] = new EntityReference { Id = id };

            pipeline.Service.Execute(request);

            IPluginExecutionContext ctx = PmRecorder.One("unnamed-target").PluginExecutionContext;
            Assert.Equal("account", ctx.PrimaryEntityName);
            Assert.Equal(id, ctx.PrimaryEntityId);
        }

        // ---- Step rows (SeedStepRow, StepName) --------------------------------------------------------------------

        // A stage-30 step is named "MainOp", as vela apply names it (DefinitionNormalizer).
        [Fact]
        public void A_main_operation_step_row_is_named_MainOp()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<PcRawSteps>();

            string[] names = pipeline.GetAll("sdkmessageprocessingstep").Select(row => row.GetAttributeValue<string>("name")).ToArray();

            Assert.Contains($"{typeof(PcRawSteps).FullName} - MainOpSync: Create of account", names);
        }

        // A step row the test seeded before registering the plugin is kept as seeded, not replaced.
        [Fact]
        public void A_step_row_seeded_before_the_registration_is_kept()
        {
            string name = $"{typeof(PcRawSteps).FullName} - MainOpSync: Create of account";
            Guid id = DeterministicGuid.From("sdkmessageprocessingstep", name);
            PluginPipeline pipeline = PluginPipeline.Empty()
                .Seed(new Entity("sdkmessageprocessingstep", id) { ["name"] = name, ["description"] = "seeded by the test" })
                .Register<PcRawSteps>();

            Entity row = Assert.Single(pipeline.GetAll("sdkmessageprocessingstep"), r => r.Id == id);

            Assert.Equal("seeded by the test", row.GetAttributeValue<string>("description"));
        }

        // ---- Identity (PluginPipeline.Execution.cs) ---------------------------------------------------------------

        // A write through ctx.SystemService queues an async step: it runs as SYSTEM, with the business unit the
        // synchronous step of the same write has. This is the harness model (SYSTEM is not a registered user of its
        // security model, so it keeps the caller's business unit), not verified live.
        [Fact]
        public void An_async_step_queued_by_a_SYSTEM_write_has_the_business_unit_of_its_synchronous_sibling()
        {
            PluginPipeline pipeline = SecuredPipeline().Register<PmSystemTaskCreator>().Register<PmTaskIdentity>();

            pipeline.Service.Create(new FakeAccount { Name = "Zava" });

            IPluginExecutionContext sync = PmRecorder.One("task-sync").PluginExecutionContext;
            IPluginExecutionContext async = PmRecorder.One("task-async").PluginExecutionContext;
            Assert.Empty(pipeline.AsyncStepFailures);
            Assert.Equal(SalesBu, sync.BusinessUnitId);
            Assert.Equal(sync.UserId, async.UserId);
            Assert.Equal(sync.BusinessUnitId, async.BusinessUnitId);
        }

        // A step impersonating SYSTEM runs as SYSTEM with the caller's business unit, as a step a SYSTEM write
        // triggers does. The harness model (SYSTEM has no registration of its own to take one from), not verified
        // live.
        [Fact]
        public void A_step_impersonating_SYSTEM_keeps_the_callers_business_unit()
        {
            PluginPipeline pipeline = SecuredPipeline().Register<PcImpersonatesSystem>();

            pipeline.Service.Create(new FakeAccount { Name = "Zava" });

            IPluginExecutionContext ctx = PmRecorder.One("as-system").PluginExecutionContext;
            Assert.Equal(PluginPipeline.SystemUserId, ctx.UserId);
            Assert.Equal(SalesBu, ctx.BusinessUnitId);
            Assert.Equal(Alice, ctx.InitiatingUserId);
        }

        // A hand-declared asynchronous PreValidation step (the fluent builder never produces one) runs from the async
        // queue, outside any operation and transaction, without failing.
        [Fact]
        public void A_hand_declared_async_PreValidation_step_runs_outside_any_operation_without_failing()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<PcRawSteps>();

            pipeline.Service.Create(new FakeAccount { Name = "Zava" });

            Assert.Empty(pipeline.AsyncStepFailures);
            IPluginExecutionContext ctx = PmRecorder.One("async-preval").PluginExecutionContext;
            Assert.Equal((int)PluginStages.PreValidation, ctx.Stage);
            Assert.False(ctx.IsInTransaction);
        }

        // The initiating user stays the outermost caller through two nested calls of steps impersonating another user:
        // Alice creates an account, a step impersonating Bob creates a task, and the task's step creates a note.
        [Fact]
        public void The_initiating_user_stays_the_outermost_caller_through_nested_impersonated_calls()
        {
            PluginPipeline pipeline = PluginPipeline.Empty()
                .WithCurrentUser(Alice)
                .WithSecurity(s => s
                    .BusinessUnit(SalesBu)
                    .Role("all", r => r
                        .Grant("account", AccessLevel.Organization, Privilege.Create, Privilege.Read)
                        .Grant("task", AccessLevel.Organization, Privilege.Create, Privilege.Read)
                        .Grant("annotation", AccessLevel.Organization, Privilege.Create, Privilege.Read))
                    .User(Alice, SalesBu, "all")
                    .User(Bob, SalesBu, "all"))
                .Register<PcTaskCreatorAsBob>().Register<PmNoteOnTaskViaService>().Register<PmNoteIdentity>();

            pipeline.Service.Create(new FakeAccount { Name = "Zava" });

            Assert.Empty(pipeline.AsyncStepFailures);
            IPluginExecutionContext note = PmRecorder.One("note").PluginExecutionContext;
            Assert.Equal(Bob, note.UserId);
            Assert.Equal(Alice, note.InitiatingUserId);
        }

        internal static Guid BobId => Bob;

        private static string Describe(IPluginExecutionContext context) => $"{context.MessageName}/{context.Stage}";

        // The ParentContext chain above a context, as "Message/Stage > ...".
        private static string Chain(IPluginExecutionContext context)
        {
            List<string> parts = new List<string>();
            for (IPluginExecutionContext? up = context.ParentContext; up != null; up = up.ParentContext)
            {
                parts.Add(Describe(up));
            }

            return string.Join(" > ", parts);
        }

        private static IPluginExecutionContext Root(IPluginExecutionContext context)
        {
            IPluginExecutionContext root = context;
            while (root.ParentContext != null)
            {
                root = root.ParentContext;
            }

            return root;
        }

        private static PluginPipeline SecuredPipeline() => PluginPipeline.Empty()
            .WithCurrentUser(Alice)
            .WithSecurity(s => s
                .BusinessUnit(SalesBu)
                .Role("all", r => r
                    .Grant("account", AccessLevel.Organization, Privilege.Create, Privilege.Read)
                    .Grant("task", AccessLevel.Organization, Privilege.Create, Privilege.Read))
                .User(Alice, SalesBu, "all"));
    }

    public sealed class PcUpdateStages : EntityPluginBase<FakeAccount>
    {
        public PcUpdateStages(string u, string s) : base(u, s) { }

        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnUpdate().PreOperation().Sync().FilterOn(a => a.Name).Handle(ctx =>
            {
                // A row of the UpdateMultiple fires this step too; only the single Update is recorded.
                if (ctx.PluginExecutionContext.ParentContext.MessageName == "Update")
                {
                    PmRecorder.Add("update-pre", ctx);
                }
            });
            RegisterStep().OnUpdateMultiple().PostOperation().Sync().FilterOn(a => a.Name).Handle(ctx =>
            {
                if (ctx.PluginExecutionContext.ParentContext.MessageName == "UpdateMultiple")
                {
                    PmRecorder.Add("update-multiple-post", ctx);
                }
            });
        }
    }

    // Two Create PreValidation steps: the first stores its row's name in the shared variables, the second records them.
    public sealed class PcRowPreValidationPair : EntityPluginBase<FakeAccount>
    {
        public PcRowPreValidationPair(string u, string s) : base(u, s) { }

        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnCreate().PreValidation().Sync().FilterOn(a => a.Name).WithExecutionOrder(1).WithStepKey("pc-row-first")
                .Handle(ctx => ctx.PluginExecutionContext.SharedVariables["row"] = ((Entity)ctx.PluginExecutionContext.InputParameters["Target"]).GetAttributeValue<string>("name"));
            RegisterStep().OnCreate().PreValidation().Sync().FilterOn(a => a.Name).WithExecutionOrder(2).WithStepKey("pc-row-second")
                .Handle(ctx => PmRecorder.Add("row-preval-second", ctx));
        }
    }

    public sealed class PcAccountCreateChain : EntityPluginBase<FakeAccount>
    {
        public PcAccountCreateChain(string u, string s) : base(u, s) { }

        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnCreate().PreValidation().Sync().FilterOn(a => a.Name).Handle(ctx => PmRecorder.Add("chain-10", ctx));
            RegisterStep().OnCreate().PreOperation().Sync().FilterOn(a => a.Name).Handle(ctx => PmRecorder.Add("chain-20", ctx));
        }
    }

    // On a task create, upserts a new account by id (no match: the Upsert's main operation is a Create).
    public sealed class PcUpsertAccountOnTaskCreate : EntityPluginBase<FakeTask>
    {
        public PcUpsertAccountOnTaskCreate(string u, string s) : base(u, s) { }

        protected override void RegisterPluginSteps()
            => RegisterStep().OnCreate().PostOperation().Sync().FilterOn(t => t.Subject).Handle(ctx =>
                ctx.SystemService.Execute(new UpsertRequest { Target = new FakeAccount { Id = Guid.NewGuid(), Name = "Upserted" } }));
    }

    public sealed class PcTaskCreatorAsBob : EntityPluginBase<FakeAccount>
    {
        public PcTaskCreatorAsBob(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps()
            => RegisterStep().OnCreate().PostOperation().Sync().FilterOn(a => a.Name).WithImpersonation(PluginPipelineContextMutationTests.BobId)
                .Handle(ctx => ctx.Service.Create(new FakeTask { Subject = "by bob" }));
    }

    public sealed class PcImpersonatesSystem : EntityPluginBase<FakeAccount>
    {
        public PcImpersonatesSystem(string u, string s) : base(u, s) { }

        protected override void RegisterPluginSteps()
            => RegisterStep().OnCreate().PostOperation().Sync().FilterOn(a => a.Name).WithImpersonation(PluginPipeline.SystemUserId)
                .Handle(ctx => PmRecorder.Add("as-system", ctx));
    }

    // Hand-declared step definitions the fluent builder never produces: a step on a custom message, a stage-30 step
    // and an asynchronous PreValidation step.
    public sealed class PcRawSteps : IPlugin
    {
        public const string Message = "vela_PcProbe";

        public PcRawSteps(string unsecure, string secure) { }

        public StepDefinition[] GetStepDefinitions() => new[]
        {
            Step(Message, PluginStages.PostOperation, ExecutionMode.Synchronous),
            Step("Create", PluginStages.MainOperation, ExecutionMode.Synchronous),
            Step("Create", PluginStages.PreValidation, ExecutionMode.Asynchronous),
        };

        public void Execute(IServiceProvider serviceProvider)
        {
            IPluginExecutionContext ctx = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext))!;
            PmRecorder.Add(ctx.MessageName == Message ? "unnamed-target" : "async-preval", ctx);
        }

        private static StepDefinition Step(string message, PluginStages stage, ExecutionMode mode) => new StepDefinition
        {
            PluginTypeName = typeof(PcRawSteps).FullName!,
            Message = message,
            Stage = stage,
            Mode = mode,
            EntityLogicalName = "account",
        };
    }
}
