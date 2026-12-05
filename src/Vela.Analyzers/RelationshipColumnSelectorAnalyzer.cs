using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Vela.Analyzers
{
    /// <summary>
    /// Flags a generated relationship navigation property (one carrying <c>[RelationshipSchemaName(...)]</c>) used
    /// where a column is expected - a column selector such as <c>FilterOn</c>, <c>Select</c>, <c>Where</c>,
    /// <c>WhereIn</c> / <c>WhereNotIn</c>, a filter-builder <c>Condition</c>, <c>OrderBy</c>, a join key of <c>Link</c> /
    /// <c>WhereRelated</c>, <c>GroupBy</c> and the aggregates, <c>WithPreImage</c> / <c>WithPostImage</c>, the typed reads
    /// <c>Retrieve&lt;T&gt;</c> / <c>RetrieveByKey&lt;T&gt;</c>, or the <c>Contains</c> / <c>GetFormattedValue</c> /
    /// <c>HasChanged</c> helpers. A relationship is not a column: at runtime the
    /// resolver rejects it (it would otherwise silently build a bogus column from the property name). Load related
    /// records with a relationship-aware read or a deep insert instead.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class RelationshipColumnSelectorAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = DiagnosticIds.RelationshipColumnSelector;

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            id: DiagnosticId,
            helpLinkUri: HelpLinks.For(DiagnosticId),
            title: "Relationship used as a column",
            messageFormat: "'{0}' is a relationship, not a column; it cannot be used in {1}",
            category: "Vela.Usage",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "A generated relationship navigation property is not a storable column. Using it in a column selector (FilterOn, Select, Where, WhereIn, Condition, OrderBy, Link, GroupBy, an aggregate, WithPreImage/WithPostImage, Retrieve/RetrieveByKey, Contains, HasChanged, ...) fails at runtime. Load related records with a relationship-aware read or deep insert.");

        // The column-selector methods of Vela's step builder, typed query (TypedQuery<T>, TypedLink<T>, the filter
        // builder, the QueryExpression extensions and the aggregate executors), typed reads and the entity/change
        // helpers: each resolves its selector through the runtime column resolver, which rejects a relationship.
        // Include (the relationship selector) is deliberately absent.
        private static readonly ImmutableHashSet<string> SelectorMethods = ImmutableHashSet.Create(
            // Step builder
            "FilterOn", "WithPreImage", "WithPostImage", "WithSubordinatePreImage", "WithSubordinatePostImage",
            // Typed query: columns, conditions, order and joins
            "Select", "Where", "WhereAll", "WhereAny", "WhereColumns", "WhereIn", "WhereNotIn", "WhereLink", "WhereRelated",
            "Condition", "ConditionIn", "ConditionNotIn", "OrderBy", "OrderByDescending", "Link",
            // Typed query: grouping and aggregates (MinScalar / MaxScalar select a value type or Money, which a
            // navigation property never is, so they cannot receive one)
            "GroupBy", "Count", "Sum", "Average", "Min", "Max", "CountColumnDistinct", "RowAggregate",
            "CountScalar", "SumScalar", "AverageScalar",
            // Typed reads and the entity / change helpers
            "Retrieve", "RetrieveByKey", "Contains", "ContainsAny", "GetFormattedValue", "HasChanged", "HasAnyChanged");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterCompilationStartAction(start =>
            {
                // Gate on a Vela marker type so we do not resolve symbols for every LINQ Select/Where/OrderBy in a
                // compilation that does not reference Vela at all (the namespace filter still runs per invocation,
                // but only after this cheap up-front check clears).
                if (start.Compilation.GetTypeByMetadataName("Vela.Steps.IFluentStep") is null)
                {
                    return;
                }

                start.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
            });
        }

        private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
        {
            InvocationExpressionSyntax invocation = (InvocationExpressionSyntax)context.Node;
            if (invocation.Expression is not MemberAccessExpressionSyntax member)
            {
                return;
            }

            string methodName = member.Name.Identifier.ValueText;
            if (!SelectorMethods.Contains(methodName))
            {
                return;
            }

            // Only Vela's own selectors - never ordinary LINQ Select/Where/OrderBy on IEnumerable.
            if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method ||
                !IsVelaNamespace(method.ContainingType?.ContainingNamespace))
            {
                return;
            }

            foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
            {
                if (argument.Expression is not LambdaExpressionSyntax lambda)
                {
                    continue;
                }

                ExpressionSyntax? body = UnwrapLambdaBody(lambda);
                if (body is not MemberAccessExpressionSyntax navAccess)
                {
                    continue;
                }

                if (context.SemanticModel.GetSymbolInfo(navAccess, context.CancellationToken).Symbol is IPropertySymbol property &&
                    IsRelationshipNav(property))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Rule, navAccess.GetLocation(), property.Name, methodName));
                }
            }
        }

        private static ExpressionSyntax? UnwrapLambdaBody(LambdaExpressionSyntax lambda)
            => lambda.Body is ExpressionSyntax body ? FluentStep.UnwrapConversions(body) : null;

        private static bool IsRelationshipNav(IPropertySymbol property) =>
            property.GetAttributes().Any(a => a.AttributeClass?.Name == "RelationshipSchemaNameAttribute");

        private static bool IsVelaNamespace(INamespaceSymbol? ns)
        {
            for (INamespaceSymbol? current = ns; current is not null && !current.IsGlobalNamespace; current = current.ContainingNamespace)
            {
                if (current.Name == "Vela" && (current.ContainingNamespace?.IsGlobalNamespace ?? false))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
