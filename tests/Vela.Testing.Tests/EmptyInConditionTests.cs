using System;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace Vela.Testing.Tests
{
    // vela#701: an In or NotIn condition with no values is refused by Dataverse, whatever the rows (verified live,
    // QueryExpression and FetchXML alike, 2026-12-28): 0x80040203 "The value passed for ConditionOperator.In is empty".
    public sealed class EmptyInConditionTests
    {
        private static InMemoryOrganizationService Service()
        {
            InMemoryOrganizationService service = new InMemoryOrganizationService()
                .WithReferentialRelationship("account", "contact", "parentcustomerid");
            service.Create(new Entity("account") { ["name"] = "Zava" });
            return service;
        }

        public static TheoryData<ConditionOperator> Operators => new TheoryData<ConditionOperator> { ConditionOperator.In, ConditionOperator.NotIn };

        [Theory]
        [MemberData(nameof(Operators))]
        public void A_query_expression_condition_with_no_values_is_refused(ConditionOperator op)
        {
            QueryExpression query = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
            query.Criteria.AddCondition(new ConditionExpression("accountid", op, Array.Empty<object>()));

            FaultException<OrganizationServiceFault> ex = Assert.Throws<FaultException<OrganizationServiceFault>>(() => Service().RetrieveMultiple(query));

            Assert.Equal(unchecked((int)0x80040203), ex.Detail.ErrorCode);
            Assert.StartsWith($"The value passed for ConditionOperator.{op} is empty. Attribute Name: accountid", ex.Detail.Message);
        }

        // The table holds no row the condition could be evaluated on: the query is still refused.
        [Fact]
        public void A_condition_with_no_values_is_refused_on_an_empty_table_and_in_a_link()
        {
            QueryExpression query = new QueryExpression("contact") { ColumnSet = new ColumnSet("lastname") };
            query.Criteria.AddCondition(new ConditionExpression("contactid", ConditionOperator.In, Array.Empty<object>()));
            Assert.Throws<FaultException<OrganizationServiceFault>>(() => Service().RetrieveMultiple(query));

            QueryExpression linked = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
            LinkEntity link = linked.AddLink("contact", "accountid", "parentcustomerid", JoinOperator.LeftOuter);
            FilterExpression nested = new FilterExpression(LogicalOperator.Or);
            nested.AddCondition(new ConditionExpression("contactid", ConditionOperator.NotIn, Array.Empty<object>()));
            link.LinkCriteria.AddFilter(nested);
            Assert.Throws<FaultException<OrganizationServiceFault>>(() => Service().RetrieveMultiple(linked));
        }

        [Fact]
        public void A_fetch_condition_with_no_values_is_refused()
        {
            FetchExpression fetch = new FetchExpression(
                "<fetch><entity name='account'><attribute name='name'/><filter><condition attribute='accountid' operator='in'/></filter></entity></fetch>");

            FaultException<OrganizationServiceFault> ex = Assert.Throws<FaultException<OrganizationServiceFault>>(() => Service().RetrieveMultiple(fetch));

            Assert.Equal(unchecked((int)0x80040203), ex.Detail.ErrorCode);
        }

        // #799 review, verified live: inside an any / not any / all / not all link (a link-entity within a filter) too.
        [Theory]
        [InlineData("any")]
        [InlineData("not any")]
        [InlineData("all")]
        [InlineData("not all")]
        public void A_condition_with_no_values_is_refused_inside_an_any_all_link(string linkType)
        {
            FetchExpression fetch = new FetchExpression(
                "<fetch><entity name='account'><attribute name='name'/><filter>" +
                $"<link-entity name='contact' from='parentcustomerid' to='accountid' link-type='{linkType}'>" +
                "<filter><condition attribute='contactid' operator='in'/></filter></link-entity></filter></entity></fetch>");

            FaultException<OrganizationServiceFault> ex = Assert.Throws<FaultException<OrganizationServiceFault>>(() => Service().RetrieveMultiple(fetch));

            Assert.Equal(unchecked((int)0x80040203), ex.Detail.ErrorCode);
        }

        [Fact]
        public void A_condition_with_values_still_runs()
        {
            InMemoryOrganizationService service = Service();
            QueryExpression query = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
            query.Criteria.AddCondition(new ConditionExpression("accountid", ConditionOperator.NotIn, new object[] { Guid.NewGuid() }));

            Assert.Single(service.RetrieveMultiple(query).Entities);
        }
    }
}
