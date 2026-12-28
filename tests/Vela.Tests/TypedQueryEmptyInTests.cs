using System;
using System.Linq;
using Microsoft.Xrm.Sdk.Query;
using Vela.Querying;
using Vela.Testing;
using Vela.Tests.TestSupport;
using Xunit;

namespace Vela.Tests;

// vela#701: Dataverse refuses an In or NotIn condition with no values (0x80040203, verified live), and the harness
// refuses it too. The typed builders give an empty sequence its set meaning instead: In matches no row, NotIn every
// row. Run against the harness, which would fault if an empty In reached it.
public sealed class TypedQueryEmptyInTests
{
    private static InMemoryOrganizationService Accounts()
    {
        InMemoryOrganizationService crm = new InMemoryOrganizationService();
        crm.Create(new TestAccount { Name = "Contoso" });
        crm.Create(new TestAccount { Name = "Zava" });
        crm.Create(new TestAccount());
        return crm;
    }

    private static string[] Names(InMemoryOrganizationService crm, QueryExpression query) =>
        crm.RetrieveMultiple(query).Entities.Select(e => e.GetAttributeValue<string>("name") ?? "(null)").OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public void WhereIn_with_no_values_matches_no_row()
    {
        QueryExpression query = Query.For<TestAccount>().Select(a => a.Name).WhereIn(a => a.Name, Array.Empty<string>()).Build();

        Assert.Empty(Names(Accounts(), query));
    }

    // NotIn matches a null value (verified live), so NotIn of nothing matches every row, the one without a name included.
    [Fact]
    public void WhereNotIn_with_no_values_matches_every_row()
    {
        QueryExpression query = Query.For<TestAccount>().Select(a => a.Name).WhereNotIn(a => a.Name, Enumerable.Empty<string>()).Build();

        Assert.Equal(new[] { "(null)", "Contoso", "Zava" }, Names(Accounts(), query));
    }

    // Inside an Or filter, In of nothing is a false branch and NotIn of nothing a true one.
    [Fact]
    public void In_and_NotIn_with_no_values_keep_their_meaning_inside_an_or_filter()
    {
        QueryExpression inQuery = Query.For<TestAccount>().Select(a => a.Name)
            .WhereAny(f => f.Condition(a => a.Name, ConditionOperator.Equal, "Zava").ConditionIn(a => a.Name, Array.Empty<string>()))
            .Build();
        QueryExpression notInQuery = Query.For<TestAccount>().Select(a => a.Name)
            .WhereAny(f => f.Condition(a => a.Name, ConditionOperator.Equal, "Zava").ConditionNotIn(a => a.Name, Array.Empty<string>()))
            .Build();

        InMemoryOrganizationService crm = Accounts();
        Assert.Equal(new[] { "Zava" }, Names(crm, inQuery));
        Assert.Equal(new[] { "(null)", "Contoso", "Zava" }, Names(crm, notInQuery));
    }

    [Fact]
    public void A_link_WhereIn_with_no_values_never_sends_an_empty_in()
    {
        QueryExpression query = Query.For<TestAccount>()
            .Link<TestAccount>(a => a.AccountId, p => p.AccountId, JoinOperator.Inner, "p",
                link => link.WhereIn(p => p.Name, Array.Empty<string>()).WhereNotIn(p => p.Name, Array.Empty<string>()))
            .Build();

        FilterExpression criteria = Assert.Single(query.LinkEntities).LinkCriteria;
        Assert.Empty(criteria.Conditions);
        Assert.Equal(new[] { LogicalOperator.And, LogicalOperator.Or }, criteria.Filters.Select(f => f.FilterOperator).ToArray());
        Assert.All(criteria.Filters, f => Assert.Equal(
            new[] { ConditionOperator.Null, ConditionOperator.NotNull },
            f.Conditions.Select(c => c.Operator).ToArray()));
        Assert.Empty(Names(Accounts(), query));
    }

    [Fact]
    public void WhereIn_with_values_is_one_in_condition()
    {
        QueryExpression query = Query.For<TestAccount>().Select(a => a.Name).WhereIn(a => a.Name, new[] { "Zava" }).Build();

        ConditionExpression condition = Assert.Single(query.Criteria.Conditions);
        Assert.Equal(ConditionOperator.In, condition.Operator);
        Assert.Equal(new[] { "Zava" }, Names(Accounts(), query));
    }
}
