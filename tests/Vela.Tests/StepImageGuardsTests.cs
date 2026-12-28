using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Vela.Plugin;
using Vela.Steps;
using Xunit;

namespace Vela.Tests
{
    // vela#741: an image the message and stage do not support fails the build with the reason (CS0619 from the
    // generated StepImageGuards), not a bare CS1061; an allowed image is not affected.
    public sealed class StepImageGuardsTests
    {
        [Theory]
        [InlineData("OnCreate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name)",
            "Create has no pre-image: the record does not exist yet. Read the Target, or capture a post-image at PostOperation.")]
        [InlineData("OnCreateMultiple().PreOperation().Sync().FilterOn(a => a.Name).WithPreImage(\"Snap\", a => a.Name)",
            "CreateMultiple has no pre-image: the record does not exist yet. Read the Target, or capture a post-image at PostOperation.")]
        [InlineData("OnUpdate().PreOperation().Sync().FilterOn(a => a.Name).WithPostImage(a => a.Name)",
            "A post-image is captured at PostOperation only: at PreOperation the operation has not run yet. Register the step at PostOperation, or read the Target.")]
        [InlineData("OnDelete().PostOperation().Async().WithPostImage(a => a.Name)",
            "Delete has no post-image: the record no longer exists after the operation. Capture a pre-image.")]
        [InlineData("OnRetrieve().PostOperation().Sync().WithPreImage(a => a.Name)",
            "OnRetrieve() steps capture no entity image.")]
        [InlineData("OnMessage<Vela.Tests.Guard741Message>().PreValidation().Sync().WithPostImage(a => a.Name)",
            "A post-image is captured at PostOperation only: at PreValidation the operation has not run yet. Register the step at PostOperation, or read the Target.")]
        [InlineData("On<Microsoft.Xrm.Sdk.Messages.UpdateRequest>().PreOperation().Sync().WithPostImage(a => a.Name)",
            "A post-image is captured at PostOperation only: at PreOperation the operation has not run yet. Register the step at PostOperation, or read the Target.")]
        public void A_forbidden_image_fails_the_build_with_the_reason(string chain, string reason)
        {
            Diagnostic error = Assert.Single(Compile(chain), d => d.Severity == DiagnosticSeverity.Error);

            Assert.Equal("CS0619", error.Id);
            Assert.EndsWith($"is obsolete: '{reason}'", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        }

        [Theory]
        [InlineData("OnCreate().PostOperation().Sync().FilterOn(a => a.Name).WithPostImage(a => a.Name)")]
        [InlineData("OnUpdate().PreValidation().Sync().FilterOn(a => a.Name).WithPreImage(\"Snap\", a => a.Name)")]
        [InlineData("OnUpdate().PostOperation().Sync().FilterOn(a => a.Name).WithPreImage(a => a.Name).WithPostImage(a => a.Name)")]
        [InlineData("OnDelete().PreOperation().Sync().WithPreImage(a => a.Name)")]
        [InlineData("OnMessage<Vela.Tests.Guard741Message>().PostOperation().Sync().WithPostImage(a => a.Name)")]
        public void An_allowed_image_still_compiles(string chain)
        {
            Assert.DoesNotContain(Compile(chain), d => d.Severity == DiagnosticSeverity.Error);
        }

        // Each guard stands exactly where the config offers no such method: none shadows a real image method, and
        // every config without one has its guard.
        [Fact]
        public void Every_config_without_an_image_method_has_its_guard_and_no_other()
        {
            ILookup<Type, MethodInfo> guards = typeof(StepImageGuards).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .ToLookup(m => m.GetParameters()[0].ParameterType.GetGenericTypeDefinition());
            IEnumerable<Type> configs = typeof(IStepTrigger<>).Assembly.GetExportedTypes()
                .Where(t => t.IsInterface && t.Namespace == "Vela.Steps"
                    && (t.Name.EndsWith("Config`1", StringComparison.Ordinal) || t.Name.EndsWith("Config`2", StringComparison.Ordinal)))
                .Where(t => t.Name != "IStepConfig`1");

            foreach (Type config in configs)
            {
                foreach (string method in new[] { "WithPreImage", "WithPostImage" })
                {
                    bool offered = config.GetMethods().Any(m => m.Name == method);
                    MethodInfo[] guard = guards[config].Where(m => m.Name == method).ToArray();
                    bool noImageAtAll = method == "WithPreImage" && (config.Name.StartsWith("IPermissive", StringComparison.Ordinal) || config.Name.StartsWith("ITyped", StringComparison.Ordinal));
                    Assert.True(offered || noImageAtAll ? guard.Length == 0 : guard.Length == 2, $"{config.Name}.{method}: offered={offered}, guards={guard.Length}");
                    Assert.All(guard, g => Assert.True(g.GetCustomAttribute<ObsoleteAttribute>()!.IsError));
                }
            }
        }

        private static IReadOnlyList<Diagnostic> Compile(string chain)
        {
            string source = @"
namespace Probe
{
    using System;
    using Vela.Context;
    using Vela.Plugin;

    public sealed class Account : Microsoft.Xrm.Sdk.Entity
    {
        public Account() : base(""account"") { }
        public string? Name { get; set; }
    }

    public sealed class ProbePlugin : EntityPluginBase<Account>
    {
        public ProbePlugin(string u, string s) : base(u, s) { }
        protected override void RegisterPluginSteps() =>
            RegisterStep()." + chain + @".Handle((Action<ILocalPluginContext>)(_ => { }));
    }
}";
            // Load what the probe needs, then reference every assembly of the test's domain (mscorlib and the facades).
            // netstandard is loaded by name: Vela.Plugins references netstandard2.0 packages (DI.Abstractions), whose
            // types the compiler resolves through that facade.
            _ = new[] { typeof(StepImageGuards), typeof(Microsoft.Xrm.Sdk.Entity), typeof(System.Linq.Expressions.Expression), typeof(System.Runtime.Serialization.DataContractAttribute), typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection) };
            _ = Assembly.Load("netstandard, Version=2.0.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51");
            MetadataReference[] references = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .GroupBy(a => a.GetName().Name).Select(g => g.First())
                .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
                .ToArray();
            CSharpCompilation compilation = CSharpCompilation.Create(
                "Probe741",
                new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)) },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            return compilation.GetDiagnostics();
        }
    }

    [Vela.Constants.CustomMessage("vela_Guard741")]
    public sealed class Guard741Message
    {
    }
}
