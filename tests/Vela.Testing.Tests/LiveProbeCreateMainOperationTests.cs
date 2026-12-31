using System;
using Microsoft.Xrm.Sdk;
using Vela.Plugin;
using Xunit;

namespace Vela.Testing.Tests
{
    // vela#812, verified live (2026-12-31): a Create PostOperation step's ParentContext is the Create main operation
    // (stage 30) and names the created record, whether or not a PreOperation step ran before the id existed, and
    // whether or not the caller supplied the id.
    public sealed class LiveProbeCreateMainOperationTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void The_main_operation_of_a_Create_names_the_created_record(bool preOperationStep, bool callerSuppliedId)
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<CmoPostOperationRecorder>();
            if (preOperationStep)
            {
                pipeline.Register<CmoPreOperationStep>();
            }

            FakeAccount account = new FakeAccount { Name = "Zava" };
            if (callerSuppliedId)
            {
                account.Id = Guid.NewGuid();
            }

            Guid id = pipeline.Service.Create(account);

            IPluginExecutionContext main = CmoPostOperationRecorder.Seen!.ParentContext;
            Assert.Equal("Create", main.MessageName);
            Assert.Equal(30, main.Stage);
            Assert.Equal(id, main.PrimaryEntityId);
            Assert.Equal(id, CmoPostOperationRecorder.Seen.PrimaryEntityId);
        }
    }

    public sealed class CmoPostOperationRecorder : EntityPluginBase<FakeAccount>
    {
        [ThreadStatic]
        internal static IPluginExecutionContext? Seen;

        public CmoPostOperationRecorder(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps()
            => RegisterStep().OnCreate().PostOperation().Sync().FilterOn(a => a.Name).Handle(ctx => Seen = ctx.PluginExecutionContext);
    }

    public sealed class CmoPreOperationStep : EntityPluginBase<FakeAccount>
    {
        public CmoPreOperationStep(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps()
            => RegisterStep().OnCreate().PreOperation().Sync().FilterOn(a => a.Name).Handle(ctx => { });
    }
}
