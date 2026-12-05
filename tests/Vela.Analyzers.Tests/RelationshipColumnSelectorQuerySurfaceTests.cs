using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using Verify = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.RelationshipColumnSelectorAnalyzer>;

namespace Vela.Analyzers.Tests;

// VELA010 over the whole typed-query surface (WhereIn, conditions, joins, grouping, aggregates, the entity and change
// helpers). The harness mirrors the real Vela.Plugins signatures (Expression<Func<TEntity, object?>> selectors with
// TEntity : Entity, the extension-method receivers, generic value parameters) and the real generated model shape (a
// navigation carrying Microsoft.Xrm.Sdk.RelationshipSchemaNameAttribute), so a selector the real API accepts is
// exercised the way a consumer writes it.
public sealed class RelationshipColumnSelectorQuerySurfaceTests
{
    private const string Harness = @"
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace Microsoft.Xrm.Sdk
{
    public class Entity { }
    public interface IOrganizationService { }
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class RelationshipSchemaNameAttribute : Attribute { public RelationshipSchemaNameAttribute(string schemaName) { } }
}

namespace Microsoft.Xrm.Sdk.Query
{
    public enum ConditionOperator { Equal, Null, In }
    public enum JoinOperator { Inner, Any }
    public sealed class QueryExpression { public QueryExpression(string entityName) { } }
    public sealed class LinkEntity { }
}

namespace Acme
{
    using Microsoft.Xrm.Sdk;
    public sealed class Contact : Entity { public Guid ContactId { get; set; } }
    public sealed class Account : Entity
    {
        public string? Name { get; set; }
        [RelationshipSchemaName(""account_primary_contact"")]
        public Contact? Owner { get; set; }
    }
}

namespace Vela.Steps { public interface IFluentStep { } }

namespace Vela.Querying
{
    using Microsoft.Xrm.Sdk;
    using Microsoft.Xrm.Sdk.Query;

    public static class Query { public static TypedQuery<TEntity> For<TEntity>() where TEntity : Entity => new TypedQuery<TEntity>(); }

    public sealed class TypedQuery<TEntity> where TEntity : Entity
    {
        public TypedQuery<TEntity> Where(Expression<Func<TEntity, object?>> column, ConditionOperator conditionOperator, params object[] values) => this;
        public TypedQuery<TEntity> WhereIn<TValue>(Expression<Func<TEntity, object?>> column, IEnumerable<TValue> values) => this;
        public TypedQuery<TEntity> WhereNotIn<TValue>(Expression<Func<TEntity, object?>> column, IEnumerable<TValue> values) => this;
        public TypedQuery<TEntity> WhereAll(Action<TypedFilterBuilder<TEntity>> configure) => this;
        public TypedQuery<TEntity> WhereLink<TLinked>(string alias, Expression<Func<TLinked, object?>> column, ConditionOperator conditionOperator, params object[] values) where TLinked : Entity => this;
        public TypedQuery<TEntity> WhereRelated<TTo>(Expression<Func<TEntity, object?>> fromAttribute, Expression<Func<TTo, object?>> toAttribute, JoinOperator anyAllOperator, Action<TypedLink<TTo>>? configure = null) where TTo : Entity => this;
        public TypedQuery<TEntity> Link<TTo>(Expression<Func<TEntity, object?>> fromAttribute, Expression<Func<TTo, object?>> toAttribute, JoinOperator joinOperator = JoinOperator.Inner, string? alias = null, Action<TypedLink<TTo>>? configure = null) where TTo : Entity => this;
        public TypedQuery<TEntity> GroupBy(Expression<Func<TEntity, object?>> column, string alias) => this;
        public TypedQuery<TEntity> Count(Expression<Func<TEntity, object?>> column, string alias) => this;
        public TypedQuery<TEntity> Sum(Expression<Func<TEntity, object?>> column, string alias) => this;
        public TypedQuery<TEntity> Average(Expression<Func<TEntity, object?>> column, string alias) => this;
        public TypedQuery<TEntity> Min(Expression<Func<TEntity, object?>> column, string alias) => this;
        public TypedQuery<TEntity> Max(Expression<Func<TEntity, object?>> column, string alias) => this;
        public TypedQuery<TEntity> CountColumnDistinct(Expression<Func<TEntity, object?>> column, string alias) => this;
        public TypedQuery<TEntity> RowAggregate(Expression<Func<TEntity, object?>> column, string alias, string function) => this;
    }

    public sealed class TypedLink<TTo> where TTo : Entity
    {
        public TypedLink<TTo> WhereIn<TValue>(Expression<Func<TTo, object?>> column, IEnumerable<TValue> values) => this;
        public TypedLink<TTo> WhereNotIn<TValue>(Expression<Func<TTo, object?>> column, IEnumerable<TValue> values) => this;
    }

    public sealed class TypedFilterBuilder<TEntity> where TEntity : Entity
    {
        public TypedFilterBuilder<TEntity> Condition(Expression<Func<TEntity, object?>> column, ConditionOperator conditionOperator, params object[] values) => this;
        public TypedFilterBuilder<TEntity> ConditionIn<TValue>(Expression<Func<TEntity, object?>> column, IEnumerable<TValue> values) => this;
        public TypedFilterBuilder<TEntity> ConditionNotIn<TValue>(Expression<Func<TEntity, object?>> column, IEnumerable<TValue> values) => this;
    }

    public static class QueryExpressionExtensions
    {
        public static LinkEntity Link<TFrom, TTo>(this QueryExpression query, Expression<Func<TFrom, object?>> fromAttribute, Expression<Func<TTo, object?>> toAttribute, JoinOperator joinOperator = JoinOperator.Inner, string? alias = null, params Expression<Func<TTo, object?>>[] columns)
            where TFrom : Entity where TTo : Entity => new LinkEntity();
    }

    public static class TypedQueryExecution
    {
        public static int CountScalar<TEntity>(this TypedQuery<TEntity> query, IOrganizationService service, Expression<Func<TEntity, object?>> column) where TEntity : Entity => 0;
        public static decimal? SumScalar<TEntity>(this TypedQuery<TEntity> query, IOrganizationService service, Expression<Func<TEntity, object?>> column) where TEntity : Entity => null;
        public static decimal? AverageScalar<TEntity>(this TypedQuery<TEntity> query, IOrganizationService service, Expression<Func<TEntity, object?>> column) where TEntity : Entity => null;
    }

    public static class EntityAttributeExtensions
    {
        public static bool Contains<TEntity>(this TEntity entity, Expression<Func<TEntity, object?>> attribute) where TEntity : Entity => false;
        public static bool ContainsAny<TEntity>(this TEntity entity, params Expression<Func<TEntity, object?>>[] attributes) where TEntity : Entity => false;
        public static string? GetFormattedValue<TEntity>(this TEntity entity, Expression<Func<TEntity, object?>> attribute) where TEntity : Entity => null;
    }
}

namespace Vela.Context
{
    using Microsoft.Xrm.Sdk;
    public interface ILocalPluginContext { }
    public static class PluginContextExtensions
    {
        public static bool HasChanged<TEntity>(this ILocalPluginContext context, Expression<Func<TEntity, object?>> attribute, string preImageAlias = ""PreImage"") where TEntity : Entity => false;
        public static bool HasAnyChanged<TEntity>(this ILocalPluginContext context, params Expression<Func<TEntity, object?>>[] attributes) where TEntity : Entity => false;
    }
}

namespace Demo
{
    using System.Linq;
    using Acme;
    using Microsoft.Xrm.Sdk;
    using Microsoft.Xrm.Sdk.Query;
    using Vela.Context;
    using Vela.Querying;

    public class Use
    {
        public void M(IOrganizationService service, ILocalPluginContext context, Account account, Guid[] ids)
        {
            BODY;
        }
    }
}
";

    private static string Code(string body) => Harness.Replace("BODY", body);

    // Each column-selector method of the real typed-query surface, with the relationship nav (marked) in its selector.
    [Theory]
    [InlineData("Query.For<Account>().WhereIn(a => {|#0:a.Owner|}, ids)", "WhereIn")]
    [InlineData("Query.For<Account>().WhereNotIn(a => {|#0:a.Owner|}, ids)", "WhereNotIn")]
    [InlineData("Query.For<Account>().WhereLink<Account>(\"p\", a => {|#0:a.Owner|}, ConditionOperator.Null)", "WhereLink")]
    [InlineData("Query.For<Account>().WhereRelated<Contact>(a => {|#0:a.Owner|}, c => c.ContactId, JoinOperator.Any)", "WhereRelated")]
    [InlineData("Query.For<Account>().Link<Contact>(a => {|#0:a.Owner|}, c => c.ContactId)", "Link")]
    [InlineData("new QueryExpression(\"account\").Link<Account, Contact>(a => {|#0:a.Owner|}, c => c.ContactId)", "Link")]
    [InlineData("Query.For<Account>().WhereAll(f => f.Condition(a => {|#0:a.Owner|}, ConditionOperator.Null))", "Condition")]
    [InlineData("Query.For<Account>().WhereAll(f => f.ConditionIn(a => {|#0:a.Owner|}, ids))", "ConditionIn")]
    [InlineData("Query.For<Account>().WhereAll(f => f.ConditionNotIn(a => {|#0:a.Owner|}, ids))", "ConditionNotIn")]
    [InlineData("Query.For<Contact>().Link<Account>(c => c.ContactId, a => a.Name, configure: l => l.WhereIn(a => {|#0:a.Owner|}, ids))", "WhereIn")]
    [InlineData("Query.For<Contact>().Link<Account>(c => c.ContactId, a => a.Name, configure: l => l.WhereNotIn(a => {|#0:a.Owner|}, ids))", "WhereNotIn")]
    [InlineData("Query.For<Account>().GroupBy(a => {|#0:a.Owner|}, \"g\")", "GroupBy")]
    [InlineData("Query.For<Account>().Count(a => {|#0:a.Owner|}, \"n\")", "Count")]
    [InlineData("Query.For<Account>().Sum(a => {|#0:a.Owner|}, \"n\")", "Sum")]
    [InlineData("Query.For<Account>().Average(a => {|#0:a.Owner|}, \"n\")", "Average")]
    [InlineData("Query.For<Account>().Min(a => {|#0:a.Owner|}, \"n\")", "Min")]
    [InlineData("Query.For<Account>().Max(a => {|#0:a.Owner|}, \"n\")", "Max")]
    [InlineData("Query.For<Account>().CountColumnDistinct(a => {|#0:a.Owner|}, \"n\")", "CountColumnDistinct")]
    [InlineData("Query.For<Account>().RowAggregate(a => {|#0:a.Owner|}, \"n\", \"CountChildren\")", "RowAggregate")]
    [InlineData("Query.For<Account>().CountScalar(service, a => {|#0:a.Owner|})", "CountScalar")]
    [InlineData("Query.For<Account>().SumScalar(service, a => {|#0:a.Owner|})", "SumScalar")]
    [InlineData("Query.For<Account>().AverageScalar(service, a => {|#0:a.Owner|})", "AverageScalar")]
    [InlineData("account.Contains(a => {|#0:a.Owner|})", "Contains")]
    [InlineData("account.ContainsAny(a => a.Name, a => {|#0:a.Owner|})", "ContainsAny")]
    [InlineData("account.GetFormattedValue(a => {|#0:a.Owner|})", "GetFormattedValue")]
    [InlineData("context.HasChanged<Account>(a => {|#0:a.Owner|})", "HasChanged")]
    [InlineData("context.HasAnyChanged<Account>(a => {|#0:a.Owner|})", "HasAnyChanged")]
    public async Task A_relationship_in_a_typed_query_selector_is_reported(string body, string method)
        => await Verify.VerifyAnalyzerAsync(Code(body),
            new DiagnosticResult(RelationshipColumnSelectorAnalyzer.DiagnosticId, DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Owner", method));

    // The same calls on a real column stay silent.
    [Theory]
    [InlineData("Query.For<Account>().WhereIn(a => a.Name, ids).GroupBy(a => a.Name, \"g\").Count(a => a.Name, \"n\")")]
    [InlineData("Query.For<Account>().WhereAll(f => f.Condition(a => a.Name, ConditionOperator.Null).ConditionIn(a => a.Name, ids))")]
    [InlineData("account.Contains(a => a.Name)")]
    [InlineData("context.HasChanged<Account>(a => a.Name)")]
    public async Task A_real_column_in_a_typed_query_selector_is_not_reported(string body)
        => await Verify.VerifyAnalyzerAsync(Code(body));

    // Without the Vela.Steps.IFluentStep marker the compilation does not reference Vela.Plugins, so the rule is off.
    [Fact]
    public async Task A_compilation_without_the_Vela_marker_is_not_analyzed()
        => await Verify.VerifyAnalyzerAsync(
            Code("Query.For<Account>().WhereIn(a => a.Owner, ids)").Replace("namespace Vela.Steps { public interface IFluentStep { } }", string.Empty));

    // Same-named LINQ and BCL methods are not Vela selectors.
    [Theory]
    [InlineData("var n = new List<Account>().Count(a => a.Owner != null)")]
    [InlineData("var n = new List<Account>().Min(a => a.Owner == null ? 0 : 1)")]
    [InlineData("var b = new List<Contact?>().Contains(account.Owner)")]
    [InlineData("var g = new List<Account>().GroupBy(a => a.Owner)")]
    public async Task Same_named_LINQ_methods_are_not_reported(string body)
        => await Verify.VerifyAnalyzerAsync(Code(body));
}
