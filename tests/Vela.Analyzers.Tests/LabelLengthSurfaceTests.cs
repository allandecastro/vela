using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using Verify = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.LabelLengthAnalyzer>;

namespace Vela.Analyzers.Tests;

// VELA028 checks each builder surface the compilation has, even when the others are absent: a project may reference
// the step builder without the Custom API builders, or declare request models without response models.
public sealed class LabelLengthSurfaceTests
{
    private static string Text(int length) => "\"" + new string('a', length) + "\"";

    private static DiagnosticResult Expected(string label, int length, int max) =>
        new DiagnosticResult(LabelLengthAnalyzer.Rule).WithLocation(0).WithArguments(label, length, max);

    private static string Use(string surface, string body) => "#nullable enable\n" + surface + @"
namespace Demo
{
    public class Use : Base
    {
        public void M()
        {
            " + body + @"
        }
    }
}
";

    [Fact]
    public async Task The_step_builder_alone_is_checked()
    {
        const string surface = @"
namespace Vela.Steps
{
    public interface IFluentStep { }
    public interface IFakeStep : IFluentStep { IFakeStep WithDescription(string description); void Handle(); }
}
namespace Demo { public class Base { protected Vela.Steps.IFakeStep RegisterStep() => null!; } }
";
        await Verify.VerifyAnalyzerAsync(
            Use(surface, $"RegisterStep().WithDescription({{|#0:{Text(226)}|}}).Handle();"),
            new DiagnosticResult(LabelLengthAnalyzer.StepRule).WithLocation(0).WithArguments(226, 225, 31));
    }

    [Fact]
    public async Task The_metadata_builder_alone_is_checked()
    {
        const string surface = @"
namespace Vela.CustomApi
{
    public interface ICustomApiMetadata<out TSelf> { TSelf DisplayName(string displayName); }
}
namespace Demo { public class Base { protected Vela.CustomApi.ICustomApiMetadata<object> Api() => null!; } }
";
        await Verify.VerifyAnalyzerAsync(
            Use(surface, $"Api().DisplayName({{|#0:{Text(101)}|}});"),
            Expected("The Custom API display name", 101, 100));
    }

    [Fact]
    public async Task The_lightweight_builder_alone_is_checked()
    {
        const string surface = @"
namespace Vela.CustomApi
{
    public interface ICustomApiBuilder
    {
        ICustomApiBuilder RequestParameter<TParameter>(string name, bool optional = false, string? description = null);
    }
}
namespace Demo { public class Base { protected Vela.CustomApi.ICustomApiBuilder Light() => null!; } }
";
        await Verify.VerifyAnalyzerAsync(
            Use(surface, $"Light().RequestParameter<string>(\"Name\", false, {{|#0:{Text(301)}|}});"),
            Expected("The description of request parameter 'Name'", 301, 300));
    }

    [Fact]
    public async Task The_parameter_builder_alone_is_checked()
    {
        const string surface = @"
namespace Microsoft.Xrm.Sdk { public class OrganizationRequest { } }
namespace Vela.CustomApi
{
    using System;
    using System.Linq.Expressions;
    public interface ICustomApiParameterBuilder<TModel> where TModel : class
    {
        ICustomApiParameterBuilder<TModel> Add<TProperty>(Expression<Func<TModel, TProperty>> property, bool optional, string? description = null);
    }
}
namespace Demo
{
    public sealed class Req : Microsoft.Xrm.Sdk.OrganizationRequest { public string? Name { get; set; } }
    public class Base { protected Vela.CustomApi.ICustomApiParameterBuilder<Req> Parameters() => null!; }
}
";
        await Verify.VerifyAnalyzerAsync(
            Use(surface, $"Parameters().Add(x => x.Name, false, {{|#0:{Text(301)}|}});"),
            Expected("The description of request parameter 'Name'", 301, 300));
    }

    [Theory]
    [InlineData("OrganizationRequest", "request parameter", 300)]
    [InlineData("OrganizationResponse", "response property", 100)]
    public async Task A_description_attribute_is_checked_with_only_one_kind_of_model(string baseType, string kind, int max)
    {
        string code = @"#nullable enable
namespace Microsoft.Xrm.Sdk { public class " + baseType + @" { } }
namespace Demo
{
    using System.ComponentModel;
    public sealed class Model : Microsoft.Xrm.Sdk." + baseType + @"
    {
        [Description({|#0:" + Text(max + 1) + @"|})]
        public string? Value { get; set; }
    }
}
";
        await Verify.VerifyAnalyzerAsync(code, Expected($"The description of {kind} 'Value'", max + 1, max));
    }
}
