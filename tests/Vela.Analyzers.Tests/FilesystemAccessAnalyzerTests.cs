using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using Verify = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<Vela.Analyzers.FilesystemAccessAnalyzer>;

namespace Vela.Analyzers.Tests;

public sealed class FilesystemAccessAnalyzerTests
{
    private const string Harness = @"
namespace Microsoft.Xrm.Sdk { public interface IPlugin { } }
";

    private static DiagnosticResult Expected(string type) =>
        new DiagnosticResult(Vela.Analyzers.FilesystemAccessAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments(type);

    [Fact]
    public async Task Flags_File_static_call_in_a_plugin()
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp) { var s = {|#0:System.IO.File.ReadAllText|}(""c:\\x.txt""); }
    }
}";
        await Verify.VerifyAnalyzerAsync(code, Expected("File"));
    }

    [Fact]
    public async Task Flags_Directory_static_call_in_a_plugin()
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp) { var d = {|#0:Directory.GetFiles|}(""c:\\""); }
    }
}";
        await Verify.VerifyAnalyzerAsync(code, Expected("Directory"));
    }

    [Fact]
    public async Task Flags_new_FileStream_in_a_plugin()
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp) { var fs = new {|#0:FileStream|}(""c:\\x"", FileMode.Open); }
    }
}";
        await Verify.VerifyAnalyzerAsync(code, Expected("FileStream"));
    }

    [Fact]
    public async Task Does_not_flag_MemoryStream_or_Path_string_helpers_in_a_plugin()
    {
        // In-memory stream and pure-string Path helpers are fine in the sandbox.
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp)
        {
            var ms = new MemoryStream();
            var ext = Path.GetExtension(""a/b.txt"");
            var combined = Path.Combine(""a"", ""b"");
        }
    }
}";
        await Verify.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task Does_not_flag_filesystem_access_outside_a_plugin_type()
    {
        // The rule is scoped to plugin / Custom API types; a plain helper class is not analyzed.
        string code = Harness + @"
namespace Demo
{
    using System.IO;
    public static class Helper
    {
        public static string Read(string p) => File.ReadAllText(p);
    }
}";
        await Verify.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task Flags_a_StreamReader_or_StreamWriter_opened_on_a_path()
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp)
        {
            using (var reader = new {|#0:StreamReader|}(""c:\\in.txt"")) { }
            using (var writer = new {|#1:StreamWriter|}(""c:\\out.txt"", true)) { }
        }
    }
}";
        await Verify.VerifyAnalyzerAsync(code, Expected("StreamReader"),
            new DiagnosticResult(Vela.Analyzers.FilesystemAccessAnalyzer.DiagnosticId, DiagnosticSeverity.Warning).WithLocation(1).WithArguments("StreamWriter"));
    }

    [Fact]
    public async Task Does_not_flag_a_StreamReader_or_StreamWriter_over_a_stream()
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp)
        {
            var buffer = new MemoryStream();
            using (var writer = new StreamWriter(buffer)) { }
            using (var reader = new StreamReader(new MemoryStream(), System.Text.Encoding.UTF8)) { }
        }
    }
}";
        await Verify.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task Flags_a_File_or_Directory_call_through_using_static()
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using Microsoft.Xrm.Sdk;
    using static System.IO.File;
    using static System.IO.Directory;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp)
        {
            var text = {|#0:ReadAllText|}(""c:\\x.txt"");
            var files = {|#1:GetFiles|}(""c:\\"");
            var upper = Execute2(text);
        }

        private static string Execute2(string s) => s;
    }
}";
        await Verify.VerifyAnalyzerAsync(code, Expected("File"),
            new DiagnosticResult(Vela.Analyzers.FilesystemAccessAnalyzer.DiagnosticId, DiagnosticSeverity.Warning).WithLocation(1).WithArguments("Directory"));
    }
    // Target-typed `new(...)` binds the same constructor as `new FileStream(...)`; the diagnostic lands on the whole
    // `new(...)` expression, since that form names no type.
    [Theory]
    [InlineData("FileStream fs = {|#0:new(\"c:\\\\x\", FileMode.Open)|};", "FileStream")]
    [InlineData("StreamReader reader = {|#0:new(\"path.txt\")|};", "StreamReader")]
    [InlineData("StreamWriter writer = {|#0:new(\"out.txt\", true)|};", "StreamWriter")]
    [InlineData("FileInfo file = {|#0:new(\"x\")|};", "FileInfo")]
    [InlineData("DirectoryInfo dir = {|#0:new(\"x\")|};", "DirectoryInfo")]
    [InlineData("using FileStream fs = {|#0:new(\"x\", FileMode.Create)|};", "FileStream")]
    public async Task Flags_a_target_typed_new_of_a_filesystem_type(string statement, string type)
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp) { " + statement + @" }
    }
}";
        await Verify.VerifyAnalyzerAsync(code, Expected(type));
    }

    [Fact]
    public async Task Does_not_flag_a_target_typed_new_of_an_in_memory_type()
    {
        string code = Harness + @"
namespace Demo
{
    using System;
    using System.IO;
    using Microsoft.Xrm.Sdk;
    public class MyPlugin : IPlugin
    {
        public void Execute(IServiceProvider sp)
        {
            MemoryStream buffer = new();
            StreamReader reader = new(buffer);
            StreamWriter writer = new(buffer, System.Text.Encoding.UTF8);
            System.Text.StringBuilder text = new(""x"");
        }
    }
}";
        await Verify.VerifyAnalyzerAsync(code);
    }

    [Fact]
    public async Task Does_not_flag_a_target_typed_new_outside_a_plugin_type()
    {
        string code = Harness + @"
namespace Demo
{
    using System.IO;
    public static class Helper
    {
        public static FileInfo Open(string p) { FileInfo file = new(p); return file; }
    }
}";
        await Verify.VerifyAnalyzerAsync(code);
    }
}
