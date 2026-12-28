using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Vela.Analyzers
{
    /// <summary>
    /// Flags a handler bound with <c>.Handle(...)</c> on more than one image-capturing step in the same plugin. The
    /// generated typed step context is named after the handler (<c>{Handler}Context</c>), so two such steps sharing a
    /// handler would need two different contexts under the same name, whatever the handler's parameter type. Give each
    /// image-capturing step its own handler and share the logic through a method or a service.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class SingleStepPerTypedContextHandlerAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = DiagnosticIds.SingleStepPerTypedContextHandler;

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            id: DiagnosticId,
            helpLinkUri: HelpLinks.For(DiagnosticId),
            title: "Typed-context handler must bind a single step",
            messageFormat: "Handler '{0}' is bound on more than one image-capturing step; its generated typed context needs one step per handler: give each step its own handler, and share the logic through a method or a service that takes the step's message context or ILocalPluginContext",
            category: "Vela.Usage",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "The generated typed step context is named after the handler, so a handler reused across image-capturing steps would collide. Use a distinct handler per image-capturing step.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterCompilationStartAction(start =>
            {
                INamedTypeSymbol? fluent = start.Compilation.GetTypeByMetadataName("Vela.Steps.IFluentStep");
                if (fluent is null)
                {
                    return;
                }

                // Per-type cache of the scan across every part of a partial class: each part is analysed on its own and
                // reports the occurrences it holds, so without it a type in N parts would be scanned N times.
                var perType = new ConcurrentDictionary<INamedTypeSymbol, IReadOnlyDictionary<string, List<ExpressionSyntax>>>(SymbolEqualityComparer.Default);
                start.RegisterSyntaxNodeAction(nodeContext => AnalyzeClass(nodeContext, fluent, perType), SyntaxKind.ClassDeclaration);
            });
        }

        private static void AnalyzeClass(SyntaxNodeAnalysisContext context, INamedTypeSymbol fluent, ConcurrentDictionary<INamedTypeSymbol, IReadOnlyDictionary<string, List<ExpressionSyntax>>> perType)
        {
            ClassDeclarationSyntax declaration = (ClassDeclarationSyntax)context.Node;
            if (context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not INamedTypeSymbol type)
            {
                return;
            }

            IReadOnlyDictionary<string, List<ExpressionSyntax>> byHandler = perType.GetOrAdd(
                type, t => CollectHandlers(t, context.SemanticModel, fluent, context.CancellationToken));

            foreach (KeyValuePair<string, List<ExpressionSyntax>> entry in byHandler)
            {
                if (entry.Value.Count < 2)
                {
                    continue;
                }

                // Each part of a partial class reports the occurrences it declares; the other parts report theirs.
                foreach (ExpressionSyntax occurrence in entry.Value)
                {
                    if (occurrence.SyntaxTree == declaration.SyntaxTree && declaration.Span.Contains(occurrence.Span))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(Rule, occurrence.GetLocation(), entry.Key));
                    }
                }
            }
        }

        // The handler-name occurrences of image-capturing steps in a class, across every part of a partial class: a
        // step registered in one file and another in a second file can share a handler.
        private static IReadOnlyDictionary<string, List<ExpressionSyntax>> CollectHandlers(
            INamedTypeSymbol type, SemanticModel currentModel, INamedTypeSymbol fluent, CancellationToken cancellationToken)
        {
            Dictionary<string, List<ExpressionSyntax>> byHandler = new Dictionary<string, List<ExpressionSyntax>>(System.StringComparer.Ordinal);
            foreach ((TypeDeclarationSyntax declaration, SemanticModel model) in FluentStep.TypeDeclarations(type, currentModel, cancellationToken))
            foreach (InvocationExpressionSyntax invocation in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                // Only this class's own steps: the generated context nests in the class that registers the step, so a
                // nested plugin's handlers live in a different scope and never collide with this one's (a container
                // class holding two plugins that both use OnUpdate is fine).
                if (!FluentStep.IsHandleCall(invocation, out MemberAccessExpressionSyntax member, out ExpressionSyntax argument) ||
                    invocation.FirstAncestorOrSelf<ClassDeclarationSyntax>() != declaration)
                {
                    continue;
                }

                string? handlerName = FluentStep.MethodGroupName(argument); // a lambda -> no generated context

                if (handlerName is null || !ChainCapturesTypedImage(member.Expression) ||
                    !FluentStep.IsFluentMethod(model, invocation, fluent, cancellationToken))
                {
                    continue;
                }

                if (!byHandler.TryGetValue(handlerName, out List<ExpressionSyntax>? occurrences))
                {
                    occurrences = new List<ExpressionSyntax>();
                    byHandler[handlerName] = occurrences;
                }

                occurrences.Add(argument);
            }

            return byHandler;
        }

        // True when the fluent chain preceding .Handle(...) captures a typed image (a With...Image call with
        // at least one column-selector lambda), i.e. a generated typed context would be emitted for this step.
        private static bool ChainCapturesTypedImage(ExpressionSyntax? receiver)
        {
            foreach (ChainCall call in FluentStep.Spine(receiver))
            {
                if (call.MethodName is "WithPreImage" or "WithPostImage" or "WithSubordinatePreImage" or "WithSubordinatePostImage" &&
                    call.Arguments.Any(a => a.Expression is LambdaExpressionSyntax))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
