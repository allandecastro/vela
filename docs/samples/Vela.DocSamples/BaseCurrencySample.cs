// The base-currency comparison of the plugins guide (docs/guides/plugins.md#images) and its test
// (docs/guides/testing.md#system-columns). Edit the regions, not the pages.
namespace Vela.DocSamples
{
    using System;
    using Microsoft.Xrm.Sdk;
    using Vela.DocSamples.Models;
    using Vela.Plugin;
    using Vela.Testing;
    using Xunit;

    #region base-currency
    public sealed partial class CreditLimitGuard(string unsecureConfig, string secureConfig)
        : EntityPluginBase<Account>(unsecureConfig, secureConfig)
    {
        // In the organization's base currency, whatever the record's currency.
        private const decimal Threshold = 50000m;

        // The currency is filtered too: changing it alone recomputes the base value.
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync()
                .FilterOn(a => a.CreditLimit, a => a.TransactionCurrencyId)
                .WithPreImage(a => a.CreditLimit_Base)
                .WithPostImage(a => a.CreditLimit_Base)
                .Handle(OnCreditLimitChanged);

        // Dataverse computes CreditLimit_Base in the main operation: the images hold the value before and after.
        private void OnCreditLimitChanged(OnCreditLimitChangedContext ctx)
        {
            decimal before = ctx.PreImage?.CreditLimit_Base?.Value ?? 0m;
            decimal after = ctx.PostImage?.CreditLimit_Base?.Value ?? 0m;
            if (after > Threshold && after > before)
            {
                throw new PluginBusinessException("A credit limit above 50,000 needs a sales manager.");
            }
        }
    }
    #endregion

    public sealed class BaseCurrencySampleTests
    {
        [Fact]
        public void Rejects_a_raise_above_the_threshold_in_base_currency()
        {
            #region base-currency-test
            Guid euro = Guid.NewGuid();
            Guid id = Guid.NewGuid();
            PluginPipeline pipeline = PluginPipeline.Empty()
                .Seed(new Entity("transactioncurrency", euro) { ["exchangerate"] = 0.5m })  // 1 EUR = 2 in base currency
                .Register<CreditLimitGuard>();
            pipeline.Service.Create(new Account
            {
                Id = id,
                CreditLimit = new Money(20000m),
                TransactionCurrencyId = new EntityReference("transactioncurrency", euro),
            });

            // 30,000 EUR is 60,000 in base currency.
            Assert.ThrowsAny<InvalidPluginExecutionException>(() =>
                pipeline.Service.Update(new Account { Id = id, CreditLimit = new Money(30000m) }));

            // 25,000 EUR is 50,000: at the threshold, accepted.
            pipeline.Service.Update(new Account { Id = id, CreditLimit = new Money(25000m) });
            #endregion

            Assert.Equal(50000m, pipeline.GetAll("account")[0].GetAttributeValue<Money>("creditlimit_base").Value);
        }
    }
}
