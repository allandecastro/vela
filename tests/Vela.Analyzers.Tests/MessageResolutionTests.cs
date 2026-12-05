using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using DuplicateTrigger = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.DuplicateStepTriggerAnalyzer>;
using MissingFilter = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.MissingFilterAnalyzer>;
using SetState = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.SetStateStepAnalyzer>;
using TypedTrigger = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.TypedTriggerRequiredAnalyzer>;

namespace Vela.Analyzers.Tests;

// The message a request or marker type names, resolved once (FluentStep.MessageOf / SdkMessageOf) as the runtime does
// (ExpressionHelper.TryGetMessageName, StepBuilder.SetMessageFrom): the RequestName its parameterless constructor sets,
// then [CustomMessage], then [SdkMessage] read up the base types. The harness mirrors the real surface: generic
// configs reached through .Sync()/.Async(), Handle(Delegate) declared on IStepConfig<TEntity>, Vela.Messages'
// TypedRequest / CustomApiRequest(string) bases, and the requests and On{Api}() extensions `vela models` generates.
public sealed class MessageResolutionTests
{
    private const string Harness = @"
namespace Microsoft.Xrm.Sdk
{
    public class Entity { }
    public abstract class OrganizationRequest
    {
        public string RequestName { get; set; }
        public System.Collections.Generic.Dictionary<string, object> Parameters { get; } = new System.Collections.Generic.Dictionary<string, object>();
    }
}

namespace Microsoft.Crm.Sdk.Messages
{
    public sealed class SetStateRequest : Microsoft.Xrm.Sdk.OrganizationRequest { public SetStateRequest() { RequestName = ""SetState""; } }
}

namespace Vela.Messages
{
    [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
    public sealed class SdkMessageAttribute : System.Attribute { public SdkMessageAttribute(string messageName) { } }

    public abstract class TypedRequest : Microsoft.Xrm.Sdk.OrganizationRequest
    {
        protected void Set<T>(T value, string name = """") => Parameters[name] = value;
    }

    public abstract class CustomApiRequest : TypedRequest
    {
        protected CustomApiRequest(string apiUniqueName) => RequestName = apiUniqueName;
    }

    public sealed class CreateRequest<TEntity> : TypedRequest where TEntity : Microsoft.Xrm.Sdk.Entity
    {
        public CreateRequest() { RequestName = ""Create""; }
    }
}

namespace Vela.Constants
{
    [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class CustomMessageAttribute : System.Attribute { public CustomMessageAttribute(string messageName) { } }
}

namespace Vela.Steps
{
    using System;
    using System.Linq.Expressions;
    using Microsoft.Xrm.Sdk;

    public interface IFluentStep { }
    public interface IStepConfig<TEntity> : IFluentStep where TEntity : Entity { void Handle(Delegate handler); }
    public interface ISyncMode<out TConfig> : IFluentStep { TConfig Sync(); }
    public interface ISyncAsyncMode<out TConfig> : IFluentStep { TConfig Sync(); TConfig Async(); }
    public interface IAsyncMode<out TConfig> : IFluentStep { TConfig Async(); }

    public interface IStepTrigger<TEntity> : IFluentStep where TEntity : Entity
    {
        IPermissiveStages<TEntity> OnCreate();
        IPermissiveStages<TEntity> OnUpdate();
        IPermissiveStages<TEntity> OnDelete();
        IPermissiveStages<TEntity> OnMessage<TMessage>() where TMessage : class;
        ITypedStages<TEntity, TRequest> On<TRequest>() where TRequest : OrganizationRequest, new();
        IAsyncOnlyTypedStages<TEntity, TRequest> OnAsyncOnly<TRequest>() where TRequest : OrganizationRequest, new();
        ITypedStages<TEntity, TRequest> Other<TRequest>() where TRequest : OrganizationRequest, new();
    }

    public interface IPermissiveStages<TEntity> : IFluentStep where TEntity : Entity
    {
        ISyncMode<IPermissivePreOperationConfig<TEntity>> PreOperation();
        ISyncAsyncMode<IPermissivePostOperationConfig<TEntity>> PostOperation();
    }

    public interface ITypedStages<TEntity, TRequest> : IFluentStep where TEntity : Entity where TRequest : OrganizationRequest, new()
    {
        ISyncMode<ITypedPreOperationConfig<TEntity, TRequest>> PreOperation();
        ISyncAsyncMode<ITypedPostOperationConfig<TEntity, TRequest>> PostOperation();
    }

    public interface IAsyncOnlyTypedStages<TEntity, TRequest> : IFluentStep where TEntity : Entity where TRequest : OrganizationRequest, new()
    {
        IAsyncMode<ITypedPostOperationConfig<TEntity, TRequest>> PostOperation();
    }

    public interface IPermissivePreOperationConfig<TEntity> : IStepConfig<TEntity> where TEntity : Entity
    {
        IPermissivePreOperationConfig<TEntity> WithPreImage(params Expression<Func<TEntity, object>>[] attributes);
        void Handle(Action<object> handler);
    }

    public interface IPermissivePostOperationConfig<TEntity> : IStepConfig<TEntity> where TEntity : Entity
    {
        IPermissivePostOperationConfig<TEntity> WithPreImage(params Expression<Func<TEntity, object>>[] attributes);
        IPermissivePostOperationConfig<TEntity> WithPostImage(params Expression<Func<TEntity, object>>[] attributes);
        void Handle(Action<object> handler);
    }

    public interface ITypedPreOperationConfig<TEntity, TRequest> : IStepConfig<TEntity> where TEntity : Entity where TRequest : OrganizationRequest, new()
    {
        ITypedPreOperationConfig<TEntity, TRequest> WithPreImage(params Expression<Func<TEntity, object>>[] attributes);
        void Handle(Action<object> handler);
    }

    public interface ITypedPostOperationConfig<TEntity, TRequest> : IStepConfig<TEntity> where TEntity : Entity where TRequest : OrganizationRequest, new()
    {
        ITypedPostOperationConfig<TEntity, TRequest> WithPreImage(params Expression<Func<TEntity, object>>[] attributes);
        ITypedPostOperationConfig<TEntity, TRequest> WithPostImage(params Expression<Func<TEntity, object>>[] attributes);
        void Handle(Action<object> handler);
    }
}

namespace Demo
{
    using Vela.Steps;

    public class Account : Microsoft.Xrm.Sdk.Entity { public string Name { get; set; } }

    public abstract class EntityPluginBase<TEntity> where TEntity : Microsoft.Xrm.Sdk.Entity
    {
        protected IStepTrigger<TEntity> RegisterStep() => null;
        protected abstract void RegisterPluginSteps();
    }

    public class OnXContext { }
}
";

    // A plugin whose RegisterPluginSteps() body is `steps`, plus the request types `types` (namespace Demo).
    private static string Plugin(string types, string steps) => Harness + @"
namespace Demo
{
    " + types + @"

    public sealed class Use : EntityPluginBase<Account>
    {
        private void H(OnXContext ctx) { }
        protected override void RegisterPluginSteps()
        {
            " + steps + @"
        }
    }
}
";

    // What `vela models --custom-apis` emits: a CustomApiRequest with `: base(""name"")`, and its On{Api}() trigger.
    private const string GeneratedCustomApi = @"
    public partial class new_ScoreRequest : Vela.Messages.CustomApiRequest
    {
        public new_ScoreRequest() : base(""new_Score"")
        {
        }

        public string Reason { get => null; set => Set(value); }
    }

    public partial class new_RankRequest : Vela.Messages.CustomApiRequest
    {
        public new_RankRequest() : base(""new_Rank"")
        {
        }
    }

    internal static class new_ScoreStepExtensions
    {
        public static Vela.Steps.ITypedStages<Account, new_ScoreRequest> Onnew_Score(this Vela.Steps.IStepTrigger<Account> builder) => builder.On<new_ScoreRequest>();
    }

    internal static class new_RankStepExtensions
    {
        public static Vela.Steps.IAsyncOnlyTypedStages<TEntity, new_RankRequest> Onnew_Rank<TEntity>(this Vela.Steps.IStepTrigger<TEntity> builder) where TEntity : Microsoft.Xrm.Sdk.Entity => builder.OnAsyncOnly<new_RankRequest>();
    }";

    // What `vela models --messages` emits: a TypedRequest that sets RequestName in its constructor.
    private const string GeneratedSdkMessage = @"
    public partial class new_RecalculateRequest : Vela.Messages.TypedRequest
    {
        public new_RecalculateRequest()
        {
            RequestName = ""new_Recalculate"";
        }
    }";

    private static DiagnosticResult Duplicate(int location, string display) =>
        new DiagnosticResult(DuplicateStepTriggerAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(location).WithArguments(display);

    private static DiagnosticResult Typed(int location, string message, string trigger, string method, string request) =>
        new DiagnosticResult(TypedTriggerRequiredAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(location).WithArguments(message, trigger, method, request);

    private static DiagnosticResult Image(int location, string image, string message, string reason) =>
        new DiagnosticResult(ImageStageAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(location).WithArguments(image, message, reason);

    private static async Task VerifyImageAsync(string code, params DiagnosticResult[] expected)
    {
        var test = new Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerTest<ImageStageAnalyzer, DefaultVerifier> { TestCode = code };
        test.ExpectedDiagnostics.AddRange(expected);
        await test.RunAsync();
    }

    // ---- VELA008 ----

    [Fact]
    public async Task VELA008_flags_two_steps_on_one_generated_custom_api_request()
    {
        string code = Plugin(GeneratedCustomApi,
            "RegisterStep().On<new_ScoreRequest>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#0:On<new_ScoreRequest>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<new_RankRequest>().PostOperation().Sync().Handle(H);");
        await DuplicateTrigger.VerifyAnalyzerAsync(code, Duplicate(0, "message 'new_score' at postoperation (sync)"));
    }

    [Fact]
    public async Task VELA008_flags_two_steps_through_the_generated_trigger_extension()
    {
        string code = Plugin(GeneratedCustomApi,
            "RegisterStep().Onnew_Score().PreOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#0:Onnew_Score|}().PreOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#1:On<new_ScoreRequest>|}().PreOperation().Sync().Handle(H);\n" +
            "RegisterStep().Onnew_Rank().PostOperation().Async().Handle(H);\n" +
            "RegisterStep().{|#2:Onnew_Rank|}().PostOperation().Async().Handle(H);");
        await DuplicateTrigger.VerifyAnalyzerAsync(code,
            Duplicate(0, "message 'new_score' at preoperation (sync)"),
            Duplicate(1, "message 'new_score' at preoperation (sync)"),
            Duplicate(2, "message 'new_rank' at postoperation (async)"));
    }

    [Fact]
    public async Task VELA008_flags_two_steps_on_one_generated_sdk_message_request()
    {
        string code = Plugin(GeneratedSdkMessage,
            "RegisterStep().On<new_RecalculateRequest>().PostOperation().Async().Handle(H);\n" +
            "RegisterStep().{|#0:On<new_RecalculateRequest>|}().PostOperation().Async().Handle(H);");
        await DuplicateTrigger.VerifyAnalyzerAsync(code, Duplicate(0, "message 'new_recalculate' at postoperation (async)"));
    }

    [Fact]
    public async Task VELA008_keys_a_request_by_the_sdkmessage_its_name_maps_to()
    {
        // A request whose constructor sets SetState registers on SetStateDynamicEntity, like SetStateRequest.
        string code = Plugin(@"
    public sealed class StateRequest : Vela.Messages.TypedRequest { public StateRequest() { RequestName = ""SetState""; } }",
            "RegisterStep().On<Microsoft.Crm.Sdk.Messages.SetStateRequest>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#0:On<StateRequest>|}().PostOperation().Sync().Handle(H);");
        await DuplicateTrigger.VerifyAnalyzerAsync(code, Duplicate(0, "message 'setstatedynamicentity' at postoperation (sync)"));
    }

    [Fact]
    public async Task VELA008_does_not_follow_an_extension_that_does_more_than_forward()
    {
        string code = Plugin(GeneratedCustomApi + @"
    internal static class Shapes
    {
        public static Vela.Steps.ITypedStages<Account, new_ScoreRequest> Block(this Vela.Steps.IStepTrigger<Account> builder) { return builder.On<new_ScoreRequest>(); }
        public static Vela.Steps.ITypedStages<Account, new_ScoreRequest> Elsewhere(this Vela.Steps.IStepTrigger<Account> builder) => Root.On<new_ScoreRequest>();
        public static Vela.Steps.ITypedStages<Account, new_ScoreRequest> NotAnEntry(this Vela.Steps.IStepTrigger<Account> builder) => builder.Other<new_ScoreRequest>();
        public static Vela.Steps.ITypedStages<Account, new_ScoreRequest> TwoArgs(this Vela.Steps.IStepTrigger<Account> builder, int unused) => builder.On<new_ScoreRequest>();
        public static Vela.Steps.ITypedStages<Account, new_ScoreRequest> Plain(Vela.Steps.IStepTrigger<Account> builder) => builder.On<new_ScoreRequest>();
        public static Vela.Steps.IStepTrigger<Account> Root = null;
    }",
            "RegisterStep().Block().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().Block().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().Elsewhere().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().Elsewhere().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().NotAnEntry().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().NotAnEntry().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().Other<new_ScoreRequest>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().Other<new_ScoreRequest>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().TwoArgs(1).PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().TwoArgs(1).PostOperation().Sync().Handle(H);\n" +
            "Shapes.Plain(RegisterStep()).PostOperation().Sync().Handle(H);\n" +
            "Shapes.Plain(RegisterStep()).PostOperation().Sync().Handle(H);");
        await DuplicateTrigger.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task VELA008_stays_silent_when_the_name_is_not_a_constant()
    {
        string code = Plugin(@"
    public sealed class Computed : Vela.Messages.TypedRequest { public Computed() { RequestName = Names.Score(); } }
    public sealed class FromField : Vela.Messages.TypedRequest { public FromField() { RequestName = Names.Field; } }
    public sealed class ComputedApi : Vela.Messages.CustomApiRequest { public ComputedApi() : base(Names.Field) { } }
    public static class Names { public static string Field = ""x""; public static string Score() => ""x""; }",
            "RegisterStep().On<Computed>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<Computed>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<FromField>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<FromField>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<ComputedApi>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<ComputedApi>().PostOperation().Sync().Handle(H);");
        await DuplicateTrigger.VerifyAnalyzerAsync(code);
    }

    // ---- VELA007 ----

    [Fact]
    public async Task VELA007_reads_a_vela_typed_request_and_constructor_set_names()
    {
        string code = Plugin(GeneratedCustomApi + @"
    public sealed class DeleteLike : Vela.Messages.TypedRequest { public DeleteLike() { RequestName = ""Delete""; } }
    public sealed class RouteLike : Vela.Messages.CustomApiRequest { public RouteLike() : base(""RouteTo"") { } }",
            "RegisterStep().On<Vela.Messages.CreateRequest<Account>>().PreOperation().Sync().{|#0:WithPreImage|}(a => a.Name).Handle(H);\n" +
            "RegisterStep().On<DeleteLike>().PostOperation().Sync().{|#1:WithPostImage|}(a => a.Name).Handle(H);\n" +
            "RegisterStep().On<RouteLike>().PostOperation().Sync().{|#2:WithPreImage|}(a => a.Name).Handle(H);\n" +
            "RegisterStep().Onnew_Score().PostOperation().Sync().WithPreImage(a => a.Name).Handle(H);");
        await VerifyImageAsync(code,
            Image(0, "A pre-image", "Create", "there is no prior row state before a create"),
            Image(1, "A post-image", "Delete", "the row no longer exists after a delete"),
            Image(2, "A pre-image", "RouteTo", "Dataverse supports no image on this message"));
    }

    [Fact]
    public async Task VELA007_reads_the_sdkmessage_the_step_registers_on()
    {
        // The runtime checks images against the sdkmessage: an inherited [SdkMessage("RouteTo")] pins it, whatever
        // the request name, and a request name that maps to another sdkmessage is read as that one
        // (SendEmailFromTemplate runs as SendFromTemplate, which takes no image).
        string code = Plugin(@"
    [Vela.Messages.SdkMessage(""RouteTo"")]
    public abstract class RoutedBase : Vela.Messages.TypedRequest { }
    public sealed class Routed : RoutedBase { public Routed() { RequestName = ""new_Route""; } }
    public sealed class FromTemplate : Vela.Messages.TypedRequest { public FromTemplate() { RequestName = ""SendEmailFromTemplate""; } }",
            "RegisterStep().On<Routed>().PostOperation().Sync().{|#0:WithPostImage|}(a => a.Name).Handle(H);\n" +
            "RegisterStep().OnMessage<FromTemplate>().PostOperation().Sync().{|#1:WithPreImage|}(a => a.Name).Handle(H);");
        await VerifyImageAsync(code,
            Image(0, "A post-image", "RouteTo", "Dataverse supports no image on this message"),
            Image(1, "A pre-image", "SendFromTemplate", "Dataverse supports no image on this message"));
    }

    // ---- VELA020 ----

    [Fact]
    public async Task VELA020_reads_a_request_that_sets_Update_in_its_constructor()
    {
        string hint = "use the typed OnUpdate() trigger, which offers .FilterOn(...), instead of a request-typed trigger";
        string code = Plugin(@"
    public sealed class UpdateLike : Vela.Messages.TypedRequest { public UpdateLike() { RequestName = ""Update""; } }",
            "RegisterStep().On<UpdateLike>().PostOperation().Sync().{|#0:Handle|}(H);");
        await MissingFilter.VerifyAnalyzerAsync(code,
            new DiagnosticResult(MissingFilterAnalyzer.DiagnosticId, DiagnosticSeverity.Error).WithLocation(0).WithArguments("Update", hint));
    }

    // ---- VELA022 ----

    [Fact]
    public async Task VELA022_reads_an_inherited_SetState_pin()
    {
        string code = Plugin(@"
    [Vela.Messages.SdkMessage(""SetState"")]
    public class PinnedBase : Vela.Messages.TypedRequest { public PinnedBase() { RequestName = ""new_State""; } }
    public sealed class PinnedDerived : PinnedBase { }
    [Vela.Messages.SdkMessage(""SetStateDynamicEntity"")]
    public sealed class Repinned : PinnedBase { }",
            "RegisterStep().{|#0:On<PinnedDerived>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<Repinned>().PostOperation().Sync().Handle(H);");
        await SetState.VerifyAnalyzerAsync(code,
            new DiagnosticResult(SetStateStepAnalyzer.DiagnosticId, DiagnosticSeverity.Warning).WithLocation(0).WithArguments("PinnedDerived"));
    }

    // ---- VELA023 (and the resolution rules, which it reports directly) ----

    [Fact]
    public async Task VELA023_reads_a_constructor_set_name_and_a_CustomMessage_marker()
    {
        string code = Plugin(@"
    public sealed class UpdateLike : Vela.Messages.TypedRequest { public UpdateLike() { RequestName = ""Update""; } }
    public sealed class CreateApi : Vela.Messages.CustomApiRequest { public CreateApi() : base(""Create"") { } }
    [Vela.Constants.CustomMessage(""Update"")]
    public sealed class UpdateMarker { }",
            "RegisterStep().{|#0:On<UpdateLike>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#1:OnAsyncOnly<CreateApi>|}().PostOperation().Async().Handle(H);\n" +
            "RegisterStep().{|#2:OnMessage<UpdateMarker>|}().PostOperation().Sync().Handle(H);");
        await TypedTrigger.VerifyAnalyzerAsync(code,
            Typed(0, "Update", "OnUpdate", "On", "UpdateLike"),
            Typed(1, "Create", "OnCreate", "OnAsyncOnly", "CreateApi"),
            Typed(2, "Update", "OnUpdate", "OnMessage", "UpdateMarker"));
    }

    [Fact]
    public async Task VELA023_follows_constructor_chains_constants_and_defaults()
    {
        string code = Plugin(@"
    public class Chained : Vela.Messages.TypedRequest
    {
        public Chained() : this(""Update"") { }
        protected Chained(string name) { RequestName = name; }
    }
    public sealed class ConstField : Vela.Messages.TypedRequest { private const string Name = ""Update""; public ConstField() { RequestName = Name; } }
    public sealed class ThisQualified : Vela.Messages.TypedRequest { public ThisQualified() { this.RequestName = ""Update""; } }
    public sealed class BaseQualified : Vela.Messages.TypedRequest { public BaseQualified() { base.RequestName = ""Update""; } }
    public sealed class ExpressionBodied : Vela.Messages.TypedRequest { public ExpressionBodied() => RequestName = ""Update""; }
    public sealed class NameOf : Vela.Messages.TypedRequest { private static void Update() { } public NameOf() { RequestName = nameof(Update); } }
    public sealed class LastWins : Vela.Messages.TypedRequest { public LastWins() { RequestName = ""new_X""; RequestName = ""Update""; } }
    public class Defaulted : Vela.Messages.CustomApiRequest { protected Defaulted(int order, string name = ""Update"") : base(name) { } }
    public sealed class UsesDefault : Defaulted { public UsesDefault() : base(1) { } }
    public sealed class Named : Vela.Messages.CustomApiRequest { public Named() : base(apiUniqueName: ""Update"") { } }
    public class Grandparent : Vela.Messages.CustomApiRequest { public Grandparent() : base(""Update"") { } }
    public class Parent : Grandparent { }
    public sealed class Child : Parent { public Child() { Parameters[""x""] = 1; } }
    public sealed class Parameters2 : Vela.Messages.TypedRequest { public Parameters2() { var local = ""x""; local = ""y""; RequestName = ""Update""; } }",
            "RegisterStep().{|#0:On<Chained>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#1:On<ConstField>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#2:On<ThisQualified>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#3:On<BaseQualified>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#4:On<ExpressionBodied>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#5:On<NameOf>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#6:On<LastWins>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#7:On<UsesDefault>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#8:On<Named>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#9:On<Child>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#10:On<Parameters2>|}().PostOperation().Sync().Handle(H);");
        await TypedTrigger.VerifyAnalyzerAsync(code,
            Typed(0, "Update", "OnUpdate", "On", "Chained"),
            Typed(1, "Update", "OnUpdate", "On", "ConstField"),
            Typed(2, "Update", "OnUpdate", "On", "ThisQualified"),
            Typed(3, "Update", "OnUpdate", "On", "BaseQualified"),
            Typed(4, "Update", "OnUpdate", "On", "ExpressionBodied"),
            Typed(5, "Update", "OnUpdate", "On", "NameOf"),
            Typed(6, "Update", "OnUpdate", "On", "LastWins"),
            Typed(7, "Update", "OnUpdate", "On", "UsesDefault"),
            Typed(8, "Update", "OnUpdate", "On", "Named"),
            Typed(9, "Update", "OnUpdate", "On", "Child"),
            Typed(10, "Update", "OnUpdate", "On", "Parameters2"));
    }

    [Fact]
    public async Task VELA023_follows_the_runtime_order_request_name_then_attributes()
    {
        // The runtime reads the RequestName first; only an empty one falls back to [CustomMessage] (on the type
        // itself: it is not inherited), then [SdkMessage] (inherited).
        string code = Plugin(@"
    [Vela.Constants.CustomMessage(""Update"")]
    public sealed class NamedFirst : Vela.Messages.TypedRequest { public NamedFirst() { RequestName = ""new_Score""; } }
    [Vela.Constants.CustomMessage(""Update"")]
    public sealed class EmptyName : Vela.Messages.TypedRequest { public EmptyName() { RequestName = "" ""; } }
    [Vela.Constants.CustomMessage(""Update"")]
    public sealed class NullName : Vela.Messages.TypedRequest { public NullName() { RequestName = null; } }
    [Vela.Constants.CustomMessage(""Update"")]
    public class MarkerBase { }
    public sealed class MarkerChild : MarkerBase { }
    [Vela.Messages.SdkMessage(""Update"")]
    public class PinnedBase { }
    public sealed class PinnedChild : PinnedBase { }
    [Vela.Constants.CustomMessage(""Update"")]
    [Vela.Messages.SdkMessage(""new_Pinned"")]
    public sealed class Both { }",
            "RegisterStep().On<NamedFirst>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#0:On<EmptyName>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#1:On<NullName>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().OnMessage<MarkerChild>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#2:OnMessage<PinnedChild>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#3:OnMessage<Both>|}().PostOperation().Sync().Handle(H);");
        await TypedTrigger.VerifyAnalyzerAsync(code,
            Typed(0, "Update", "OnUpdate", "On", "EmptyName"),
            Typed(1, "Update", "OnUpdate", "On", "NullName"),
            Typed(2, "Update", "OnUpdate", "OnMessage", "PinnedChild"),
            Typed(3, "Update", "OnUpdate", "OnMessage", "Both"));
    }

    [Fact]
    public async Task VELA023_reads_only_a_public_parameterless_constructor_of_a_concrete_request()
    {
        // Activator needs a public parameterless constructor and a concrete OrganizationRequest; otherwise the
        // runtime goes to the attributes, and so does the analyzer.
        string code = Plugin(@"
    [Vela.Constants.CustomMessage(""new_Score"")]
    public sealed class InternalCtor : Vela.Messages.TypedRequest { internal InternalCtor() { RequestName = ""Update""; } }
    [Vela.Constants.CustomMessage(""new_Score"")]
    public sealed class ArgCtor : Vela.Messages.TypedRequest { public ArgCtor(int x) { RequestName = ""Update""; } }
    [Vela.Constants.CustomMessage(""new_Score"")]
    public sealed class NotARequest { public string RequestName { get; set; } public NotARequest() { RequestName = ""Update""; } }
    [Vela.Constants.CustomMessage(""Update"")]
    public sealed class Hiding : Vela.Messages.TypedRequest { public new string RequestName { get; set; } public Hiding() { RequestName = ""new_Score""; } }",
            "RegisterStep().OnMessage<InternalCtor>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().OnMessage<ArgCtor>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().OnMessage<NotARequest>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#0:OnMessage<Hiding>|}().PostOperation().Sync().Handle(H);");
        await TypedTrigger.VerifyAnalyzerAsync(code, Typed(0, "Update", "OnUpdate", "OnMessage", "Hiding"));
    }

    [Fact]
    public async Task VELA023_stays_silent_when_the_constructor_is_not_statically_known()
    {
        // Each type also carries [CustomMessage("Update")]: an unknown constructor makes the whole name unknown, so
        // the attribute (which the runtime reads only when the RequestName is empty) is not read either.
        const string M = @"[Vela.Constants.CustomMessage(""Update"")] ";
        string code = Plugin(@"
    public static class Names { public static string Field = ""Update""; public static void Touch() { } }
    " + M + @"public sealed class Conditional : Vela.Messages.TypedRequest { public Conditional() { if (Names.Field != null) { RequestName = ""Update""; } } }
    " + M + @"public sealed class Computed : Vela.Messages.TypedRequest { public Computed() { RequestName = Names.Field; } }
    " + M + @"public sealed class CallsOut : Vela.Messages.TypedRequest { public CallsOut() { Names.Touch(); } }
    " + M + @"public sealed class Compound : Vela.Messages.TypedRequest { public Compound() { RequestName += ""date""; } }
    " + M + @"public sealed class Lambda : Vela.Messages.TypedRequest { public Lambda() { System.Action a = () => RequestName = ""Update""; } }
    " + M + @"public sealed class ComputedApi : Vela.Messages.CustomApiRequest { public ComputedApi() : base(Names.Field) { } }
    public class TakesName : Vela.Messages.TypedRequest { protected TakesName(string name, string other) { RequestName = other; } }
    " + M + @"public sealed class PassesOne : TakesName { public PassesOne() : base(""Update"", Names.Field) { } }
    " + M + @"public sealed class Unbound : Vela.Messages.TypedRequest { public Unbound() { {|CS0103:Missing|} = 1; } }
    " + M + @"public sealed class UnboundBase : Vela.Messages.TypedRequest { public UnboundBase() : {|CS1729:base|}({|CS0103:Missing|}) { } }
    " + M + @"public sealed class UserNameOf : Vela.Messages.TypedRequest { private static string nameof(string s) => s; public UserNameOf() { var s = nameof(""x""); } }
    public class OptionalBase : Vela.Messages.TypedRequest { protected OptionalBase(string name = ""Update"") { RequestName = name; } }
    " + M + @"public sealed class ImplicitOptional : OptionalBase { }
    " + M + @"public sealed class ExplicitOptional : OptionalBase { public ExplicitOptional() { } }
    public class DefaultedApi : Vela.Messages.CustomApiRequest { protected DefaultedApi(string name = ""Update"") : base(name) { } }
    public sealed class OverridesDefault : DefaultedApi { public OverridesDefault() : base(Names.Field) { } }
    public sealed class OtherInstance : Vela.Messages.TypedRequest { public OtherInstance() { var other = new Conditional(); other.RequestName = ""Update""; } }",
            "RegisterStep().On<Conditional>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<Computed>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<CallsOut>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<Compound>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<Lambda>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<ComputedApi>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<PassesOne>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<Unbound>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<UnboundBase>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<UserNameOf>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<ImplicitOptional>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<ExplicitOptional>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<OverridesDefault>().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<OtherInstance>().PostOperation().Sync().Handle(H);");
        await TypedTrigger.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task VELA023_reads_params_arguments_sdk_bases_and_suffix_edge_cases()
    {
        string code = Plugin(@"
    public class Spread : Vela.Messages.TypedRequest { protected Spread(string name, params string[] rest) { RequestName = name; } }
    public sealed class SpreadUser : Spread { public SpreadUser() : base(""Update"", ""a"", ""b"") { } }
    public sealed class DerivedSdk : Microsoft.Xrm.Sdk.Messages.UpdateRequest { }
}
namespace Microsoft.Xrm.Sdk.Messages
{
    public class UpdateRequest : Microsoft.Xrm.Sdk.OrganizationRequest { }
    public sealed class Request : Microsoft.Xrm.Sdk.OrganizationRequest { public Request() { RequestName = ""Update""; } }
    public sealed class UpdateThing : Microsoft.Xrm.Sdk.OrganizationRequest { public UpdateThing() { RequestName = ""Update""; } }
}
namespace Demo
{",
            "RegisterStep().{|#0:On<SpreadUser>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#1:On<DerivedSdk>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#2:On<Microsoft.Xrm.Sdk.Messages.Request>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().{|#3:On<Microsoft.Xrm.Sdk.Messages.UpdateThing>|}().PostOperation().Sync().Handle(H);");
        await TypedTrigger.VerifyAnalyzerAsync(code,
            Typed(0, "Update", "OnUpdate", "On", "SpreadUser"),
            Typed(1, "Update", "OnUpdate", "On", "DerivedSdk"),
            Typed(2, "Update", "OnUpdate", "On", "Request"),
            Typed(3, "Update", "OnUpdate", "On", "UpdateThing"));
    }

    [Fact]
    public async Task VELA023_reads_a_request_declared_in_another_file()
    {
        var test = new Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerTest<TypedTriggerRequiredAnalyzer, DefaultVerifier>();
        test.TestState.Sources.Add(Plugin(string.Empty, "RegisterStep().{|#0:On<UpdateElsewhere>|}().PostOperation().Sync().Handle(H);"));
        test.TestState.Sources.Add(@"namespace Demo { public sealed class UpdateElsewhere : Vela.Messages.TypedRequest { public UpdateElsewhere() { RequestName = ""Update""; } } }");
        test.ExpectedDiagnostics.Add(Typed(0, "Update", "OnUpdate", "On", "UpdateElsewhere"));
        await test.RunAsync();
    }

    [Theory]
    [InlineData("")]                 // implicit constructors
    [InlineData("public C{0}() {{ }}")]  // explicit constructors without an initializer
    [InlineData("public C{0}() : base() {{ }}")]  // explicit base() initializers
    public async Task VELA023_gives_up_past_the_constructor_depth_bound(string constructor)
    {
        // Sixteen hops are followed; a deeper chain is left unknown rather than walked without bound (and an unknown
        // name skips the attributes too).
        var types = new System.Text.StringBuilder("public class C0 : Vela.Messages.CustomApiRequest { public C0() : base(\"Update\") { } }\n");
        for (int i = 1; i <= 16; i++)
        {
            types.Append(i == 16 ? "    [Vela.Constants.CustomMessage(\"Update\")]" : "    ")
                .Append("public class C").Append(i).Append(" : C").Append(i - 1).Append(" { ")
                .Append(string.Format(System.Globalization.CultureInfo.InvariantCulture, constructor, i)).Append(" }\n");
        }

        string code = Plugin(types.ToString(),
            "RegisterStep().{|#0:On<C14>|}().PostOperation().Sync().Handle(H);\n" +
            "RegisterStep().On<C16>().PostOperation().Sync().Handle(H);");
        await TypedTrigger.VerifyAnalyzerAsync(code, Typed(0, "Update", "OnUpdate", "On", "C14"));
    }

    [Fact]
    public async Task Requests_from_a_referenced_assembly_are_read_through_their_attributes_only()
    {
        // A request compiled into another assembly (the scaffold's Shared project) has no constructor source: its
        // name is unknown (VELA023 silent), while an [SdkMessage] on it still pins the sdkmessage (VELA022 reports).
        MetadataReference shared = SharedAssembly.Reference;
        string code = @"
namespace Vela.Steps
{
    public interface IFluentStep { }
    public interface IStepTrigger : IFluentStep
    {
        IConfig OnUpdate();
        IConfig On<TRequest>() where TRequest : Microsoft.Xrm.Sdk.OrganizationRequest, new();
    }
    public interface IConfig : IFluentStep { void Handle(); }
}
namespace Demo
{
    public class Use
    {
        private Vela.Steps.IStepTrigger RegisterStep() => null;
        public void M()
        {
            RegisterStep().On<Shared.UpdateApi>().Handle();
            RegisterStep().On<Shared.UpdateSdk>().Handle();
            RegisterStep().{|#0:On<Shared.PinnedState>|}().Handle();
        }
    }
}
";
        var typed = new Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerTest<TypedTriggerRequiredAnalyzer, DefaultVerifier> { TestCode = code };
        typed.TestState.AdditionalReferences.Add(shared);
        await typed.RunAsync();

        var setState = new Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerTest<SetStateStepAnalyzer, DefaultVerifier> { TestCode = code };
        setState.TestState.AdditionalReferences.Add(shared);
        setState.ExpectedDiagnostics.Add(new DiagnosticResult(SetStateStepAnalyzer.DiagnosticId, DiagnosticSeverity.Warning).WithLocation(0).WithArguments("PinnedState"));
        await setState.RunAsync();
    }

    private static class SharedAssembly
    {
        public static MetadataReference Reference { get; } = Build();

        private static MetadataReference Build()
        {
            Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                "Shared",
                [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(@"
namespace Microsoft.Xrm.Sdk { public abstract class OrganizationRequest { public string RequestName { get; set; } } }
namespace Vela.Messages
{
    [System.AttributeUsage(System.AttributeTargets.Class, Inherited = true)]
    public sealed class SdkMessageAttribute : System.Attribute { public SdkMessageAttribute(string messageName) { } }
    public abstract class TypedRequest : Microsoft.Xrm.Sdk.OrganizationRequest { }
    public abstract class CustomApiRequest : TypedRequest { protected CustomApiRequest(string apiUniqueName) => RequestName = apiUniqueName; }
}
namespace Shared
{
    public sealed class UpdateApi : Vela.Messages.CustomApiRequest { public UpdateApi() : base(""Update"") { } }
    public sealed class UpdateSdk : Vela.Messages.TypedRequest { public UpdateSdk() { RequestName = ""Update""; } }
    [Vela.Messages.SdkMessage(""SetState"")]
    public sealed class PinnedState : Vela.Messages.TypedRequest { public PinnedState() { RequestName = ""new_State""; } }
}")],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var stream = new System.IO.MemoryStream();
            Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(stream);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return MetadataReference.CreateFromImage(stream.ToArray());
        }
    }
}
