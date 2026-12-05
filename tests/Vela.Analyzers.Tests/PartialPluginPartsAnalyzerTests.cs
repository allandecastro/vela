using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Vela.Analyzers.Tests;

/// <summary>
/// VELA009 and VELA016 on a plugin split across files: the RegisterStep() chain in one part of the partial class, the
/// handler (or a second chain) in another. Partial classes are what the generated {Handler}Context requires, so the
/// split is a normal layout. The harness mirrors the real builder surface: generic configs, Sync() between the stage
/// and the config, and Handle(Delegate) declared once on the IStepConfig&lt;TEntity&gt; base, the overload a handler
/// taking the generated context binds to.
/// </summary>
public sealed class PartialPluginPartsAnalyzerTests
{
    private const string Surface = @"
using System;
using System.Linq.Expressions;

namespace Microsoft.Xrm.Sdk { public class Entity { } }

namespace Vela.Context
{
    public interface ILocalPluginContext { }
    public static class PluginContextExtensions
    {
        public static bool HasChanged<TEntity>(this ILocalPluginContext context, Expression<Func<TEntity, object?>> attribute, string preImageAlias = ""PreImage"") => false;
        public static bool HasAnyChanged<TEntity>(this ILocalPluginContext context, params Expression<Func<TEntity, object?>>[] attributes) => false;
    }
}

namespace Vela.Steps
{
    using Microsoft.Xrm.Sdk;
    public interface IFluentStep { }
    public interface IStepConfig<TEntity> : IFluentStep where TEntity : Entity { void Handle(Delegate handler); }
    public interface ISyncMode<out TConfig> : IFluentStep { TConfig Sync(); }
    public interface IStepTrigger<TEntity> : IFluentStep where TEntity : Entity { IUpdateStage<TEntity> OnUpdate(); }
    public interface IUpdateStage<TEntity> : IFluentStep where TEntity : Entity { ISyncMode<IUpdatePostOperationConfig<TEntity>> PostOperation(); }
    public interface IUpdatePostOperationConfig<TEntity> : IStepConfig<TEntity> where TEntity : Entity
    {
        IUpdatePostOperationConfig<TEntity> FilterOn(Expression<Func<TEntity, object?>> attribute, params Expression<Func<TEntity, object?>>[] additionalAttributes);
        IUpdatePostOperationConfig<TEntity> WithPreImage(params Expression<Func<TEntity, object?>>[] attributes);
        IUpdatePostOperationConfig<TEntity> WithPostImage(params Expression<Func<TEntity, object?>>[] attributes);
        void Handle(Action<Vela.Context.ILocalPluginContext> handler);
    }
}

namespace Vela.Plugin
{
    using Vela.Steps;
    public abstract class EntityPluginBase<TEntity> where TEntity : Microsoft.Xrm.Sdk.Entity
    {
        protected EntityPluginBase(string unsecure, string secure) { }
        protected IStepTrigger<TEntity> RegisterStep() => null!;
        protected abstract void RegisterPluginSteps();
    }
}

namespace Demo.Models
{
    public sealed class Account : Microsoft.Xrm.Sdk.Entity { public string? Name { get; set; } public string? Description { get; set; } }
}
";

    // A stand-in for the generated {Handler}Context of each handler the tests bind.
    private const string Contexts = @"
namespace Demo
{
    public sealed class OnSplitContext : Vela.Context.ILocalPluginContext { }
    public sealed class OnSoloContext : Vela.Context.ILocalPluginContext { }
    public sealed class OnOtherContext : Vela.Context.ILocalPluginContext { }
}
";

    private static string Part(string body) => @"
namespace Demo
{
    using Demo.Models;
    using Vela.Context;
    using Vela.Plugin;

" + body + @"
}
";

    private static async Task VerifyAsync<TAnalyzer>(string fileA, string fileB, params DiagnosticResult[] expected)
        where TAnalyzer : DiagnosticAnalyzer, new()
    {
        var test = new CSharpAnalyzerTest<TAnalyzer, DefaultVerifier>();
        test.TestState.Sources.Add(("Surface.cs", Surface + Contexts));
        test.TestState.Sources.Add(("A.cs", Part(fileA)));
        test.TestState.Sources.Add(("B.cs", Part(fileB)));
        test.ExpectedDiagnostics.AddRange(expected);
        await test.RunAsync();
    }

    private static DiagnosticResult HasChanged(int marker, string method = "HasChanged") =>
        new DiagnosticResult(HasChangedPreImageAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(marker).WithArguments(method);

    private static DiagnosticResult Shared(int marker, string handler) =>
        new DiagnosticResult(SingleStepPerTypedContextHandlerAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(marker).WithArguments(handler);

    private const string PluginHead = "public sealed partial class P(string u, string s) : EntityPluginBase<Account>(u, s)";

    // ---- VELA009 ----

    [Fact]
    public async Task Vela009_flags_a_handler_in_another_part_than_its_chain()
    {
        await VerifyAsync<HasChangedPreImageAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnSplit);
    }",
            @"
    public sealed partial class P
    {
        private void OnSplit(OnSplitContext ctx) { if (ctx.{|#0:HasChanged<Account>|}(a => a.Name)) { } }
    }",
            HasChanged(0));
    }

    [Fact]
    public async Task Vela009_flags_a_chain_in_another_part_than_its_handler()
    {
        // The other direction: the handler sits in the part that declares the base class, the chain in the other.
        await VerifyAsync<HasChangedPreImageAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps() => RegisterMore();
        private void OnSplit(OnSplitContext ctx) { if (ctx.{|#0:HasAnyChanged<Account>|}(a => a.Name)) { } }
    }",
            @"
    public sealed partial class P
    {
        private void RegisterMore() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnSplit);
    }",
            HasChanged(0, "HasAnyChanged"));
    }

    [Fact]
    public async Task Vela009_reads_the_pre_image_columns_of_a_chain_in_another_part()
    {
        // The chain in A captures Name only: comparing Description in B is the column variant of the rule, comparing
        // Name is fine.
        await VerifyAsync<HasChangedPreImageAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).Handle(OnSplit);
    }",
            @"
    public sealed partial class P
    {
        private void OnSplit(OnSplitContext ctx)
        {
            if (ctx.HasChanged<Account>(a => a.Name)) { }
            if (ctx.HasChanged<Account>({|#0:a => a.Description|})) { }
        }
    }",
            new DiagnosticResult(HasChangedPreImageAnalyzer.DiagnosticId, DiagnosticSeverity.Error)
                .WithLocation(0).WithArguments("HasChanged", "Description"));
    }

    [Fact]
    public async Task Vela009_counts_chains_across_parts_before_reporting()
    {
        // Two chains bind the handler, one per part: the binding is ambiguous, so the rule stays silent even though
        // the chain in A alone has no pre-image.
        await VerifyAsync<HasChangedPreImageAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnSplit);
            RegisterMore();
        }
    }",
            @"
    public sealed partial class P
    {
        private void RegisterMore() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Description).WithPreImage(a => a.Name).Handle(OnSplit);
        private void OnSplit(OnSplitContext ctx) { if (ctx.HasChanged<Account>(a => a.Name)) { } }
    }");
    }

    [Fact]
    public async Task Vela009_keeps_a_nested_plugin_apart_from_its_container()
    {
        // The container's chain (A) has no pre-image and its handler is in B: reported. The nested plugin in B has a
        // handler of the same name whose own chain captures a pre-image: not reported, and not counted as a second
        // chain of the container's handler.
        await VerifyAsync<HasChangedPreImageAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).Handle(OnSplit);
    }",
            @"
    public sealed partial class P
    {
        private void OnSplit(OnSplitContext ctx) { if (ctx.{|#0:HasChanged<Account>|}(a => a.Name)) { } }

        public sealed class Inner(string u, string s) : EntityPluginBase<Account>(u, s)
        {
            protected override void RegisterPluginSteps() =>
                RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).Handle(OnSplit);
            private void OnSplit(OnSplitContext ctx) { if (ctx.HasChanged<Account>(a => a.Name)) { } }
        }
    }",
            HasChanged(0));
    }

    // ---- VELA016 ----

    [Fact]
    public async Task Vela016_flags_a_handler_shared_by_image_capturing_steps_in_two_parts()
    {
        // Each part reports the occurrence it declares.
        await VerifyAsync<SingleStepPerTypedContextHandlerAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).Handle({|#0:OnSolo|});
            RegisterMore();
        }
        private void OnSolo(OnSoloContext ctx) { }
    }",
            @"
    public sealed partial class P
    {
        private void RegisterMore() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Description).WithPostImage(a => a.Name).Handle({|#1:OnSolo|});
    }",
            Shared(0, "OnSolo"), Shared(1, "OnSolo"));
    }

    [Fact]
    public async Task Vela016_does_not_flag_distinct_handlers_or_a_step_without_typed_image_across_parts()
    {
        // OnSolo: one image-capturing step in A, a second step in B that captures no typed image. OnOther: one
        // image-capturing step in B. Nothing collides.
        await VerifyAsync<SingleStepPerTypedContextHandlerAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).Handle(OnSolo);
            RegisterMore();
        }
        private void OnSolo(OnSoloContext ctx) { }
    }",
            @"
    public sealed partial class P
    {
        private void RegisterMore()
        {
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Description).Handle(OnSolo);
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Description).WithPostImage(a => a.Name).Handle(OnOther);
        }
        private void OnOther(OnOtherContext ctx) { }
    }");
    }

    [Fact]
    public async Task Vela016_keeps_a_nested_plugin_apart_from_its_container()
    {
        // The container binds OnSolo on two image-capturing steps, one per part: reported. The nested plugin in B binds
        // its own OnSolo on one image-capturing step: its generated context nests in Inner, so it does not count
        // against the container's, and the container's do not count against it.
        await VerifyAsync<SingleStepPerTypedContextHandlerAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps()
        {
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).Handle({|#0:OnSolo|});
            RegisterMore();
        }
        private void OnSolo(OnSoloContext ctx) { }
    }",
            @"
    public sealed partial class P
    {
        private void RegisterMore() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Description).WithPostImage(a => a.Name).Handle({|#1:OnSolo|});

        public sealed class Inner(string u, string s) : EntityPluginBase<Account>(u, s)
        {
            protected override void RegisterPluginSteps() =>
                RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPostImage(a => a.Name).Handle(OnSolo);
            private void OnSolo(OnSoloContext ctx) { }
        }
    }",
            Shared(0, "OnSolo"), Shared(1, "OnSolo"));
    }

    [Fact]
    public async Task Vela016_does_not_mix_a_nested_plugin_into_a_container_with_one_step()
    {
        // The container has one OnSolo image step (A); the nested plugin in B has one too. Counted together they would
        // collide; they must not be.
        await VerifyAsync<SingleStepPerTypedContextHandlerAnalyzer>(
            PluginHead + @"
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).Handle(OnSolo);
        private void OnSolo(OnSoloContext ctx) { }
    }",
            @"
    public sealed partial class P
    {
        public sealed class Inner(string u, string s) : EntityPluginBase<Account>(u, s)
        {
            protected override void RegisterPluginSteps() =>
                RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPostImage(a => a.Name).Handle(OnSolo);
            private void OnSolo(OnSoloContext ctx) { }
        }
    }");
    }
}
