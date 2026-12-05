using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Vela.Analyzers.Tests;

// A declaration-level error (CS0102, CS0260, a CS0246 in a signature) makes csc report no analyzer diagnostic at all.
// These tests run the generator and then the analyzers, as `dotnet build` does, on the shape of the real builder surface
// (generic stage and config interfaces, ISyncMode<out TConfig>, Handle(Delegate) on IStepConfig<TEntity>), and check
// that the generated code adds no such error, so the VELA rules stay visible on the command line.
public sealed class GeneratorHiddenDiagnosticsTests
{
    private const string Surface = @"
using System;
using System.Linq.Expressions;

namespace Microsoft.Xrm.Sdk
{
    public class Entity { public T ToEntity<T>() where T : Entity, new() => new T(); }
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class AttributeLogicalNameAttribute : Attribute { public AttributeLogicalNameAttribute(string logicalName) { } }
}

namespace Vela.Steps
{
    using Microsoft.Xrm.Sdk;
    using Vela.Context;
    public interface IFluentStep { }
    public interface IStepConfig<TEntity> : IFluentStep where TEntity : Entity { void Handle(Delegate handler); }
    public interface ISyncMode<out TConfig> : IFluentStep { TConfig Sync(); }
    public interface ISyncAsyncMode<out TConfig> : IFluentStep { TConfig Sync(); TConfig Async(); }
    public interface IStepTrigger<TEntity> : IFluentStep where TEntity : Entity
    {
        IUpdateStages<TEntity> OnUpdate();
        IPermissiveStages<TEntity> OnMessage<TMessage>() where TMessage : class;
    }
    public interface IUpdateStages<TEntity> : IFluentStep where TEntity : Entity
    {
        ISyncMode<IUpdatePreOperationConfig<TEntity>> PreOperation();
        ISyncAsyncMode<IUpdatePostOperationConfig<TEntity>> PostOperation();
    }
    public interface IPermissiveStages<TEntity> : IFluentStep where TEntity : Entity
    {
        ISyncAsyncMode<IPermissivePostOperationConfig<TEntity>> PostOperation();
    }
    public interface IUpdatePreOperationConfig<TEntity> : IStepConfig<TEntity> where TEntity : Entity
    {
        IUpdatePreOperationConfig<TEntity> FilterOn(Expression<Func<TEntity, object?>> attribute, params Expression<Func<TEntity, object?>>[] additionalAttributes);
        IUpdatePreOperationConfig<TEntity> WithPreImage(params Expression<Func<TEntity, object?>>[] attributes);
        IUpdatePreOperationConfig<TEntity> WithPreImage(string alias, params Expression<Func<TEntity, object?>>[] attributes);
        void Handle(Action<IUpdatePreContext<TEntity>> handler);
    }
    public interface IUpdatePostOperationConfig<TEntity> : IStepConfig<TEntity> where TEntity : Entity
    {
        IUpdatePostOperationConfig<TEntity> FilterOn(Expression<Func<TEntity, object?>> attribute, params Expression<Func<TEntity, object?>>[] additionalAttributes);
        IUpdatePostOperationConfig<TEntity> WithPreImage(params Expression<Func<TEntity, object?>>[] attributes);
        IUpdatePostOperationConfig<TEntity> WithPreImage(string alias, params Expression<Func<TEntity, object?>>[] attributes);
        IUpdatePostOperationConfig<TEntity> WithPostImage(params Expression<Func<TEntity, object?>>[] attributes);
        IUpdatePostOperationConfig<TEntity> WithPostImage(string alias, params Expression<Func<TEntity, object?>>[] attributes);
        void Handle(Action<IUpdatePostContext<TEntity>> handler);
    }
    public interface IPermissivePostOperationConfig<TEntity> : IStepConfig<TEntity> where TEntity : Entity
    {
        IPermissivePostOperationConfig<TEntity> WithPreImage(params Expression<Func<TEntity, object?>>[] attributes);
        IPermissivePostOperationConfig<TEntity> WithPostImage(params Expression<Func<TEntity, object?>>[] attributes);
        void Handle(Action<ILocalPluginContext> handler);
    }
}

namespace Vela.Plugin
{
    using Vela.Steps;
    public abstract class EntityPluginBase<TEntity> where TEntity : Microsoft.Xrm.Sdk.Entity
    {
        protected IStepTrigger<TEntity> RegisterStep() => null!;
        protected virtual void RegisterPluginSteps() { }
    }
}

namespace Vela.Context
{
    using Microsoft.Xrm.Sdk;
    public interface IImageProjection { Entity? Source { get; set; } }
    public interface ILocalPluginContext { }
    public interface IUpdatePreContext<TEntity> : ILocalPluginContext where TEntity : Entity { }
    public interface IUpdatePostContext<TEntity> : ILocalPluginContext where TEntity : Entity { }
    public class UpdatePreContext<TEntity> : IUpdatePreContext<TEntity> where TEntity : Entity { public UpdatePreContext(ILocalPluginContext inner) { } public TEntity? PreImage => default; }
    public class UpdatePostContext<TEntity> : IUpdatePostContext<TEntity> where TEntity : Entity { public UpdatePostContext(ILocalPluginContext inner) { } public TEntity? PreImage => default; public TEntity? PostImage => default; }
    public static class ImageProjectionExtensions
    {
        public static TImage PreImageAs<TImage>(this ILocalPluginContext context, string alias = ""PreImage"") => default!;
        public static TImage PostImageAs<TImage>(this ILocalPluginContext context, string alias = ""PostImage"") => default!;
    }
}

namespace Demo
{
    using Microsoft.Xrm.Sdk;
    public sealed class Account : Entity
    {
        [AttributeLogicalName(""name"")] public string? Name { get; set; }
        [AttributeLogicalName(""description"")] public string? Description { get; set; }
    }
    public sealed class Marker { }
}
";

    private sealed record Result(ImmutableArray<Diagnostic> CompileErrors, ImmutableArray<Diagnostic> Analyzers, IReadOnlyDictionary<string, string> Sources);

    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(p => p.Length > 0)
        .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
        .ToArray();

    // Generator first, then every Vela analyzer over the compilation that includes the generated files.
    private static async Task<Result> BuildAsync(string plugin)
    {
        CSharpCompilation compilation = CSharpCompilation.Create(
            "hidden_diagnostics",
            [CSharpSyntaxTree.ParseText(Surface, path: "Surface.cs"), CSharpSyntaxTree.ParseText(plugin, path: "Plugin.cs")],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ImageProjectionGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out _);
        ImmutableArray<DiagnosticAnalyzer> analyzers = typeof(ImageProjectionGenerator).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(DiagnosticAnalyzer).IsAssignableFrom(t))
            .Select(t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)
            .ToImmutableArray();
        ImmutableArray<Diagnostic> analyzerDiagnostics = await updated.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync();
        return new Result(
            updated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray(),
            analyzerDiagnostics,
            driver.GetRunResult().Results.SelectMany(r => r.GeneratedSources).ToDictionary(s => s.HintName, s => s.SourceText.ToString(), StringComparer.Ordinal));
    }

    private static string[] Ids(ImmutableArray<Diagnostic> diagnostics, string id) =>
        diagnostics.Where(d => d.Id == id).Select(d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan) + "@" + d.Location.GetLineSpan().StartLinePosition.Line).ToArray();

    [Fact]
    public async Task A_column_listed_twice_in_an_image_reports_VELA005_and_compiles_the_projection()
    {
        // Before: the projection got the column twice (CS0102 in the generated file), which hid VELA005.
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed partial class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnUpdate().PreOperation().Sync().FilterOn(a => a.Description).WithPreImage(a => a.Name, a => a.Name).Handle(OnPre);
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Description).WithPostImage(a => a.Name, a => a.Description, a => a.Name).Handle(OnPost);
            RegisterStep().OnUpdate().PostOperation().Async().FilterOn(a => a.Description).WithPreImage(""snap"", a => a.Name, a => a.Name).Handle(OnAlias);
        }

        private void OnPre(OnPreContext ctx) { _ = ctx.PreImage?.Name; }
        private void OnPost(OnPostContext ctx) { _ = ctx.PostImage?.Description; }
        private void OnAlias(OnAliasContext ctx) { _ = ctx.PreImage?.Name; }
    }
}
");

        Assert.Empty(result.CompileErrors);
        Assert.Equal(3, result.Analyzers.Count(d => d.Id == DuplicateColumnAnalyzer.DiagnosticId));
        string post = result.Sources["Demo_Audit_OnPost_PostImage.g.cs"];
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(post, @" Name \{ get; set; \}"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(post, @" Description \{ get; set; \}"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result.Sources["Demo_Audit_OnAlias_PreImage_snap.g.cs"], @" Name \{ get; set; \}"));
    }

    [Fact]
    public async Task A_non_partial_plugin_reports_VELA014_once_and_no_CS0260()
    {
        // Before: the generator reopened the class as a partial part, a CS0260 that hid VELA014 from the build.
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).Handle(OnX);

        private void OnX(OnXContext ctx) { _ = ctx.PreImage?.Name; }
    }
}
");

        Assert.Empty(result.CompileErrors);
        Assert.Equal(["Audit@4"], Ids(result.Analyzers, PartialPluginForTypedImageAnalyzer.DiagnosticId));
        // The types are emitted in the namespace until the plugin is partial, and still typed.
        Assert.Contains("public sealed class OnXContext : global::Vela.Context.UpdatePostContext<global::Demo.Account>", result.Sources["Demo_OnXContext.Context.g.cs"]);
        Assert.DoesNotContain("partial class Audit", result.Sources["Demo_OnX_PreImage.g.cs"]);
    }

    [Fact]
    public async Task A_non_partial_class_enclosing_a_partial_plugin_reports_VELA014_on_it_and_no_CS0260()
    {
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public class Outer
    {
        public sealed partial class Audit : EntityPluginBase<Account>
        {
            protected override void RegisterPluginSteps() =>
                RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnX);

            private void OnX(OnXContext ctx) { }
        }
    }

    public partial class Holder
    {
        public sealed partial class Nested : EntityPluginBase<Account>
        {
            protected override void RegisterPluginSteps() =>
                RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnY);

            private void OnY(OnYContext ctx) { }
        }
    }
}
");

        Assert.Empty(result.CompileErrors);
        Assert.Equal(["Outer@4"], Ids(result.Analyzers, PartialPluginForTypedImageAnalyzer.DiagnosticId));
        Assert.True(result.Sources.ContainsKey("Demo_OnXContext.Context.g.cs"));
        // A fully partial chain keeps the nested emission.
        Assert.Contains("partial class Holder", result.Sources["Demo_Holder_Nested_OnYContext.Context.g.cs"]);
    }

    [Fact]
    public async Task A_broken_chain_gets_a_placeholder_context_so_its_own_error_and_the_rules_surface()
    {
        // Before: no context could be read from the chain, so the handler's signature was a CS0246 and the build showed
        // only "type not found": not the chain's CS1061, not VELA005.
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed partial class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnFrobnicate().PostOperation().Sync().Handle(OnFrob);

        private void OnFrob(OnFrobContext ctx) { }
    }
}
");

        Assert.Equal(["CS1061"], result.CompileErrors.Select(d => d.Id).ToArray());
        string placeholder = result.Sources["Demo_Audit_OnFrobContext.Context.g.cs"];
        Assert.Contains("public sealed class OnFrobContext { }", placeholder);
        // The summary says why the context is empty (and keeps a documentation-file build free of CS1591).
        Assert.Contains("/// <summary>Placeholder for the 'OnFrob' handler's step context: the step chain has an error, fix it to get the typed context.</summary>", placeholder);
    }

    [Fact]
    public async Task A_placeholder_context_exposes_no_typed_image_of_its_broken_step()
    {
        // The capture is readable (a projection is generated for OnX), the rest of the chain is not: the placeholder has
        // no message context to read an image from, so it must not expose the projection.
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed partial class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnMessage<Marker>().PostOperation().Sync().WithPreImage(a => a.Name).WithPostImage(a => a.Name).Frobnicate().Handle(OnX);

        private void OnX(OnXContext ctx) { }
    }
}
");

        Assert.Equal(["CS1061"], result.CompileErrors.Select(d => d.Id).ToArray());
        Assert.Contains(result.Sources.Keys, k => k.Contains("_PreImage", StringComparison.Ordinal));
        Assert.Contains(result.Sources.Keys, k => k.Contains("_PostImage", StringComparison.Ordinal));
        Assert.Contains("public sealed class OnXContext { }", result.Sources["Demo_Audit_OnXContext.Context.g.cs"]);
    }

    [Fact]
    public async Task A_placeholder_context_is_emitted_when_an_overload_of_the_handler_takes_something_else()
    {
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed partial class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnFrobnicate().PostOperation().Sync().Handle(OnX);

        private void OnX(int a, int b) { }
        private void OnX(OnXContext ctx) { }
    }
}
");

        Assert.Equal(["CS1061"], result.CompileErrors.Select(d => d.Id).ToArray());
    }

    [Fact]
    public async Task A_plugin_with_one_non_partial_declaration_gets_its_types_in_the_namespace()
    {
        // Every declaration must be partial for a generated part to reopen the class; one that is not already fails
        // with the developer's own CS0260, and the generator adds no second one in generated code.
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed partial class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnX);
    }

    public sealed class Audit
    {
        private void OnX(OnXContext ctx) { }
    }
}
");

        Assert.True(result.Sources.ContainsKey("Demo_OnXContext.Context.g.cs"));
    }

    [Fact]
    public async Task A_handler_bound_by_a_readable_and_a_broken_step_gets_the_typed_context()
    {
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed partial class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnFrobnicate().PostOperation().Sync().Handle(OnX);
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnX);
        }

        private void OnX(OnXContext ctx) { }
    }
}
");

        Assert.Contains("public sealed class OnXContext : global::Vela.Context.UpdatePostContext<global::Demo.Account>", result.Sources["Demo_Audit_OnXContext.Context.g.cs"]);
    }

    [Theory]
    // A readable chain whose trigger has no generated context: the build has no other error, so no placeholder.
    [InlineData("RegisterStep().OnMessage<Marker>().PostOperation().Sync().Handle(OnX);", "private void OnX(OnXContext ctx) { }")]
    // A broken chain that is not a step chain (no RegisterStep()).
    [InlineData("Missing().PostOperation().Handle(OnX);", "private void OnX(OnXContext ctx) { }")]
    // The handler takes another missing type than its own {Handler}Context.
    [InlineData("RegisterStep().OnFrobnicate().PostOperation().Handle(OnX);", "private void OnX(OtherContext ctx) { }")]
    // The handler takes two parameters.
    [InlineData("RegisterStep().OnFrobnicate().PostOperation().Handle(OnX);", "private void OnX(OnXContext ctx, int n) { }")]
    // The missing type is a nested generic, not the context name.
    [InlineData("RegisterStep().OnFrobnicate().PostOperation().Handle(OnX);", "private void OnX(OnXContext<int> ctx) { }")]
    public async Task No_placeholder_context_outside_a_broken_step_chain_whose_handler_takes_its_own_context(string step, string handler)
    {
        Result result = await BuildAsync(@"
namespace Demo
{
    using Vela.Plugin;
    public sealed partial class Audit : EntityPluginBase<Account>
    {
        protected override void RegisterPluginSteps() => " + step + @"
        " + handler + @"
    }
}
");

        Assert.DoesNotContain(result.Sources.Keys, k => k.EndsWith("OnXContext.Context.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_placeholder_context_in_a_class_that_is_not_an_entity_plugin()
    {
        Result result = await BuildAsync(@"
namespace Demo
{
    public sealed partial class NotAPlugin
    {
        private Vela.Steps.IStepTrigger<Account> RegisterStep() => null!;
        private void Register() => RegisterStep().OnFrobnicate().PostOperation().Handle(OnX);
        private void OnX(OnXContext ctx) { }
    }
}
");

        Assert.Empty(result.Sources);
    }
}
