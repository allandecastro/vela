using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Vela.Analyzers
{
    /// <summary>
    /// Shared recognition of a call on Vela's fluent step builder: an invocation whose method is declared on (or on
    /// a type implementing) <c>Vela.Steps.IFluentStep</c>. Used to scope the step-authoring analyzers so a
    /// same-named method on an unrelated type is ignored. Also hosts the one walk of a fluent chain's receiver
    /// spine (<see cref="Spine"/>) that every analyzer and the generator read a step's trigger, stage and modifiers
    /// through, so they all see the same chain shapes (parentheses, <c>!</c>, property hops).
    /// </summary>
    internal static class FluentStep
    {
        public const string FluentStepMetadataName = "Vela.Steps.IFluentStep";

        public static bool IsFluentMethod(SemanticModel model, InvocationExpressionSyntax invocation, INamedTypeSymbol fluent, System.Threading.CancellationToken cancellationToken)
        {
            if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method)
            {
                return false;
            }

            return ImplementsFluent(method.ContainingType, fluent);
        }

        // The method a `.Handle(X)` argument binds to. When the call resolves to the Handle(Delegate) overload (a handler
        // taking a generated typed context, or any context other than the config's Handle(Action<...>) one), Roslyn
        // leaves Symbol null and reports the method only as a candidate; a single candidate is that method.
        public static IMethodSymbol? BoundHandler(SemanticModel model, ExpressionSyntax handler, System.Threading.CancellationToken cancellationToken)
        {
            SymbolInfo info = model.GetSymbolInfo(handler, cancellationToken);
            return info.Symbol as IMethodSymbol
                ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] as IMethodSymbol : null);
        }

        // Every declaration of a type (each part of a partial type, whatever file it sits in), paired with a semantic
        // model of its tree: the caller's own model for its tree, the compilation's for any other. A plugin split
        // across files registers a step in one part and declares its handler in another, so the handler bindings of
        // a type are read across all of them. The callers cache the result per type and compilation, so a model for
        // another part's tree is asked for once per type. Compilation.GetSemanticModel inside an analyzer is what
        // RS1030 warns about (a fresh model per call is costly); it is deliberate here: a partial type's other parts
        // have no model of their own in this callback, and the per-type cache keeps it to one model per other part.
        public static IEnumerable<(TypeDeclarationSyntax Declaration, SemanticModel Model)> TypeDeclarations(
            INamedTypeSymbol type, SemanticModel current, System.Threading.CancellationToken cancellationToken)
        {
            foreach (SyntaxReference reference in type.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax declaration)
                {
                    continue;
                }

                SemanticModel model = declaration.SyntaxTree == current.SyntaxTree
                    ? current
                    : current.Compilation.GetSemanticModel(declaration.SyntaxTree);
                yield return (declaration, model);
            }
        }

        public static bool ImplementsFluent(ITypeSymbol type, INamedTypeSymbol fluent)
        {
            if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, fluent))
            {
                return true;
            }

            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, fluent))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Every call on the receiver spine of a fluent chain, nearest first: for the receiver
        /// <c>RegisterStep().OnUpdate().PostOperation()</c> it yields <c>PostOperation()</c>, <c>OnUpdate()</c>, then
        /// <c>RegisterStep()</c>. It sees through parentheses and the null-forgiving <c>!</c>, steps over a property
        /// hop (<c>x.Steps.Method()</c>), and stops at the chain root (an unqualified call such as
        /// <c>RegisterStep()</c>, which is yielded too, or anything that is not a call). Argument lambdas are never
        /// entered.
        /// </summary>
        public static IEnumerable<ChainCall> Spine(ExpressionSyntax? receiver)
        {
            ExpressionSyntax? current = receiver;
            while (current is not null)
            {
                switch (current)
                {
                    case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } invocation:
                        yield return new ChainCall(invocation, member.Name);
                        current = member.Expression;
                        break;
                    case InvocationExpressionSyntax { Expression: SimpleNameSyntax name } invocation:
                        yield return new ChainCall(invocation, name);
                        yield break;
                    case MemberAccessExpressionSyntax property:
                        current = property.Expression;
                        break;
                    case ParenthesizedExpressionSyntax parenthesized:
                        current = parenthesized.Expression;
                        break;
                    case PostfixUnaryExpressionSyntax suppressed when suppressed.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                        current = suppressed.Operand;
                        break;
                    default:
                        yield break;
                }
            }
        }

        /// <summary>
        /// The typed trigger of <paramref name="message"/> on the step trigger type: its <c>On{Message}()</c> member
        /// (parameterless, not generic, matched case-insensitively), or null when the message has none. The trigger
        /// interface is generated from the message model, so this reads the model without a second list.
        /// </summary>
        public static string? FindTypedTrigger(ITypeSymbol triggerType, string message)
        {
            string wanted = "On" + message.Trim();
            foreach (ITypeSymbol type in SelfAndInterfaces(triggerType))
            {
                foreach (ISymbol member in type.GetMembers())
                {
                    if (member is IMethodSymbol { Parameters.Length: 0, TypeParameters.Length: 0, IsStatic: false } candidate
                        && candidate.Name != "OnMessage"
                        && string.Equals(candidate.Name, wanted, System.StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate.Name;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// The request name of a typed trigger call, read from its method name (<c>OnAssign</c> -> <c>Assign</c>,
        /// <c>OnSendEmail</c> -> <c>SendEmail</c>), or null when the name is not one of the generated
        /// <c>On{Message}()</c> triggers (<c>TypedTriggers.Messages</c>, shared with the runtime).
        /// </summary>
        public static string? TypedTriggerMessage(string methodName)
        {
            if (methodName.Length <= 2 || !methodName.StartsWith("On", System.StringComparison.Ordinal))
            {
                return null;
            }

            string message = methodName.Substring(2);
            return System.Array.IndexOf(Vela.Steps.TypedTriggers.Messages, message) >= 0 ? message : null;
        }

        private static IEnumerable<ITypeSymbol> SelfAndInterfaces(ITypeSymbol type)
        {
            yield return type;
            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                yield return iface;
            }
        }

        /// <summary>True when a call named <paramref name="methodName"/> sits on the receiver spine.</summary>
        public static bool SpineHasCall(ExpressionSyntax? receiver, string methodName)
        {
            foreach (ChainCall call in Spine(receiver))
            {
                if (call.MethodName == methodName)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Recognises the shape <c>receiver.Handle(handler)</c> (one argument), the terminal call of a step chain.
        /// The caller still checks the symbol (<see cref="IsFluentMethod"/>) before trusting it.
        /// </summary>
        public static bool IsHandleCall(InvocationExpressionSyntax invocation, out MemberAccessExpressionSyntax member, out ExpressionSyntax handler)
        {
            if (invocation.Expression is MemberAccessExpressionSyntax access &&
                access.Name.Identifier.ValueText == "Handle" &&
                invocation.ArgumentList.Arguments.Count == 1)
            {
                member = access;
                handler = invocation.ArgumentList.Arguments[0].Expression;
                return true;
            }

            member = null!;
            handler = null!;
            return false;
        }

        /// <summary>
        /// The method name of a method-group handler (<c>OnUpdate</c> or <c>this.OnUpdate</c>), or null for anything
        /// else (a lambda, an anonymous method, a delegate-typed expression), which gets no generated context.
        /// </summary>
        public static string? MethodGroupName(ExpressionSyntax handler) => handler switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            _ => null,
        };

        /// <summary>The single parameter name of a column-selector lambda (<c>a =&gt; ...</c> or <c>(a) =&gt; ...</c>), or null.</summary>
        public static string? SelectorParameter(LambdaExpressionSyntax lambda) => lambda switch
        {
            SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText,
            ParenthesizedLambdaExpressionSyntax parenthesized when parenthesized.ParameterList.Parameters.Count == 1
                => parenthesized.ParameterList.Parameters[0].Identifier.ValueText,
            _ => null,
        };

        /// <summary>
        /// Sees through leading conversions on a column-selector body: an explicit cast (<c>(object)a.X</c>), an
        /// <c>as</c> (<c>a.X as object</c>), parentheses, and any nesting of them.
        /// </summary>
        public static ExpressionSyntax UnwrapConversions(ExpressionSyntax body)
        {
            while (true)
            {
                switch (body)
                {
                    case CastExpressionSyntax cast:
                        body = cast.Expression;
                        continue;
                    case BinaryExpressionSyntax asExpression when asExpression.IsKind(SyntaxKind.AsExpression):
                        body = asExpression.Left;
                        continue;
                    case ParenthesizedExpressionSyntax parenthesized:
                        body = parenthesized.Expression;
                        continue;
                }

                return body;
            }
        }

        /// <summary>
        /// The request or marker type a type-stated trigger call names: the type argument of <c>On&lt;TRequest&gt;()</c>,
        /// <c>OnAsyncOnly&lt;TRequest&gt;()</c> or <c>OnMessage&lt;TMessage&gt;()</c>, or, for a source extension method
        /// that only forwards to one of them on its receiver (the <c>On{Api}()</c> trigger <c>vela models</c> generates,
        /// <c>=&gt; builder.On&lt;ScoreRequest&gt;()</c>), the type it forwards. Null for any other call.
        /// </summary>
        public static INamedTypeSymbol? TypeStatedType(ChainCall call, SemanticModel model, System.Threading.CancellationToken cancellationToken)
        {
            if (call.Name is GenericNameSyntax generic)
            {
                return IsTypeStatedEntry(call.MethodName) && generic.TypeArgumentList.Arguments.Count == 1
                    ? model.GetTypeInfo(generic.TypeArgumentList.Arguments[0], cancellationToken).Type as INamedTypeSymbol
                    : null;
            }

            if (model.GetSymbolInfo(call.Invocation, cancellationToken).Symbol is not IMethodSymbol { IsExtensionMethod: true } method)
            {
                return null;
            }

            IMethodSymbol declared = method.ReducedFrom ?? method;
            if (declared.Parameters.Length != 1
                || declared.DeclaringSyntaxReferences.Length != 1
                || declared.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not MethodDeclarationSyntax { ExpressionBody.Expression: InvocationExpressionSyntax forwarded } declaration
                || forwarded.ArgumentList.Arguments.Count != 0
                || forwarded.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver, Name: GenericNameSyntax target }
                || receiver.Identifier.ValueText != declared.Parameters[0].Name
                || !IsTypeStatedEntry(target.Identifier.ValueText)
                || target.TypeArgumentList.Arguments.Count != 1)
            {
                return null;
            }

            return ModelFor(declaration.SyntaxTree, model).GetTypeInfo(target.TypeArgumentList.Arguments[0], cancellationToken).Type as INamedTypeSymbol;
        }

        /// <summary>
        /// The message (request name) a type-stated trigger names, when it is known statically (see
        /// <see cref="MessageOf"/>), or null.
        /// </summary>
        public static string? TypeStatedMessage(ChainCall call, SemanticModel model, System.Threading.CancellationToken cancellationToken)
            => TypeStatedType(call, model, cancellationToken) is { } type ? MessageOf(type, model, cancellationToken) : null;

        /// <summary>
        /// The sdkmessage a type-stated trigger registers on, when it is known statically (see <see cref="SdkMessageOf"/>),
        /// or null.
        /// </summary>
        public static string? TypeStatedSdkMessage(ChainCall call, SemanticModel model, System.Threading.CancellationToken cancellationToken)
            => TypeStatedType(call, model, cancellationToken) is { } type ? SdkMessageOf(type, model, cancellationToken) : null;

        /// <summary>
        /// The message a request or marker type names, read as the runtime does (<c>ExpressionHelper.TryGetMessageName</c>):
        /// the <c>RequestName</c> its public parameterless constructor sets, else a <c>[CustomMessage("...")]</c> on the
        /// type itself, else a <c>[SdkMessage("...")]</c> on it or a base type. The constructor is read statically: an
        /// SDK request (<c>Microsoft.Xrm.Sdk.Messages</c>, <c>Microsoft.Crm.Sdk.Messages</c>) or a <c>Vela.Messages</c>
        /// typed request is its name without the <c>Request</c> suffix, and a source constructor counts when every
        /// <c>RequestName</c> it sets, directly or through its <c>base(...)</c> / <c>this(...)</c> chain (a Custom API
        /// request's <c>: base("name")</c>), is a compile-time constant. Null when the message is not known statically
        /// (a request from a referenced assembly, a computed name): the callers stay silent then.
        /// </summary>
        public static string? MessageOf(INamedTypeSymbol type, SemanticModel model, System.Threading.CancellationToken cancellationToken)
        {
            if (KnownRequestName(type) is { } known)
            {
                return known;
            }

            if (!type.IsAbstract
                && DerivesFrom(type, OrganizationRequestName)
                && type.InstanceConstructors.FirstOrDefault(ctor => ctor.Parameters.Length == 0 && ctor.DeclaredAccessibility == Accessibility.Public) is { } constructor)
            {
                if (!TryRequestNameAfter(constructor, new Dictionary<string, string?>(), model, cancellationToken, 0, out string? requestName))
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(requestName))
                {
                    return requestName;
                }
            }

            return AttributeValue(type, CustomMessageAttributeName) ?? PinnedSdkMessage(type);
        }

        /// <summary>
        /// The sdkmessage a type-stated trigger on <paramref name="type"/> registers on, as the runtime builder computes
        /// it: a <c>[SdkMessage("...")]</c> on the type or a base type verbatim, else <see cref="MessageOf"/> mapped
        /// through <c>SdkMessageNames</c> (<c>SendEmailRequest</c> registers on <c>Send</c>, <c>SetStateRequest</c> on
        /// <c>SetStateDynamicEntity</c>). Null when the message is not known statically.
        /// </summary>
        public static string? SdkMessageOf(INamedTypeSymbol type, SemanticModel model, System.Threading.CancellationToken cancellationToken)
            => PinnedSdkMessage(type)
               ?? (MessageOf(type, model, cancellationToken) is { } message ? Vela.Steps.SdkMessageNames.ToSdkMessage(message) : null);

        /// <summary>
        /// The <c>[SdkMessage("...")]</c> on <paramref name="type"/> or its nearest base type that carries one (the
        /// attribute is <c>Inherited = true</c> and the runtime reads it with <c>inherit: true</c>), or null.
        /// </summary>
        public static string? PinnedSdkMessage(INamedTypeSymbol type)
        {
            for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
            {
                if (AttributeValue(current, SdkMessageAttributeName) is { } pinned)
                {
                    return pinned;
                }
            }

            return null;
        }

        private const string OrganizationRequestName = "Microsoft.Xrm.Sdk.OrganizationRequest";
        private const string SdkMessageAttributeName = "Vela.Messages.SdkMessageAttribute";
        private const string CustomMessageAttributeName = "Vela.Constants.CustomMessageAttribute";

        // The bound on how deep a constructor chain is followed (this(...) / base(...)), so a cycle the compiler reports
        // (CS0516, CS0768) cannot loop.
        private const int MaxConstructorDepth = 16;

        private static bool IsTypeStatedEntry(string name) => name is "On" or "OnAsyncOnly" or "OnMessage";

        private static SemanticModel ModelFor(SyntaxTree tree, SemanticModel current)
            => tree == current.SyntaxTree ? current : current.Compilation.GetSemanticModel(tree);

        private static string FullName(INamedTypeSymbol type)
            => (type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." : string.Empty) + type.Name;

        private static bool DerivesFrom(INamedTypeSymbol type, string fullName)
        {
            for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
            {
                if (FullName(current) == fullName)
                {
                    return true;
                }
            }

            return false;
        }

        private static string? AttributeValue(INamedTypeSymbol type, string attributeName)
        {
            foreach (AttributeData attribute in type.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() == attributeName
                    && attribute.ConstructorArguments.Length == 1
                    && attribute.ConstructorArguments[0].Value is string value)
                {
                    return value;
                }
            }

            return null;
        }

        // The RequestName the constructors of the SDK requests and Vela's typed requests set: the type name without its
        // Request suffix (Microsoft.Xrm.Sdk.Messages.UpdateRequest -> Update, Vela.Messages.CreateRequest<T> -> Create).
        // Null for any other type, and for Vela.Messages' abstract bases (TypedRequest, CustomApiRequest).
        private static string? KnownRequestName(INamedTypeSymbol type)
        {
            string ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            if (ns != "Microsoft.Xrm.Sdk.Messages" && ns != "Microsoft.Crm.Sdk.Messages" && (ns != "Vela.Messages" || type.IsAbstract))
            {
                return null;
            }

            const string suffix = "Request";
            string name = type.Name;
            return name.Length > suffix.Length && name.EndsWith(suffix, System.StringComparison.Ordinal)
                ? name.Substring(0, name.Length - suffix.Length)
                : null;
        }

        // The RequestName an instance holds once `constructor` ran with `arguments` (parameter name -> constant value),
        // or false when it is not known statically. OrganizationRequest and TypedRequest set none; CustomApiRequest(name)
        // sets its argument; an SDK or Vela typed request sets its own name; a source constructor runs its base(...) or
        // this(...) chain (the base type's parameterless constructor when it names none), then its body, whose only
        // statements touching RequestName must be top-level `RequestName = <constant>` assignments, and which calls no
        // method (a method could set RequestName out of sight). Anything else, a constructor from a referenced assembly
        // included, is unknown.
        private static bool TryRequestNameAfter(
            IMethodSymbol constructor, Dictionary<string, string?> arguments, SemanticModel model,
            System.Threading.CancellationToken cancellationToken, int depth, out string? requestName)
        {
            requestName = null;
            INamedTypeSymbol type = constructor.ContainingType;
            switch (FullName(type))
            {
                case OrganizationRequestName:
                case "Vela.Messages.TypedRequest":
                    return true;
                case "Vela.Messages.CustomApiRequest":
                    return constructor.Parameters.Length == 1 && arguments.TryGetValue(constructor.Parameters[0].Name, out requestName);
            }

            if (KnownRequestName(type) is { } known)
            {
                requestName = known;
                return true;
            }

            if (depth >= MaxConstructorDepth)
            {
                return false;
            }

            ConstructorDeclarationSyntax? declaration = constructor.DeclaringSyntaxReferences.Length == 1
                ? constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) as ConstructorDeclarationSyntax
                : null;
            if (declaration is null)
            {
                // An implicit constructor runs the base type's parameterless one; any other constructor without
                // source (a referenced assembly) is unknown.
                return constructor.IsImplicitlyDeclared
                    && type.BaseType?.InstanceConstructors.FirstOrDefault(ctor => ctor.Parameters.Length == 0) is { } implicitBase
                    && TryRequestNameAfter(implicitBase, new Dictionary<string, string?>(), model, cancellationToken, depth + 1, out requestName);
            }

            SemanticModel declarationModel = ModelFor(declaration.SyntaxTree, model);
            if (!TryInitializerRequestName(declaration, type, arguments, declarationModel, cancellationToken, depth, out requestName))
            {
                return false;
            }

            SyntaxNode? body = (SyntaxNode?)declaration.Body ?? declaration.ExpressionBody;
            if (body is null)
            {
                return true;
            }

            if (body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(invocation => !IsNameOf(invocation, declarationModel, cancellationToken)))
            {
                return false;
            }

            foreach (AssignmentExpressionSyntax assignment in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                bool assigns = false;
                if (!AssignsRequestName(assignment, declarationModel, cancellationToken, ref assigns))
                {
                    return false;
                }

                bool topLevel = assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && (assignment.Parent is ArrowExpressionClauseSyntax
                        || (assignment.Parent is ExpressionStatementSyntax && assignment.Parent.Parent == declaration.Body));
                if (assigns && (!topLevel || !TryConstant(assignment.Right, arguments, declarationModel, cancellationToken, out requestName)))
                {
                    return false;
                }
            }

            return true;
        }

        // The RequestName left by a source constructor's base(...) / this(...) initializer, or by the base type's
        // parameterless constructor when it has none.
        private static bool TryInitializerRequestName(
            ConstructorDeclarationSyntax declaration, INamedTypeSymbol type, Dictionary<string, string?> arguments, SemanticModel model,
            System.Threading.CancellationToken cancellationToken, int depth, out string? requestName)
        {
            requestName = null;
            if (declaration.Initializer is null)
            {
                return type.BaseType?.InstanceConstructors.FirstOrDefault(ctor => ctor.Parameters.Length == 0) is { } implicitBase
                    && TryRequestNameAfter(implicitBase, new Dictionary<string, string?>(), model, cancellationToken, depth + 1, out requestName);
            }

            if (model.GetSymbolInfo(declaration.Initializer, cancellationToken).Symbol is not IMethodSymbol target)
            {
                return false;
            }

            // Each string parameter of the target gets the constant passed to it, by position or by name, or its
            // default value when no argument names it; a parameter whose argument is not a constant string is left out,
            // so reading it makes the name unknown.
            var passed = new Dictionary<string, string?>();
            var supplied = new HashSet<string>();
            SeparatedSyntaxList<ArgumentSyntax> initializerArguments = declaration.Initializer.ArgumentList.Arguments;
            for (int i = 0; i < initializerArguments.Count; i++)
            {
                ArgumentSyntax argument = initializerArguments[i];
                IParameterSymbol? parameter = argument.NameColon is { } nameColon
                    ? target.Parameters.FirstOrDefault(p => p.Name == nameColon.Name.Identifier.ValueText)
                    : i < target.Parameters.Length ? target.Parameters[i] : null;
                if (parameter is null || parameter.IsParams)
                {
                    continue;
                }

                supplied.Add(parameter.Name);
                if (TryConstant(argument.Expression, arguments, model, cancellationToken, out string? value))
                {
                    passed[parameter.Name] = value;
                }
            }

            foreach (IParameterSymbol parameter in target.Parameters)
            {
                if (!supplied.Contains(parameter.Name) && parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is string or null)
                {
                    passed[parameter.Name] = (string?)parameter.ExplicitDefaultValue;
                }
            }

            return TryRequestNameAfter(target, passed, model, cancellationToken, depth + 1, out requestName);
        }

        // True when the assignment's target is known: `assigns` then says whether it is OrganizationRequest.RequestName
        // (written `RequestName`, `this.RequestName` or `base.RequestName`). False when the target does not bind.
        private static bool AssignsRequestName(AssignmentExpressionSyntax assignment, SemanticModel model, System.Threading.CancellationToken cancellationToken, ref bool assigns)
        {
            bool onThis = assignment.Left switch
            {
                IdentifierNameSyntax => true,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax } => true,
                _ => false,
            };
            if (!onThis)
            {
                return true; // another object's member, an element or a tuple: not this request's RequestName
            }

            ISymbol? symbol = model.GetSymbolInfo(assignment.Left, cancellationToken).Symbol;
            if (symbol is null)
            {
                return false;
            }

            assigns = symbol is IPropertySymbol { Name: "RequestName" } property && FullName(property.ContainingType) == OrganizationRequestName;
            return true;
        }

        // A compile-time constant string (or null), or a parameter of the running constructor bound to one.
        private static bool TryConstant(ExpressionSyntax expression, Dictionary<string, string?> arguments, SemanticModel model, System.Threading.CancellationToken cancellationToken, out string? value)
        {
            value = null;
            if (model.GetSymbolInfo(expression, cancellationToken).Symbol is IParameterSymbol parameter)
            {
                return arguments.TryGetValue(parameter.Name, out value);
            }

            Optional<object?> constant = model.GetConstantValue(expression, cancellationToken);
            if (!constant.HasValue || constant.Value is not (string or null))
            {
                return false;
            }

            value = (string?)constant.Value;
            return true;
        }

        private static bool IsNameOf(InvocationExpressionSyntax invocation, SemanticModel model, System.Threading.CancellationToken cancellationToken)
            => invocation.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }
               && model.GetConstantValue(invocation, cancellationToken).HasValue;

        /// <summary>
        /// The column a selector lambda reads directly on its parameter (<c>a =&gt; a.Name</c>, through conversions),
        /// as the member-access node, or null for anything else (a nested path, a method call, a constant).
        /// </summary>
        public static MemberAccessExpressionSyntax? SelectedMember(LambdaExpressionSyntax lambda)
        {
            string? parameter = SelectorParameter(lambda);
            if (parameter is null || lambda.Body is not ExpressionSyntax body)
            {
                return null;
            }

            if (UnwrapConversions(body) is MemberAccessExpressionSyntax member &&
                UnwrapConversions(member.Expression) is IdentifierNameSyntax receiver &&
                receiver.Identifier.ValueText == parameter)
            {
                return member;
            }

            return null;
        }
    }

    /// <summary>One call on a fluent chain's receiver spine (see <see cref="FluentStep.Spine"/>).</summary>
    internal readonly struct ChainCall
    {
        public ChainCall(InvocationExpressionSyntax invocation, SimpleNameSyntax name)
        {
            Invocation = invocation;
            Name = name;
        }

        /// <summary>The call itself (<c>receiver.Method(args)</c> or the unqualified root <c>Method(args)</c>).</summary>
        public InvocationExpressionSyntax Invocation { get; }

        /// <summary>The method-name node (an identifier, or a generic name such as <c>On&lt;TRequest&gt;</c>).</summary>
        public SimpleNameSyntax Name { get; }

        public string MethodName => Name.Identifier.ValueText;

        public SeparatedSyntaxList<ArgumentSyntax> Arguments => Invocation.ArgumentList.Arguments;
    }
}
