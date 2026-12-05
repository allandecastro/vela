using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using Verify = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.MissingFilterAnalyzer>;

namespace Vela.Analyzers.Tests;

public sealed class MissingFilterAnalyzerTests
{
    // Stand-in for the builder surface: the filtered messages' config interfaces are named like the real ones
    // (I<Message><Stage>Config); Delete is a message that needs no filter.
    private const string Harness = @"
namespace Vela.Steps
{
    public interface IFluentStep { }
    public interface ITrigger : IFluentStep { IStage OnCreate(); IStage OnUpdate(); IStage OnCreateMultiple(); IDeleteStage OnDelete(); IPermissiveStage OnMessage<TMessage>() where TMessage : class; ITypedStage On<TRequest>(); }
    public interface IPermissiveStage : IFluentStep { IPermissivePostOperationConfig PostOperation(); }
    public interface IPermissivePostOperationConfig : IFluentStep { void Handle(System.Action h); }
    public interface ITypedStage : IFluentStep { ITypedPostOperationConfig PostOperation(); }
    public interface ITypedPostOperationConfig : IFluentStep { void Handle(System.Action h); }
    public interface IStage : IFluentStep { ICreatePostOperationConfig PostOperation(); IUpdatePreOperationConfig PreOperation(); ICreateMultiplePreValidationConfig PreValidation(); }
    public interface IDeleteStage : IFluentStep { IDeletePostOperationConfig PostOperation(); }
    public interface ICreatePostOperationConfig : IFluentStep { ICreatePostOperationConfig FilterOn(string a); ICreatePostOperationConfig Disabled(); void Handle(System.Action h); }
    public interface IUpdatePreOperationConfig : IFluentStep { IUpdatePreOperationConfig FilterOn(string a); void Handle(System.Action h); }
    public interface ICreateMultiplePreValidationConfig : IFluentStep { ICreateMultiplePreValidationConfig FilterOn(string a); void Handle(System.Action h); }
    public interface IDeletePostOperationConfig : IFluentStep { void Handle(System.Action h); }
}

namespace Microsoft.Xrm.Sdk.Messages
{
    public class CreateRequest { }
    public class UpdateRequest { }
    public class DeleteRequest { }
}

namespace Vela.Constants
{
    public sealed class CustomMessageAttribute : System.Attribute { public CustomMessageAttribute(string messageName) { } }
}

namespace Demo
{
    using Vela.Steps;

    // A marker naming a filter-required message.
    [Vela.Constants.CustomMessage(""Update"")]
    public class UpdateMarker { }

    public class Plugin
    {
        protected ITrigger RegisterStep() => null!;
    }
}
";

    private static string InMethod(string body) => Harness + @"
namespace Demo
{
    using Vela.Steps;
    public class Use : Plugin
    {
        private void H() { }
        public void M()
        {
            " + body + @"
        }
    }
}
";

    private static DiagnosticResult Missing(int location, string message) =>
        new DiagnosticResult(MissingFilterAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(location)
            .WithArguments(message, "add .FilterOn(e => e.Column) before .Handle(...)");

    [Fact]
    public async Task Flags_create_update_and_bulk_steps_without_FilterOn()
    {
        string code = InMethod(@"
            RegisterStep().OnCreate().PostOperation().Disabled().{|#0:Handle|}(H);
            RegisterStep().OnUpdate().PreOperation().{|#1:Handle|}(H);
            RegisterStep().OnCreateMultiple().PreValidation().{|#2:Handle|}(H);");
        await Verify.VerifyAnalyzerAsync(code, Missing(0, "Create"), Missing(1, "Update"), Missing(2, "CreateMultiple"));
    }

    [Fact]
    public async Task Accepts_a_filtered_step_and_a_message_that_needs_no_filter()
    {
        string code = InMethod(@"
            RegisterStep().OnCreate().PostOperation().FilterOn(""name"").Disabled().Handle(H);
            (RegisterStep().OnUpdate().PreOperation().FilterOn(""name"")).Handle(H);
            RegisterStep().OnDelete().PostOperation().Handle(H);");
        await Verify.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task Stays_silent_on_a_chain_split_across_a_local()
    {
        // The FilterOn may have been applied before the local was assigned: never a false positive.
        string code = InMethod(@"
            ICreatePostOperationConfig step = RegisterStep().OnCreate().PostOperation().FilterOn(""name"");
            step.Handle(H);");
        await Verify.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task Flags_a_filter_required_message_on_the_type_stated_paths()
    {
        // On<CreateRequest>() / OnMessage<TMarker>() have no FilterOn, so building a Create/Update step always fails.
        string code = InMethod(@"
            RegisterStep().On<Microsoft.Xrm.Sdk.Messages.CreateRequest>().PostOperation().{|#0:Handle|}(H);
            RegisterStep().OnMessage<UpdateMarker>().PostOperation().{|#1:Handle|}(H);
            RegisterStep().On<Microsoft.Xrm.Sdk.Messages.UpdateRequest>().PostOperation().{|#2:Handle|}(H);
            RegisterStep().OnMessage<Microsoft.Xrm.Sdk.Messages.DeleteRequest>().PostOperation().Handle(H);");
        const string createHint = "use the typed OnCreate() trigger, which offers .FilterOn(...), instead of a request-typed trigger";
        const string updateHint = "use the typed OnUpdate() trigger, which offers .FilterOn(...), instead of a request-typed trigger";
        await Verify.VerifyAnalyzerAsync(code,
            new DiagnosticResult(MissingFilterAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(0).WithArguments("Create", createHint),
            new DiagnosticResult(MissingFilterAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(1).WithArguments("Update", updateHint),
            new DiagnosticResult(MissingFilterAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(2).WithArguments("Update", updateHint));
    }

    // The shape of the real builder surface: generic config interfaces, and Handle(Delegate), the overload a handler
    // taking the generated {Handler}Context binds to, declared once on the IStepConfig<TEntity> base.
    private const string DelegateHarness = @"
namespace Vela.Steps
{
    public interface IFluentStep { }
    public interface IStepConfig<TEntity> : IFluentStep { void Handle(System.Delegate handler); }
    public interface ITrigger<TEntity> : IFluentStep { IStage<TEntity> OnCreate(); IStage<TEntity> OnUpdate(); IDeleteStage<TEntity> OnDelete(); IPermissiveStage<TEntity> OnMessage<TMessage>() where TMessage : class; }
    public interface IStage<TEntity> : IFluentStep { ISyncMode<ICreatePreOperationConfig<TEntity>> PreOperation(); ISyncMode<IUpdatePostOperationConfig<TEntity>> PostOperation(); }
    public interface IDeleteStage<TEntity> : IFluentStep { ISyncMode<IDeletePostOperationConfig<TEntity>> PostOperation(); }
    public interface IPermissiveStage<TEntity> : IFluentStep { ISyncMode<IPermissivePostOperationConfig<TEntity>> PostOperation(); }
    public interface ISyncMode<out TConfig> : IFluentStep { TConfig Sync(); }
    public interface ICreatePreOperationConfig<TEntity> : IStepConfig<TEntity> { ICreatePreOperationConfig<TEntity> FilterOn(string a); void Handle(System.Action<object> h); }
    public interface IUpdatePostOperationConfig<TEntity> : IStepConfig<TEntity> { IUpdatePostOperationConfig<TEntity> FilterOn(string a); IUpdatePostOperationConfig<TEntity> WithPreImage(string a); void Handle(System.Action<object> h); }
    public interface IDeletePostOperationConfig<TEntity> : IStepConfig<TEntity> { void Handle(System.Action<object> h); }
    public interface IPermissivePostOperationConfig<TEntity> : IStepConfig<TEntity> { void Handle(System.Action<object> h); }
}

namespace Vela.Constants
{
    public sealed class CustomMessageAttribute : System.Attribute { public CustomMessageAttribute(string messageName) { } }
}

namespace Demo
{
    using Vela.Steps;

    [Vela.Constants.CustomMessage(""Update"")]
    public class UpdateMarker { }

    public class OnXContext { }

    public class Use
    {
        private ITrigger<string> RegisterStep() => null!;
        private void H(OnXContext ctx) { }
        public void M()
        {
            BODY
        }
    }
}
";

    [Fact]
    public async Task Flags_a_handler_bound_through_the_base_Delegate_overload()
    {
        // #727: .Handle(OnX) with a generated context binds to IStepConfig<TEntity>.Handle(Delegate), whose declaring
        // type names no message. The rule reads the step config from the receiver instead.
        string code = DelegateHarness.Replace("BODY", @"
            RegisterStep().OnUpdate().PostOperation().Sync().{|#0:Handle|}(H);
            RegisterStep().OnCreate().PreOperation().Sync().{|#1:Handle|}(H);
            RegisterStep().OnUpdate().PostOperation().Sync().WithPreImage(""creditlimit"").{|#2:Handle|}(H);
            RegisterStep().OnMessage<UpdateMarker>().PostOperation().Sync().{|#3:Handle|}(H);
            RegisterStep().OnUpdate().PostOperation().Sync().FilterOn(""creditlimit"").Handle(H);
            RegisterStep().OnDelete().PostOperation().Sync().Handle(H);");
        await Verify.VerifyAnalyzerAsync(code, Missing(0, "Update"), Missing(1, "Create"), Missing(2, "Update"),
            new DiagnosticResult(MissingFilterAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(3)
                .WithArguments("Update", "use the typed OnUpdate() trigger, which offers .FilterOn(...), instead of a request-typed trigger"));
    }
}
