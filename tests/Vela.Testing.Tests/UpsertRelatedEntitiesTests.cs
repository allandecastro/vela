using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Vela.Testing;
using Xunit;

namespace Vela.Testing.Tests
{
    // vela#790: an Upsert carrying RelatedEntities, as Dataverse runs it (verified live, SDK, 2026-12-28). With no match
    // the inner Create is a deep insert: the children are created and linked. With a match the inner Update carries
    // them: a child without an id faults ("Entity Id must be specified for Operation"), a child with one is updated.
    public sealed class UpsertRelatedEntitiesTests
    {
        private static PluginPipeline Pipeline() => PluginPipeline.Empty()
            .WithReferentialRelationship("account", "task", "regardingobjectid");

        private static Entity AccountWithTask(Guid id, Entity task)
        {
            Entity account = new FakeAccount { Id = id, Name = "Zava" };
            account.RelatedEntities[new Relationship("account_tasks")] = new EntityCollection { Entities = { task } };
            return account;
        }

        [Fact]
        public void An_upsert_that_creates_creates_and_links_the_related_records()
        {
            PluginPipeline pipeline = Pipeline();
            Guid id = Guid.NewGuid();

            UpsertResponse response = (UpsertResponse)pipeline.Service.Execute(new UpsertRequest { Target = AccountWithTask(id, new FakeTask { Subject = "Call" }) });

            Assert.True(response.RecordCreated);
            Entity task = Assert.Single(pipeline.GetAll("task"));
            Assert.Equal("Call", task.GetAttributeValue<string>("subject"));
            Assert.Equal(new EntityReference("account", id), task.GetAttributeValue<EntityReference>("regardingobjectid"));
        }

        // A failing child rolls the whole upsert back, as a failing child of a deep insert does.
        [Fact]
        public void A_failing_related_record_rolls_the_upsert_back()
        {
            PluginPipeline pipeline = PluginPipeline.Empty()
                .WithReferentialRelationship("account", "task", "regardingobjectid")
                .Register<DeepInsertChildHandler>();

            Assert.Throws<InvalidPluginExecutionException>(() =>
                pipeline.Service.Execute(new UpsertRequest { Target = AccountWithTask(Guid.NewGuid(), new FakeTask { Subject = "fail" }) }));

            Assert.Empty(pipeline.GetAll("account"));
            Assert.Empty(pipeline.GetAll("task"));
        }

        // The harness does not run a deep update. An upsert that updates while carrying related records fails instead
        // of dropping them, and writes nothing.
        [Fact]
        public void An_upsert_that_updates_with_related_records_fails_instead_of_dropping_them()
        {
            PluginPipeline pipeline = Pipeline();
            Guid id = Guid.NewGuid();
            pipeline.Service.Create(new FakeAccount { Id = id, Name = "Before" });

            Entity account = AccountWithTask(id, new FakeTask { Subject = "Call" });
            account["name"] = "After";
            NotSupportedException ex = Assert.Throws<NotSupportedException>(() => pipeline.Service.Execute(new UpsertRequest { Target = account }));

            Assert.Contains("deep update", ex.Message);
            Assert.Equal("Before", Assert.Single(pipeline.GetAll("account")).GetAttributeValue<string>("name"));
            Assert.Empty(pipeline.GetAll("task"));
        }

        // The same for a plain Update carrying related records.
        [Fact]
        public void An_update_with_related_records_fails_instead_of_dropping_them()
        {
            PluginPipeline pipeline = Pipeline();
            Guid id = Guid.NewGuid();
            pipeline.Service.Create(new FakeAccount { Id = id, Name = "Before" });

            Entity account = AccountWithTask(id, new FakeTask { Subject = "Call" });
            account["name"] = "After";
            Assert.Throws<NotSupportedException>(() => pipeline.Service.Update(account));
            Assert.Throws<NotSupportedException>(() => pipeline.Service.Execute(new UpdateMultipleRequest { Targets = new EntityCollection { EntityName = "account", Entities = { account } } }));

            Assert.Equal("Before", Assert.Single(pipeline.GetAll("account")).GetAttributeValue<string>("name"));
            Assert.Empty(pipeline.GetAll("task"));
        }

        // #798 review: a retrieved record whose related query found nothing carries an empty collection. Its Update
        // changes no related row, so it runs.
        [Fact]
        public void An_update_with_an_empty_related_collection_runs()
        {
            PluginPipeline pipeline = Pipeline();
            Guid id = Guid.NewGuid();
            pipeline.Service.Create(new FakeAccount { Id = id, Name = "Before" });

            Entity account = new FakeAccount { Id = id, Name = "After" };
            account.RelatedEntities[new Relationship("account_tasks")] = new EntityCollection();
            pipeline.Service.Update(account);
            pipeline.Service.Execute(new UpsertRequest { Target = account });

            Assert.Equal("After", Assert.Single(pipeline.GetAll("account")).GetAttributeValue<string>("name"));
        }

        // #798 review: the store without a pipeline (and an elastic table's Upsert, which runs there) behaves the same.
        [Fact]
        public void The_store_alone_runs_the_related_records_of_an_upsert_that_creates_and_refuses_a_deep_update()
        {
            InMemoryOrganizationService store = new InMemoryOrganizationService()
                .WithReferentialRelationship("account", "task", "regardingobjectid");
            Guid id = Guid.NewGuid();

            UpsertResponse created = (UpsertResponse)store.Execute(new UpsertRequest { Target = AccountWithTask(id, new FakeTask { Subject = "Call" }) });

            Assert.True(created.RecordCreated);
            Assert.Equal(new EntityReference("account", id), Assert.Single(store.GetAll("task")).GetAttributeValue<EntityReference>("regardingobjectid"));

            Entity again = AccountWithTask(id, new FakeTask { Subject = "Again" });
            again["name"] = "After";
            Assert.Throws<NotSupportedException>(() => store.Execute(new UpsertRequest { Target = again }));
            Assert.Throws<NotSupportedException>(() => store.Update(again));
            Assert.Equal("Zava", Assert.Single(store.GetAll("account")).GetAttributeValue<string>("name"));
            Assert.Single(store.GetAll("task"));
        }
    }
}
