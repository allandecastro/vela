using Microsoft.Crm.Sdk.Messages;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Client;
using Vela.Context;
using Vela.Plugin;
using Xunit;

namespace Vela.Testing.Tests
{
    // vela#749: Dataverse computes <money>_base = value / exchangerate in the main operation. Verified live on
    // 2026-12-06 (account.creditlimit, a currency at rate 0.5): absent from Target at PreValidation and PreOperation,
    // added to the PostOperation Target (Create: base and rate; Update of the amount: base; Update of the currency:
    // amount, base and rate), old values in the pre-images, new ones in the post-image, recomputed on a currency-only
    // Update, and a value a plugin writes to them is overwritten.

    [EntityLogicalName(EntityLogicalNameValue)]
    public sealed class FakeCreditAccount : Entity
    {
        public const string EntityLogicalNameValue = "account";

        public FakeCreditAccount()
            : base(EntityLogicalNameValue)
        {
        }

        [AttributeLogicalName("creditlimit")]
        public Money CreditLimit
        {
            get => GetAttributeValue<Money>("creditlimit");
            set => SetAttributeValue("creditlimit", value);
        }

        [AttributeLogicalName("creditlimit_base")]
        public Money CreditLimit_Base
        {
            get => GetAttributeValue<Money>("creditlimit_base");
            set => SetAttributeValue("creditlimit_base", value);
        }

        [AttributeLogicalName("exchangerate")]
        public decimal? ExchangeRate
        {
            get => GetAttributeValue<decimal?>("exchangerate");
            set => SetAttributeValue("exchangerate", value);
        }

        [AttributeLogicalName("transactioncurrencyid")]
        public EntityReference TransactionCurrencyId
        {
            get => GetAttributeValue<EntityReference>("transactioncurrencyid");
            set => SetAttributeValue("transactioncurrencyid", value);
        }

        [AttributeLogicalName("description")]
        public string Description
        {
            get => GetAttributeValue<string>("description");
            set => SetAttributeValue("description", value);
        }
    }

    // Records what each stage sees, like the live probe did.
    public sealed class BaseCurrencyRecorder : EntityPluginBase<FakeCreditAccount>
    {
        public static readonly ConcurrentQueue<string> Seen = new ConcurrentQueue<string>();

        public BaseCurrencyRecorder(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnCreate().PreValidation().Sync().FilterOn(a => a.CreditLimit).Handle(C10);
            RegisterStep().OnCreate().PreOperation().Sync().FilterOn(a => a.CreditLimit).Handle(C20);
            RegisterStep().OnCreate().PostOperation().Sync().FilterOn(a => a.CreditLimit)
                .WithPostImage(a => a.CreditLimit, a => a.CreditLimit_Base, a => a.ExchangeRate)
                .Handle(C40);
            RegisterStep().OnUpdate().PreOperation().Sync().FilterOn(a => a.CreditLimit, a => a.TransactionCurrencyId)
                .WithPreImage(a => a.CreditLimit, a => a.CreditLimit_Base, a => a.ExchangeRate)
                .Handle(U20);
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.CreditLimit, a => a.TransactionCurrencyId)
                .WithPreImage(a => a.CreditLimit, a => a.CreditLimit_Base, a => a.ExchangeRate)
                .WithPostImage(a => a.CreditLimit, a => a.CreditLimit_Base, a => a.ExchangeRate)
                .Handle(U40);
        }

        private void C10(ILocalPluginContext ctx) => Record(ctx, "C10");

        private void C20(ILocalPluginContext ctx) => Record(ctx, "C20");

        private void C40(ILocalPluginContext ctx) => Record(ctx, "C40");

        private void U40(ILocalPluginContext ctx) => Record(ctx, "U40");

        private void U20(ILocalPluginContext ctx)
        {
            Record(ctx, "U20");
            Entity target = (Entity)ctx.PluginExecutionContext.InputParameters["Target"];
            if (target.GetAttributeValue<string>("description") == "setbase")
            {
                target["creditlimit_base"] = new Money(1m);
                target["exchangerate"] = 7m;
            }
        }

        private static void Record(ILocalPluginContext ctx, string label)
        {
            IPluginExecutionContext pc = ctx.PluginExecutionContext;
            string line = label + " target=" + Dump((Entity)pc.InputParameters["Target"]);
            line += string.Concat(pc.PreEntityImages.Select(i => " pre=" + Dump(i.Value)));
            line += string.Concat(pc.PostEntityImages.Select(i => " post=" + Dump(i.Value)));
            Seen.Enqueue(line);
        }

        internal static string Dump(Entity e) => string.Join(",", new[] { "creditlimit", "creditlimit_base", "exchangerate" }
            .Where(e.Contains)
            .Select(c => c + ":" + Format(e[c])));

        private static string Format(object value) => value switch
        {
            Money money => money.Value.ToString("0.##", CultureInfo.InvariantCulture),
            decimal rate => rate.ToString("0.##", CultureInfo.InvariantCulture),
            null => "null",
            _ => value.ToString()!,
        };
    }

    // A deep-inserted task whose Create handler changes the parent account's credit limit: subject "raise" sets it to
    // 999, "clear" clears it. The child's Create Target has no parent lookup yet (vela#785), so the handler finds the
    // account in its ParentContext chain, as on the platform.
    public sealed class ParentCreditLimitChanger : EntityPluginBase<FakeTask>
    {
        public ParentCreditLimitChanger(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps() =>
            RegisterStep().OnCreate().PostOperation().Sync().FilterOn(t => t.Subject).Handle(Change);

        private void Change(ILocalPluginContext ctx)
        {
            Entity task = (Entity)ctx.PluginExecutionContext.InputParameters["Target"];
            IPluginExecutionContext? up = ctx.PluginExecutionContext.ParentContext;
            while (up != null && up.PrimaryEntityName != "account")
            {
                up = up.ParentContext;
            }

            ctx.Service.Update(new Entity("account", up!.PrimaryEntityId)
            {
                ["creditlimit"] = task.GetAttributeValue<string>("subject") == "clear" ? null : new Money(999m),
            });
        }
    }

    // The state change nested in an Update of statecode: its SetStateDynamicEntity handler sets the credit limit to 999,
    // before the outer Update's PostOperation runs.
    public sealed class CreditLimitOnStateChange : EntityPluginBase<FakeCreditAccount>
    {
        public CreditLimitOnStateChange(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps() =>
            RegisterStep().OnMessage<SetStateRequest>().PostOperation().Sync().Handle(ctx =>
                ctx.Service.Update(new Entity("account", ctx.PluginExecutionContext.PrimaryEntityId) { ["creditlimit"] = new Money(999m) }));
    }

    // Records the account's PostOperation Create and Update Targets that carry the credit limit, in firing order.
    public sealed class AccountTargetRecorder : EntityPluginBase<FakeCreditAccount>
    {
        public static readonly ConcurrentQueue<string> Seen = new ConcurrentQueue<string>();

        public AccountTargetRecorder(string unsecure, string secure) : base(unsecure, secure) { }

        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnCreate().PostOperation().Sync().FilterOn(a => a.CreditLimit).Handle(Record);
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.CreditLimit).Handle(Record);
        }

        private void Record(ILocalPluginContext ctx) =>
            Seen.Enqueue(BaseCurrencyRecorder.Dump((Entity)ctx.PluginExecutionContext.InputParameters["Target"]));
    }

    [Collection(nameof(BaseCurrencyRecorder))]
    public sealed class BaseCurrencyFidelityTests
    {
        private static readonly Guid Euro = new Guid("74900000-0000-0000-0000-00000000e001");
        private static readonly Guid Dollar = new Guid("74900000-0000-0000-0000-00000000d001");

        private static Entity Currency(Guid id, decimal rate) =>
            new Entity("transactioncurrency", id) { ["exchangerate"] = rate };

        private static InMemoryOrganizationService Store() =>
            new InMemoryOrganizationService().Seed(Currency(Euro, 0.5m), Currency(Dollar, 1m));

        private static Entity Saved(InMemoryOrganizationService store, Guid id) => store.GetAll("account").Single(a => a.Id == id);

        private static decimal BaseOf(Entity account) => account.GetAttributeValue<Money>("creditlimit_base").Value;

        [Fact]
        public void Create_computes_the_base_from_the_currency_rate()
        {
            InMemoryOrganizationService store = Store();

            Guid id = store.Create(new Entity("account") { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });

            Entity saved = Saved(store, id);
            Assert.Equal(2000m, BaseOf(saved));
            Assert.Equal(0.5m, saved.GetAttributeValue<decimal>("exchangerate"));
        }

        [Fact]
        public void Update_of_the_amount_recomputes_its_base()
        {
            InMemoryOrganizationService store = Store();
            Guid id = store.Create(new Entity("account") { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });

            store.Update(new Entity("account", id) { ["creditlimit"] = new Money(1500m) });

            Assert.Equal(3000m, BaseOf(Saved(store, id)));
        }

        [Fact]
        public void Update_of_the_currency_alone_recomputes_every_base_with_the_new_rate()
        {
            InMemoryOrganizationService store = Store();
            Guid id = store.Create(new Entity("account")
            {
                ["creditlimit"] = new Money(1500m),
                ["revenue"] = new Money(100m),
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            store.Update(new Entity("account", id) { ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Dollar) });

            Entity saved = Saved(store, id);
            Assert.Equal(1500m, BaseOf(saved));
            Assert.Equal(100m, saved.GetAttributeValue<Money>("revenue_base").Value);
            Assert.Equal(1m, saved.GetAttributeValue<decimal>("exchangerate"));
        }

        [Fact]
        public void A_written_base_or_rate_is_replaced_by_the_computed_one()
        {
            InMemoryOrganizationService store = Store();
            Guid id = store.Create(new Entity("account")
            {
                ["creditlimit"] = new Money(1000m),
                ["creditlimit_base"] = new Money(1m),
                ["exchangerate"] = 7m,
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });
            Assert.Equal(2000m, BaseOf(Saved(store, id)));

            // An Update that writes only the base keeps the stored one: the amount did not change.
            store.Update(new Entity("account", id) { ["creditlimit_base"] = new Money(1m), ["exchangerate"] = 7m });

            Entity saved = Saved(store, id);
            Assert.Equal(2000m, BaseOf(saved));
            Assert.Equal(0.5m, saved.GetAttributeValue<decimal>("exchangerate"));
        }

        [Fact]
        public void Clearing_the_amount_clears_its_base()
        {
            InMemoryOrganizationService store = Store();
            Guid id = store.Create(new Entity("account") { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });

            store.Update(new Entity("account", id) { ["creditlimit"] = null });

            Entity saved = Saved(store, id);
            Assert.True(saved.Contains("creditlimit_base"));
            Assert.Null(saved["creditlimit_base"]);
        }

        [Fact]
        public void A_written_base_without_its_amount_is_not_kept()
        {
            InMemoryOrganizationService store = Store();

            Guid id = store.Create(new Entity("account") { ["creditlimit_base"] = new Money(9m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });

            Assert.False(Saved(store, id).Contains("creditlimit_base"));
        }

        [Fact]
        public void An_update_of_the_amount_leaves_the_other_bases_alone()
        {
            Guid id = Guid.NewGuid();
            InMemoryOrganizationService store = Store().Seed(new Entity("account", id)
            {
                ["creditlimit"] = new Money(1000m),
                ["creditlimit_base"] = new Money(2000m),
                ["revenue"] = new Money(10m),
                ["revenue_base"] = new Money(999m),
                ["exchangerate"] = 0.5m,
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            store.Update(new Entity("account", id) { ["creditlimit"] = new Money(1500m) });

            Entity saved = Saved(store, id);
            Assert.Equal(3000m, BaseOf(saved));
            Assert.Equal(999m, saved.GetAttributeValue<Money>("revenue_base").Value);
        }

        [Fact]
        public void A_stored_rate_of_zero_is_replaced_by_the_currency_rate()
        {
            Guid id = Guid.NewGuid();
            InMemoryOrganizationService store = Store().Seed(new Entity("account", id)
            {
                ["creditlimit"] = new Money(1000m),
                ["exchangerate"] = 0m,
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            store.Update(new Entity("account", id) { ["creditlimit"] = new Money(100m) });

            Entity saved = Saved(store, id);
            Assert.Equal(200m, BaseOf(saved));
            Assert.Equal(0.5m, saved.GetAttributeValue<decimal>("exchangerate"));
        }

        [Fact]
        public void Clearing_an_amount_that_was_never_set_clears_its_stored_base()
        {
            Guid id = Guid.NewGuid();
            InMemoryOrganizationService store = Store().Seed(new Entity("account", id)
            {
                ["creditlimit_base"] = new Money(5m),
                ["exchangerate"] = 0.5m,
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            store.Update(new Entity("account", id) { ["creditlimit"] = null });

            Assert.Null(Saved(store, id).GetAttributeValue<Money>("creditlimit_base"));
        }

        [Fact]
        public void Without_a_seeded_currency_the_record_keeps_the_values_it_was_given()
        {
            InMemoryOrganizationService store = new InMemoryOrganizationService();
            Guid id = store.Create(new Entity("account")
            {
                ["creditlimit"] = new Money(1000m),
                ["creditlimit_base"] = new Money(10m),
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            Entity saved = Saved(store, id);
            Assert.Equal(10m, BaseOf(saved));
            Assert.False(saved.Contains("exchangerate"));
        }

        [Fact]
        public void A_currency_without_a_positive_rate_computes_nothing()
        {
            InMemoryOrganizationService store = new InMemoryOrganizationService().Seed(Currency(Euro, 0m));

            Guid id = store.Create(new Entity("account") { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });

            Entity saved = Saved(store, id);
            Assert.False(saved.Contains("creditlimit_base"));
            Assert.False(saved.Contains("exchangerate"));
        }

        // Not modelled (limitations.md): a later change of the currency's rate. An Update that keeps the currency
        // keeps the record's rate.
        [Fact]
        public void An_update_that_keeps_the_currency_keeps_the_records_rate()
        {
            InMemoryOrganizationService store = Store();
            Guid id = store.Create(new Entity("account") { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });
            store.Update(new Entity("transactioncurrency", Euro) { ["exchangerate"] = 0.25m });

            store.Update(new Entity("account", id) { ["creditlimit"] = new Money(1500m) });

            Entity saved = Saved(store, id);
            Assert.Equal(3000m, BaseOf(saved));
            Assert.Equal(0.5m, saved.GetAttributeValue<decimal>("exchangerate"));
        }

        [Fact]
        public void Without_a_seeded_currency_the_pipeline_target_is_left_as_sent()
        {
            while (BaseCurrencyRecorder.Seen.TryDequeue(out _))
            {
            }

            PluginPipeline pipeline = PluginPipeline.Empty().Register<BaseCurrencyRecorder>();
            Guid id = pipeline.Service.Create(new Entity("account") { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });
            pipeline.Service.Update(new Entity("account", id) { ["creditlimit"] = new Money(1500m) });

            Assert.Equal("U40 target=creditlimit:1500 pre=creditlimit:1000 post=creditlimit:1500", BaseCurrencyRecorder.Seen.Last());
        }

        [Fact]
        public void The_pipeline_shows_the_base_only_after_the_main_operation()
        {
            while (BaseCurrencyRecorder.Seen.TryDequeue(out _))
            {
            }

            PluginPipeline pipeline = PluginPipeline.Empty()
                .Seed(Currency(Euro, 0.5m), Currency(Dollar, 1m))
                .Register<BaseCurrencyRecorder>();

            Guid id = pipeline.Service.Create(new Entity("account") { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });
            pipeline.Service.Update(new Entity("account", id) { ["creditlimit"] = new Money(1500m) });
            pipeline.Service.Update(new Entity("account", id) { ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Dollar) });

            Assert.Equal(
                new[]
                {
                    "C10 target=creditlimit:1000",
                    "C20 target=creditlimit:1000",
                    "C40 target=creditlimit:1000,creditlimit_base:2000,exchangerate:0.5 post=creditlimit:1000,creditlimit_base:2000,exchangerate:0.5",
                    "U20 target=creditlimit:1500 pre=creditlimit:1000,creditlimit_base:2000,exchangerate:0.5",
                    "U40 target=creditlimit:1500,creditlimit_base:3000 pre=creditlimit:1000,creditlimit_base:2000,exchangerate:0.5 post=creditlimit:1500,creditlimit_base:3000,exchangerate:0.5",
                    "U20 target= pre=creditlimit:1500,creditlimit_base:3000,exchangerate:0.5",
                    "U40 target=creditlimit:1500,creditlimit_base:1500,exchangerate:1 pre=creditlimit:1500,creditlimit_base:3000,exchangerate:0.5 post=creditlimit:1500,creditlimit_base:1500,exchangerate:1",
                },
                BaseCurrencyRecorder.Seen.ToArray());
        }

        [Fact]
        public void A_base_a_plugin_writes_before_the_main_operation_is_overwritten()
        {
            while (BaseCurrencyRecorder.Seen.TryDequeue(out _))
            {
            }

            PluginPipeline pipeline = PluginPipeline.Empty()
                .Seed(Currency(Dollar, 1m))
                .Register<BaseCurrencyRecorder>();
            Guid id = pipeline.Service.Create(new Entity("account") { ["creditlimit"] = new Money(1500m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Dollar) });

            pipeline.Service.Update(new Entity("account", id) { ["creditlimit"] = new Money(1200m), ["description"] = "setbase" });

            Entity saved = pipeline.GetAll("account").Single();
            Assert.Equal(1200m, BaseOf(saved));
            Assert.Equal(1m, saved.GetAttributeValue<decimal>("exchangerate"));
            Assert.Equal(
                "U40 target=creditlimit:1200,creditlimit_base:1200 pre=creditlimit:1500,creditlimit_base:1500,exchangerate:1 post=creditlimit:1200,creditlimit_base:1200,exchangerate:1",
                BaseCurrencyRecorder.Seen.Last());
        }

        // Copilot review of #757: the platform computes the base columns in the record's own main operation, from the
        // amount the request wrote. A deep-inserted child whose handler changes the parent's amount runs after the
        // parent's PostOperation (vela#785), so that Target keeps 1000 and its base 2000. Since #785 these two tests pin
        // the order, not the computation from the record's own write: the nested state change test below guards that.
        [Fact]
        public void A_nested_change_of_the_amount_leaves_the_target_as_the_request_wrote_it()
        {
            Assert.Equal("creditlimit:1000,creditlimit_base:2000,exchangerate:0.5", DeepInsertWithTask("raise"));
        }

        // Copilot review of #757: a child that clears the parent's amount does not drop the base from its Target (it runs
        // after the parent's PostOperation, as above).
        [Fact]
        public void A_nested_clear_of_the_amount_keeps_its_base_in_the_target()
        {
            Assert.Equal("creditlimit:1000,creditlimit_base:2000,exchangerate:0.5", DeepInsertWithTask("clear"));
        }

        // Copilot review of #757: an Update that also changes the state runs the state change nested, after its own
        // write; a SetStateDynamicEntity handler changing the amount there does not change the outer Update's Target.
        [Fact]
        public void A_handler_of_the_nested_state_change_does_not_change_the_update_target()
        {
            ClearRecorded();
            Guid id = Guid.NewGuid();
            PluginPipeline pipeline = PluginPipeline.Empty()
                .Seed(Currency(Euro, 0.5m))
                .Seed(new Entity("account", id)
                {
                    ["creditlimit"] = new Money(100m),
                    ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
                    ["statecode"] = new OptionSetValue(0),
                    ["statuscode"] = new OptionSetValue(1),
                })
                .Register<CreditLimitOnStateChange>()
                .Register<AccountTargetRecorder>();

            pipeline.Service.Update(new Entity("account", id) { ["creditlimit"] = new Money(1000m), ["statecode"] = new OptionSetValue(1) });

            // The nested handler's own Update fires first (depth 2); the outer Update's PostOperation fires last.
            Assert.Equal(
                new[] { "creditlimit:999,creditlimit_base:1998", "creditlimit:1000,creditlimit_base:2000" },
                AccountTargetRecorder.Seen.ToArray());
        }

        private static void ClearRecorded()
        {
            while (AccountTargetRecorder.Seen.TryDequeue(out _))
            {
            }
        }

        private static string DeepInsertWithTask(string subject)
        {
            ClearRecorded();
            PluginPipeline pipeline = PluginPipeline.Empty()
                .Seed(Currency(Euro, 0.5m))
                .WithReferentialRelationship("account", "task", "regardingobjectid")
                .Register<ParentCreditLimitChanger>()
                .Register<AccountTargetRecorder>();
            Entity account = new Entity("account")
            {
                ["creditlimit"] = new Money(1000m),
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            };
            EntityCollection tasks = new EntityCollection();
            tasks.Entities.Add(new FakeTask { Subject = subject });
            account.RelatedEntities[new Relationship("account_tasks")] = tasks;

            pipeline.Service.Create(account);

            // The account's own Create PostOperation fires first; the child's handler Update of the account after it.
            Assert.Equal(2, AccountTargetRecorder.Seen.Count);
            return AccountTargetRecorder.Seen.First();
        }

        // vela#819: an existing record on Dataverse already holds its base values, so a seeded one gets them too.
        [Fact]
        public void Seed_fills_the_base_and_the_rate_from_the_seeded_currency()
        {
            Guid id = Guid.NewGuid();
            InMemoryOrganizationService store = Store().Seed(new Entity("account", id)
            {
                ["creditlimit"] = new Money(1000m),
                ["revenue"] = new Money(300m),
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            Entity saved = Saved(store, id);
            Assert.Equal(2000m, BaseOf(saved));
            Assert.Equal(600m, saved.GetAttributeValue<Money>("revenue_base").Value);
            Assert.Equal(0.5m, saved.GetAttributeValue<decimal>("exchangerate"));
        }

        [Fact]
        public void Seed_fills_the_base_whichever_is_seeded_first()
        {
            Guid listedFirst = Guid.NewGuid(), earlierCall = Guid.NewGuid();
            InMemoryOrganizationService store = new InMemoryOrganizationService()
                .Seed(new Entity("account", earlierCall) { ["creditlimit"] = new Money(10m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });
            Assert.False(Saved(store, earlierCall).Contains("creditlimit_base"));

            store.Seed(
                new Entity("account", listedFirst) { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) },
                Currency(Euro, 0.5m));

            Assert.Equal(2000m, BaseOf(Saved(store, listedFirst)));
            Assert.Equal(20m, BaseOf(Saved(store, earlierCall)));
        }

        // Copilot on #822: the fill no longer reads the security bookkeeping of seeded rows, where a row of another
        // table with the same id replaced the record's entry and the record was skipped when its currency came later.
        [Fact]
        public void A_currency_seeded_later_fills_a_record_whose_id_another_table_reuses()
        {
            Guid shared = Guid.NewGuid();
            InMemoryOrganizationService store = new InMemoryOrganizationService()
                .Seed(new Entity("account", shared) { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) })
                .Seed(new Entity("contact", shared) { ["lastname"] = "Same id" })
                .Seed(Currency(Euro, 0.5m));

            Assert.Equal(2000m, BaseOf(Saved(store, shared)));
        }

        [Fact]
        public void Seed_keeps_a_base_or_a_rate_the_caller_gave()
        {
            Guid withBase = Guid.NewGuid(), withRate = Guid.NewGuid();
            InMemoryOrganizationService store = Store().Seed(
                new Entity("account", withBase) { ["creditlimit"] = new Money(1000m), ["creditlimit_base"] = new Money(1m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) },
                new Entity("account", withRate) { ["creditlimit"] = new Money(1000m), ["revenue"] = new Money(40m), ["exchangerate"] = 4m, ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });

            Assert.Equal(1m, BaseOf(Saved(store, withBase)));
            // A computed column is not a money column of its own: no creditlimit_base_base.
            Assert.False(Saved(store, withBase).Contains("creditlimit_base_base"));
            Assert.Equal(0.5m, Saved(store, withBase).GetAttributeValue<decimal>("exchangerate"));
            // The record's own rate is the one its bases are computed with, as on a record whose currency rate moved.
            Assert.Equal(250m, BaseOf(Saved(store, withRate)));
            Assert.Equal(10m, Saved(store, withRate).GetAttributeValue<Money>("revenue_base").Value);
            Assert.Equal(4m, Saved(store, withRate).GetAttributeValue<decimal>("exchangerate"));
        }

        [Fact]
        public void Seed_computes_with_the_currency_rate_when_the_given_rate_is_not_positive()
        {
            Guid id = Guid.NewGuid();
            InMemoryOrganizationService store = Store().Seed(new Entity("account", id)
            {
                ["creditlimit"] = new Money(1000m),
                ["exchangerate"] = 0m,
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            Assert.Equal(2000m, BaseOf(Saved(store, id)));
            // The given rate itself is kept, as any value set in the seeded row.
            Assert.Equal(0m, Saved(store, id).GetAttributeValue<decimal>("exchangerate"));
        }

        // #822 review: on a transactioncurrency row, transactioncurrencyid is the primary key (a Guid), which an
        // early-bound currency always sets. Reading it as a lookup threw, in Seed (and every later Seed) and in Create.
        [Fact]
        public void A_currency_row_carrying_its_primary_key_is_not_read_as_a_lookup()
        {
            Guid id = Guid.NewGuid(), account = Guid.NewGuid();
            InMemoryOrganizationService store = new InMemoryOrganizationService()
                .Seed(new Entity("transactioncurrency", Euro) { ["transactioncurrencyid"] = Euro, ["exchangerate"] = 0.5m })
                .Seed(new Entity("account", account) { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) });
            store.Create(new Entity("transactioncurrency", id) { ["transactioncurrencyid"] = id, ["exchangerate"] = 2m });

            Assert.Equal(2000m, BaseOf(Saved(store, account)));
        }

        // A rate of another type than decimal is not the record's rate: the currency's is used, and the value kept.
        [Fact]
        public void Seed_reads_a_rate_of_another_type_as_no_rate()
        {
            Guid id = Guid.NewGuid();
            InMemoryOrganizationService store = Store().Seed(new Entity("account", id)
            {
                ["creditlimit"] = new Money(1000m),
                ["exchangerate"] = 4.0d,
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro),
            });

            Assert.Equal(2000m, BaseOf(Saved(store, id)));
            Assert.Equal(4.0d, Saved(store, id)["exchangerate"]);
        }

        [Fact]
        public void Seed_without_a_seeded_currency_keeps_the_row_as_given()
        {
            Guid id = Guid.NewGuid();
            InMemoryOrganizationService store = new InMemoryOrganizationService()
                .Seed(new Entity("account", id) { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) })
                .Seed(Currency(Dollar, 1m), new Entity("account") { ["creditlimit"] = new Money(5m) });

            Assert.False(Saved(store, id).Contains("creditlimit_base"));
            Assert.False(Saved(store, id).Contains("exchangerate"));
            Assert.DoesNotContain(store.GetAll("account"), a => a.Contains("creditlimit_base"));
        }

        // The case reported from vela-agentic: a plugin reading the base of a seeded record from its pre-image.
        [Fact]
        public void A_seeded_record_shows_its_base_in_the_pre_image()
        {
            while (BaseCurrencyRecorder.Seen.TryDequeue(out _))
            {
            }

            Guid id = Guid.NewGuid();
            PluginPipeline pipeline = PluginPipeline.Empty()
                .Seed(Currency(Euro, 0.5m), new Entity("account", id) { ["creditlimit"] = new Money(1000m), ["transactioncurrencyid"] = new EntityReference("transactioncurrency", Euro) })
                .Register<BaseCurrencyRecorder>();

            pipeline.Service.Update(new Entity("account", id) { ["creditlimit"] = new Money(1500m) });

            Assert.Equal(
                "U40 target=creditlimit:1500,creditlimit_base:3000 pre=creditlimit:1000,creditlimit_base:2000,exchangerate:0.5 post=creditlimit:1500,creditlimit_base:3000,exchangerate:0.5",
                BaseCurrencyRecorder.Seen.Last());
        }
    }
}
