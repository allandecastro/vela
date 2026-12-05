// Compiled copies of the snippets in the AGENTS.md that `vela init` scaffolds
// (ScaffoldTemplates.AgentsGuide in src/Vela.Cli). Keep the two in sync: when a snippet changes here, change it
// there too. Each namespace block below is one C# block of the guide, under the namespace the scaffold gives that
// folder (prefix Zava), and carries exactly that block's usings (Vela.DocSamples.Models stands for the scaffold's
// {prefix}.Shared.Models.Generated). The Zava.Plugins.Account namespace exists here too, so this file also proves
// that the usings placed inside the namespace resolve Account to the model type, not to that namespace (CS0118).
namespace Zava.Plugins.Account.Plugins
{
    using Microsoft.Xrm.Sdk;
    using Vela.Context;
    using Vela.Plugin;
    using Vela.DocSamples.Models;

    /// <summary>The steps on the account table: guards and reviews credit limit changes.</summary>
    public sealed partial class AccountPlugin(string unsecureConfig, string secureConfig)
        : EntityPluginBase<Account>(unsecureConfig, secureConfig)
    {
        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnUpdate().PreOperation().Sync()
                .FilterOn(a => a.CreditLimit)          // required on Create/Update (VELA020)
                .WithPreImage(a => a.CreditLimit)      // only the columns you read
                .Handle(OnCreditLimitChanging);

            RegisterStep().OnUpdate().PostOperation().Async()
                .FilterOn(a => a.CreditLimit)
                .Handle(OnCreditLimitChanged);
        }

        // OnCreditLimitChangingContext is generated (the class must be partial): PreImage holds the captured columns.
        private void OnCreditLimitChanging(OnCreditLimitChangingContext ctx)
        {
            decimal before = ctx.PreImage.CreditLimit?.Value ?? 0m;
            decimal after = ctx.Request.Target.CreditLimit?.Value ?? 0m;
            if (before > 0 && after > before * 2)
            {
                throw new InvalidPluginExecutionException("The credit limit cannot more than double at once.");
            }
        }

        // An async step runs after the commit: write through a service, never to the Target (VELA018). It writes
        // another record: an update of this account from its own PostOperation step could trigger the plugin again.
        private void OnCreditLimitChanged(OnCreditLimitChangedContext ctx) =>
            ctx.Service.Create(new Task
            {
                Subject = "Review the new credit limit.",
                RegardingObjectId = ctx.Request.Target.ToEntityReference(),
            });
    }
}

namespace Zava.Plugins.GlobalCustomApis
{
    using System;
    using Vela.Context;
    using Vela.CustomApi;
    using Vela.Messages;

    /// <summary>Estimates the value of an account.</summary>
    public sealed class EstimateValueApi(string unsecureConfig, string secureConfig)
        : CustomApiBase<EstimateValueRequest, EstimateValueResponse>(unsecureConfig, secureConfig)
    {
        protected override void RegisterCustomApi()
        {
            RegisterCustomApi("zava_EstimateValue")
                .DisplayName("Estimate value")
                .Description("Estimates the value of an account.")
                .AsFunction()
                .Request(r => r
                    .Add(x => x.AccountId)                                       // required by default
                    .Add(x => x.Discount, optional: true, "Discount to apply."))
                .Response(r => r.Add(x => x.Value));                             // a function needs a response
        }

        protected override EstimateValueResponse Execute(ILocalPluginContext ctx, EstimateValueRequest request) =>
            new EstimateValueResponse { Value = 1000m - request.Discount };
    }

    /// <summary>The request of the EstimateValue Custom API.</summary>
    public sealed class EstimateValueRequest : CustomApiRequest
    {
        public EstimateValueRequest() : base("zava_EstimateValue") { }

        public Guid AccountId { get => Get<Guid>(); set => Set(value); }

        public decimal Discount { get => Get<decimal>(); set => Set(value); }
    }

    /// <summary>The response of the EstimateValue Custom API.</summary>
    public sealed class EstimateValueResponse : CustomApiResponse
    {
        public EstimateValueResponse() : base("zava_EstimateValue") { }

        public decimal Value { get => Get<decimal>(); set => Set(value); }
    }
}

namespace Zava.Plugins.Tests.Account.Plugins
{
    using System;
    using Microsoft.Xrm.Sdk;
    using Vela.Testing;
    using Xunit;
    using Zava.Plugins.Account.Plugins;
    using Vela.DocSamples.Models;

    /// <summary>Tests of <see cref="AccountPlugin"/>.</summary>
    public sealed class AccountPluginTests
    {
        [Fact]
        public void Rejects_A_Credit_Limit_That_More_Than_Doubles()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<AccountPlugin>();
            Guid id = pipeline.Service.Create(new Account { Name = "Zava", CreditLimit = new Money(100m) });

            Assert.Throws<InvalidPluginExecutionException>(() =>
                pipeline.Service.Update(new Account { Id = id, CreditLimit = new Money(500m) }));
        }

        [Fact]
        public void Reviews_A_Credit_Limit_Change_After_The_Commit()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<AccountPlugin>();
            Guid id = pipeline.Service.Create(new Account { Name = "Zava", CreditLimit = new Money(100m) });

            pipeline.Service.Update(new Account { Id = id, CreditLimit = new Money(150m) });

            Entity task = Assert.Single(pipeline.GetAll(Task.EntityLogicalNameValue));
            Assert.Equal(id, task.GetAttributeValue<EntityReference>("regardingobjectid").Id);
        }
    }
}

namespace Zava.Plugins.Tests.GlobalCustomApis
{
    using System;
    using Vela.Context;
    using Vela.Testing;
    using Xunit;
    using Zava.Plugins.GlobalCustomApis;

    /// <summary>Tests of <see cref="EstimateValueApi"/>.</summary>
    public sealed class EstimateValueApiTests
    {
        [Fact]
        public void Estimates_A_Value()
        {
            PluginPipeline pipeline = PluginPipeline.Empty().Register<EstimateValueApi>();

            EstimateValueResponse response = pipeline.Service
                .Execute(new EstimateValueRequest { AccountId = Guid.NewGuid(), Discount = 100m })
                .ToResponse<EstimateValueResponse>();

            Assert.Equal(900m, response.Value);
        }
    }
}
