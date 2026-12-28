using System;
using System.Collections.Concurrent;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Vela.Context;
using Vela.Plugin;
using Vela.Testing;
using Xunit;

namespace Vela.Testing.Tests
{
    // vela#785: a deep insert as Dataverse runs it (verified live, Web API and SDK alike, 2026-12-28). The parent's
    // Create runs all its stages first, without the related records in its Target; then each child's Create runs nested
    // (depth + 1) under the parent's main operation, without the parent lookup; then an Update of the child sets the
    // lookup, nested the same way.
    public sealed class DeepInsertTaskRecorder : EntityPluginBase<FakeTask>
    {
        public DeepInsertTaskRecorder(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnCreate().PreValidation().Sync().FilterOn(t => t.Subject).Handle(Record);
            RegisterStep().OnCreate().PreOperation().Sync().FilterOn(t => t.Subject).Handle(Record);
            RegisterStep().OnCreate().PostOperation().Sync().FilterOn(t => t.Subject).Handle(Record);
            RegisterStep().OnUpdate().PreValidation().Sync().FilterOn(t => t.RegardingObjectId).Handle(Record);
            RegisterStep().OnUpdate().PreOperation().Sync().FilterOn(t => t.RegardingObjectId).Handle(Record);
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(t => t.RegardingObjectId).Handle(Record);
        }

        private void Record(ILocalPluginContext ctx)
        {
            IPluginExecutionContext pec = ctx.PluginExecutionContext;
            Entity target = (Entity)pec.InputParameters["Target"];
            string stored = "";
            if (pec.Stage == 40)
            {
                Entity row = ctx.Service.Retrieve("task", pec.PrimaryEntityId, new ColumnSet("regardingobjectid"));
                stored = row.Contains("regardingobjectid") ? " stored=set" : " stored=absent";
            }

            DeepInsertFidelityTests.Seen.Enqueue(
                $"task {pec.MessageName} s{pec.Stage} d{pec.Depth} regarding={(target.Contains("regardingobjectid") ? "set" : "absent")}{stored} chain={DeepInsertFidelityTests.Chain(pec)}");
        }
    }

    public sealed class DeepInsertAccountRecorder : EntityPluginBase<FakeAccount>
    {
        public DeepInsertAccountRecorder(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnCreate().PreValidation().Sync().FilterOn(a => a.Name).Handle(Record);
            RegisterStep().OnCreate().PreOperation().Sync().FilterOn(a => a.Name).Handle(Record);
            RegisterStep().OnCreate().PostOperation().Sync().FilterOn(a => a.Name).Handle(Record);
        }

        private void Record(ILocalPluginContext ctx)
        {
            IPluginExecutionContext pec = ctx.PluginExecutionContext;
            Entity target = (Entity)pec.InputParameters["Target"];
            int tasks = ctx.Service.RetrieveMultiple(new QueryExpression("task")).Entities.Count;
            DeepInsertFidelityTests.Seen.Enqueue($"account Create s{pec.Stage} d{pec.Depth} related={target.RelatedEntities.Count} tasks={tasks}");
        }
    }

    // A child's Create handler that fails, or renames the parent account (found in its ParentContext chain).
    public sealed class DeepInsertChildHandler : EntityPluginBase<FakeTask>
    {
        public DeepInsertChildHandler(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps() =>
            RegisterStep().OnCreate().PostOperation().Sync().FilterOn(t => t.Subject).Handle(Handle);

        private void Handle(ILocalPluginContext ctx)
        {
            string subject = ((Entity)ctx.PluginExecutionContext.InputParameters["Target"]).GetAttributeValue<string>("subject");
            if (subject == "fail")
            {
                throw new InvalidPluginExecutionException("the child refuses");
            }

            IPluginExecutionContext? up = ctx.PluginExecutionContext.ParentContext;
            while (up != null && up.PrimaryEntityName != "account")
            {
                up = up.ParentContext;
            }

            ctx.Service.Update(new Entity("account", up!.PrimaryEntityId) { ["name"] = "renamed" });
        }
    }

    // Records the PreValidation of an account Update: whether it came from the sandbox, and its context chain.
    public sealed class DeepInsertAccountUpdateRecorder : EntityPluginBase<FakeAccount>
    {
        public DeepInsertAccountUpdateRecorder(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PreValidation().Sync().FilterOn(a => a.Name).Handle(Record);

        private void Record(ILocalPluginContext ctx)
        {
            IPluginExecutionContext pec = ctx.PluginExecutionContext;
            DeepInsertFidelityTests.Seen.Enqueue(
                $"account Update s{pec.Stage} d{pec.Depth} fromSandbox={pec.InputParameters.Contains("FromSandbox")} chain={DeepInsertFidelityTests.Chain(pec)}");
        }
    }

    [Collection(nameof(DeepInsertFidelityTests))]
    public sealed class DeepInsertFidelityTests
    {
        internal static readonly ConcurrentQueue<string> Seen = new ConcurrentQueue<string>();

        internal static string Chain(IExecutionContext context)
        {
            string chain = "";
            for (IPluginExecutionContext? up = (context as IPluginExecutionContext)?.ParentContext; up != null; up = up.ParentContext)
            {
                chain += $"<{up.MessageName}/{up.PrimaryEntityName}/s{up.Stage}";
            }

            return chain;
        }

        private static PluginPipeline DeepInsert(out Entity account)
        {
            while (Seen.TryDequeue(out _))
            {
            }

            PluginPipeline pipeline = PluginPipeline.Empty()
                .WithReferentialRelationship("account", "task", "regardingobjectid")
                .Register<DeepInsertAccountRecorder>()
                .Register<DeepInsertTaskRecorder>();
            account = new FakeAccount { Name = "Zava" };
            EntityCollection tasks = new EntityCollection();
            tasks.Entities.Add(new FakeTask { Subject = "Child task" });
            account.RelatedEntities[new Relationship("account_tasks")] = tasks;
            return pipeline;
        }

        [Fact]
        public void The_parent_create_completes_before_its_children_run_and_each_child_is_linked_by_an_update()
        {
            PluginPipeline pipeline = DeepInsert(out Entity account);

            pipeline.Service.Create(account);

            Assert.Equal(
                new[]
                {
                    "account Create s10 d1 related=1 tasks=0",
                    "account Create s20 d1 related=0 tasks=0",
                    "account Create s40 d1 related=0 tasks=0",
                    "task Create s10 d2 regarding=absent chain=<Create/account/s30",
                    "task Create s20 d2 regarding=absent chain=<Create/task/s30<Create/account/s30",
                    "task Create s40 d2 regarding=absent stored=absent chain=<Create/task/s30<Create/account/s30",
                    "task Update s10 d2 regarding=set chain=<Create/account/s30",
                    "task Update s20 d2 regarding=set chain=<Update/task/s30<Create/account/s30",
                    "task Update s40 d2 regarding=set stored=set chain=<Update/task/s30<Create/account/s30",
                },
                Seen.ToArray());
        }

        // The children run in the parent's transaction: a child that fails rolls the parent back.
        [Fact]
        public void A_failing_child_rolls_the_parent_back()
        {
            PluginPipeline pipeline = PluginPipeline.Empty()
                .WithReferentialRelationship("account", "task", "regardingobjectid")
                .Register<DeepInsertChildHandler>();
            Entity account = new FakeAccount { Name = "Zava" };
            account.RelatedEntities[new Relationship("account_tasks")] = new EntityCollection { Entities = { new FakeTask { Subject = "fail" } } };

            Assert.Throws<InvalidPluginExecutionException>(() => pipeline.Service.Create(account));

            Assert.Empty(pipeline.GetAll("account"));
            Assert.Empty(pipeline.GetAll("task"));
        }

        // A write by the child's handler is the handler's own: one level deeper, from the sandbox, under its context.
        [Fact]
        public void A_write_by_a_child_handler_runs_under_that_handler()
        {
            while (Seen.TryDequeue(out _))
            {
            }

            PluginPipeline pipeline = PluginPipeline.Empty()
                .WithReferentialRelationship("account", "task", "regardingobjectid")
                .Register<DeepInsertChildHandler>()
                .Register<DeepInsertAccountUpdateRecorder>();
            Entity account = new FakeAccount { Name = "Zava" };
            account.RelatedEntities[new Relationship("account_tasks")] = new EntityCollection { Entities = { new FakeTask { Subject = "write" } } };

            pipeline.Service.Create(account);

            Assert.Equal("account Update s10 d3 fromSandbox=True chain=<Create/task/s40<Create/task/s30<Create/account/s30", Assert.Single(Seen));
        }

        [Fact]
        public void The_child_ends_up_linked_and_the_request_graph_is_left_untouched()
        {
            PluginPipeline pipeline = DeepInsert(out Entity account);

            Guid id = pipeline.Service.Create(account);

            Entity task = Assert.Single(pipeline.GetAll("task"));
            Assert.Equal(id, task.GetAttributeValue<EntityReference>("regardingobjectid").Id);
            Entity child = Assert.Single(account.RelatedEntities[new Relationship("account_tasks")].Entities);
            Assert.False(child.Contains("regardingobjectid"));
        }
    }
}
