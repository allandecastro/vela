using System;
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
    /// Flags <c>ctx.PreImage</c> / <c>ctx.PostImage</c> (and, on Merge, <c>ctx.SubordinatePreImage</c> /
    /// <c>ctx.SubordinatePostImage</c>) in a handler whose step did not capture that image. The
    /// accessor is inherited from the base context (a post-operation context exposes both; a pre context exposes
    /// PreImage), so it compiles and returns <c>null</c> at runtime - a silent footgun. To keep false positives
    /// at zero this fires only in the unambiguous case: the handler is an instance method referenced by exactly
    /// one <c>RegisterStep()</c> chain in the same class (any part of a partial class, in any file), and that chain
    /// has no matching <c>WithPreImage(...)</c> / <c>WithPostImage(...)</c> / <c>WithSubordinate...Image(...)</c>.
    /// Lambda handlers and handlers shared across steps are left alone.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class UncapturedImageAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = DiagnosticIds.UncapturedImage;

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            id: DiagnosticId,
            helpLinkUri: HelpLinks.For(DiagnosticId),
            title: "Image read but not captured by the step",
            messageFormat: "The step bound to this handler captures no {0}; 'ctx.{1}' is inherited from the base context and returns null at runtime. Add .{2}(...) to the step (or read the image it captures).",
            category: "Vela.Usage",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "ctx.PreImage / ctx.PostImage (and ctx.SubordinatePreImage / ctx.SubordinatePostImage on Merge) are populated only when the step captures them with WithPreImage(...) / WithPostImage(...) / WithSubordinatePreImage(...) / WithSubordinatePostImage(...). Reading an uncaptured image compiles (the base context exposes the property) but returns null.");

        // Each typed image property, the step method that captures it, and how the message names it.
        private static readonly (string Property, string Method, string Kind)[] Images =
        {
            ("PreImage", "WithPreImage", "pre-image"),
            ("PostImage", "WithPostImage", "post-image"),
            ("SubordinatePreImage", "WithSubordinatePreImage", "subordinate pre-image"),
            ("SubordinatePostImage", "WithSubordinatePostImage", "subordinate post-image"),
        };

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterCompilationStartAction(start =>
            {
                INamedTypeSymbol? contextType = start.Compilation.GetTypeByMetadataName("Vela.Context.ILocalPluginContext");
                INamedTypeSymbol? fluent = start.Compilation.GetTypeByMetadataName("Vela.Steps.IFluentStep");
                if (contextType is null || fluent is null)
                {
                    return;
                }

                var perTypeBindings = new ConcurrentDictionary<INamedTypeSymbol, IReadOnlyDictionary<ISymbol, (int Chains, HashSet<string> Captured)>>(SymbolEqualityComparer.Default);
                // SimpleMemberAccess covers ctx.PreImage; MemberBinding covers the null-conditional ctx?.PreImage
                // (the name sits in a member-binding node whose receiver is the enclosing conditional access).
                start.RegisterSyntaxNodeAction(
                    nodeContext => AnalyzeAccess(nodeContext, contextType, fluent, perTypeBindings),
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxKind.MemberBindingExpression);
            });
        }

        private static void AnalyzeAccess(SyntaxNodeAnalysisContext context, INamedTypeSymbol contextType, INamedTypeSymbol fluent, ConcurrentDictionary<INamedTypeSymbol, IReadOnlyDictionary<ISymbol, (int Chains, HashSet<string> Captured)>> perTypeBindings)
        {
            SimpleNameSyntax nameSyntax;
            ExpressionSyntax receiver;
            switch (context.Node)
            {
                case MemberAccessExpressionSyntax ma:
                    nameSyntax = ma.Name;
                    receiver = ma.Expression;
                    break;
                case MemberBindingExpressionSyntax mb when mb.Parent?.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is ConditionalAccessExpressionSyntax conditional:
                    nameSyntax = mb.Name;
                    receiver = conditional.Expression;
                    break;
                default:
                    return;
            }

            string name = nameSyntax.Identifier.ValueText;
            int image = Array.FindIndex(Images, i => i.Property == name);
            if (image < 0)
            {
                return;
            }

            // Only a property access on a Vela context (not ctx.PreImageAs<T>(), not an unrelated PreImage).
            if (context.SemanticModel.GetSymbolInfo(context.Node, context.CancellationToken).Symbol is not IPropertySymbol)
            {
                return;
            }

            ITypeSymbol? receiverType = context.SemanticModel.GetTypeInfo(receiver, context.CancellationToken).Type;
            if (receiverType is null || !ImplementsContext(receiverType, contextType))
            {
                return;
            }

            MethodDeclarationSyntax? handler = context.Node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
            if (handler is null
                || context.SemanticModel.GetDeclaredSymbol(handler, context.CancellationToken) is not IMethodSymbol handlerSymbol
                || handlerSymbol.ContainingType is not INamedTypeSymbol owningType)
            {
                return;
            }

            IReadOnlyDictionary<ISymbol, (int Chains, HashSet<string> Captured)> bindings = perTypeBindings.GetOrAdd(
                owningType, ot => BuildHandlerBindings(ot, context.SemanticModel, fluent, context.CancellationToken));

            if (!bindings.TryGetValue(handlerSymbol, out (int Chains, HashSet<string> Captured) binding) || binding.Chains != 1)
            {
                return;
            }

            (string property, string method, string kind) = Images[image];
            if (!binding.Captured.Contains(method))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, nameSyntax.GetLocation(), kind, property, method));
            }
        }

        // Scans a type once (every part of a partial type), mapping each method-group handler bound by a
        // RegisterStep()...Handle(handler) chain to the number of chains that own it and the image capture methods
        // (WithPreImage, ...) those chains declare.
        private static IReadOnlyDictionary<ISymbol, (int Chains, HashSet<string> Captured)> BuildHandlerBindings(
            INamedTypeSymbol owningType, SemanticModel currentModel, INamedTypeSymbol fluent, CancellationToken cancellationToken)
        {
            var result = new Dictionary<ISymbol, (int Chains, HashSet<string> Captured)>(SymbolEqualityComparer.Default);
            foreach ((TypeDeclarationSyntax declaration, SemanticModel model) in FluentStep.TypeDeclarations(owningType, currentModel, cancellationToken))
            foreach (InvocationExpressionSyntax handleCall in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (handleCall.Expression is not MemberAccessExpressionSyntax handleMember || handleMember.Name.Identifier.ValueText != "Handle")
                {
                    continue;
                }

                ArgumentSyntax? handlerArg = handleCall.ArgumentList.Arguments.FirstOrDefault();
                if (handlerArg is null)
                {
                    continue;
                }

                if (FluentStep.BoundHandler(model, handlerArg.Expression, cancellationToken) is not IMethodSymbol bound
                    || !FluentStep.IsFluentMethod(model, handleCall, fluent, cancellationToken))
                {
                    continue;
                }

                (int Chains, HashSet<string> Captured) existing = result.TryGetValue(bound, out (int Chains, HashSet<string> Captured) e)
                    ? e
                    : (0, new HashSet<string>(StringComparer.Ordinal));
                foreach ((string _, string method, string _) in Images)
                {
                    if (FluentStep.SpineHasCall(handleMember.Expression, method))
                    {
                        existing.Captured.Add(method);
                    }
                }

                result[bound] = (existing.Chains + 1, existing.Captured);
            }

            return result;
        }

        private static bool ImplementsContext(ITypeSymbol type, INamedTypeSymbol contextType)
            => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, contextType)
                || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, contextType));
    }
}
