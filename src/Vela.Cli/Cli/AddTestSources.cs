using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Vela.Cli;

/// <summary>
/// Reads the plugin and Custom API classes a <c>vela add test</c> test is written for, from the source of the projects
/// the test project references (else the solution), so the generated test uses the real class, namespace, steps, unique
/// name and request type instead of names guessed from the command line. Text-based (no compilation): it reads the
/// shapes <c>vela add</c> and <c>vela init</c> generate, with comments and literal contents masked.
/// </summary>
internal static class AddTestSources
{
    /// <summary>A class declared in a source file.</summary>
    internal sealed record SourceClass(string Name, string Namespace, string BaseList, string Body, string FileText, string FilePath);

    /// <summary>One <c>RegisterStep()</c> chain: its message, the TRequest of an <c>On&lt;TRequest&gt;()</c> trigger, its FilterOn members, its stage (null when unreadable).</summary>
    internal sealed record PluginStep(string Message, string? RequestType, string[] Filters, string? Stage = null);

    private static readonly Regex ProjectReference = new(@"<ProjectReference\s+Include\s*=\s*""(?<path>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex NamespaceDecl = new(@"^\s*namespace\s+(?<ns>[\w\.]+)", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ClassDecl = new(@"\bclass\s+(?<name>[A-Za-z_]\w*)(?<tail>[^{;]*)", RegexOptions.Compiled);
    private static readonly Regex StepChain = new(
        @"RegisterStep\s*\(\s*\)\s*\.\s*On(?:(?<typed>[A-Za-z]\w*)|\s*<\s*(?<request>[\w\.]+)\s*>)\s*\(\s*\)(?<rest>[^;]*);",
        RegexOptions.Compiled);
    private static readonly Regex StageCall = new(@"\.\s*(?<stage>PreValidation|PreOperation|PostOperation)\s*\(\s*\)", RegexOptions.Compiled);
    private static readonly Regex EntityBase = new(@"EntityPluginBase\s*<\s*(?<entity>[\w\.]+)\s*>", RegexOptions.Compiled);
    // The base type, whether the class declares a primary constructor (": CustomApiBase(u, s)") or a conventional one.
    private static readonly Regex CustomApiBase = new(@":\s*(?:[\w\.]+\.)?CustomApiBase\b\s*(?:<\s*(?<request>[\w\.]+)\s*,\s*(?<response>[\w\.]+)\s*>)?", RegexOptions.Compiled);
    private static readonly Regex RegisterCustomApiCall = new(@"\bRegisterCustomApi\s*\(\s*(?:(?<literal>"")|(?<name>[A-Za-z_][\w\.]*))", RegexOptions.Compiled);

    /// <summary>
    /// The directories whose sources are searched: those of the projects <paramref name="projectFile"/> references, or,
    /// when it references none that exist, the solution root (see <see cref="AddCommand.FindSolutionRoot"/>).
    /// </summary>
    internal static string[] SearchRoots(string projectFile, string projectDir)
    {
        List<string> roots = new List<string>();
        string project;
        try
        {
            project = File.ReadAllText(projectFile);
        }
        catch (IOException)
        {
            project = string.Empty;
        }

        foreach (Match reference in ProjectReference.Matches(project))
        {
            string relative = reference.Groups["path"].Value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            string? dir = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(projectDir, relative)));
            if (dir is not null && Directory.Exists(dir) && !roots.Contains(dir, StringComparer.Ordinal))
            {
                roots.Add(dir);
            }
        }

        return roots.Count > 0 ? roots.ToArray() : [AddCommand.FindSolutionRoot(projectDir)];
    }

    /// <summary>Every class declared in the C# files under <paramref name="roots"/>, skipping build output.</summary>
    internal static List<SourceClass> FindClasses(IEnumerable<string> roots)
    {
        List<SourceClass> classes = new List<SourceClass>();
        string obj = $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}";
        string bin = $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";
        foreach (string root in roots)
        {
            foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains(obj, StringComparison.Ordinal) || file.Contains(bin, StringComparison.Ordinal))
                {
                    continue;
                }

                string text;
                try
                {
                    text = File.ReadAllText(file);
                }
                catch (IOException)
                {
                    continue;
                }

                string masked = StepInjector.MaskCommentsAndLiterals(text);
                Match ns = NamespaceDecl.Match(masked);
                MatchCollection declarations = ClassDecl.Matches(masked);
                for (int i = 0; i < declarations.Count; i++)
                {
                    Match declaration = declarations[i];
                    int end = i + 1 < declarations.Count ? declarations[i + 1].Index : text.Length;
                    classes.Add(new SourceClass(
                        declaration.Groups["name"].Value,
                        ns.Success ? ns.Groups["ns"].Value : string.Empty,
                        declaration.Groups["tail"].Value,
                        text.Substring(declaration.Index, end - declaration.Index),
                        text,
                        file));
                }
            }
        }

        return classes;
    }

    /// <summary>The entity type of an <c>EntityPluginBase&lt;TEntity&gt;</c> class, or null.</summary>
    internal static string? PluginEntity(SourceClass type)
    {
        Match match = EntityBase.Match(type.BaseList);
        return match.Success ? match.Groups["entity"].Value : null;
    }

    /// <summary>The steps a plugin class registers, in source order.</summary>
    internal static List<PluginStep> ReadSteps(SourceClass type)
    {
        List<PluginStep> steps = new List<PluginStep>();
        foreach (Match chain in StepChain.Matches(StepInjector.MaskCommentsAndLiterals(type.Body)))
        {
            string? request = chain.Groups["request"].Success ? chain.Groups["request"].Value : null;
            string message = request is null ? chain.Groups["typed"].Value : MessageOfRequest(request);
            Match stage = StageCall.Match(chain.Groups["rest"].Value);
            steps.Add(new PluginStep(message, request, StepInjector.FilterColumns(chain.Groups["rest"].Value).ToArray(), stage.Success ? stage.Groups["stage"].Value : null));
        }

        return steps;
    }

    // "Microsoft.Crm.Sdk.Messages.SetStateRequest" -> "SetState".
    private static string MessageOfRequest(string request)
    {
        string simple = request.Substring(request.LastIndexOf('.') + 1);
        return simple.EndsWith("Request", StringComparison.Ordinal) && simple.Length > "Request".Length
            ? simple.Substring(0, simple.Length - "Request".Length)
            : simple;
    }

    /// <summary>True when the class derives from <c>CustomApiBase</c> or <c>CustomApiBase&lt;TRequest, TResponse&gt;</c>; the request type of the typed form.</summary>
    internal static bool IsCustomApi(SourceClass type, out string? requestType) => IsCustomApi(type, out requestType, out _);

    /// <summary>As <see cref="IsCustomApi(SourceClass, out string?)"/>, with the response type of the typed form.</summary>
    internal static bool IsCustomApi(SourceClass type, out string? requestType, out string? responseType)
    {
        Match match = CustomApiBase.Match(type.BaseList);
        requestType = match.Success && match.Groups["request"].Success ? match.Groups["request"].Value : null;
        responseType = match.Success && match.Groups["response"].Success ? match.Groups["response"].Value : null;
        return match.Success;
    }

    /// <summary>
    /// The unique name a Custom API class registers: the string literal passed to <c>RegisterCustomApi(...)</c>, or the
    /// <c>const string</c> it names (in the same file). Null when it is computed some other way.
    /// </summary>
    internal static string? CustomApiUniqueName(SourceClass type)
    {
        Match call = RegisterCustomApiCall.Match(StepInjector.MaskCommentsAndLiterals(type.Body));
        if (!call.Success)
        {
            return null;
        }

        if (call.Groups["literal"].Success)
        {
            int start = call.Groups["literal"].Index + 1;
            int end = type.Body.IndexOf('"', start);
            return end > start ? type.Body.Substring(start, end - start) : null;
        }

        string constant = call.Groups["name"].Value;
        constant = constant.Substring(constant.LastIndexOf('.') + 1);
        Match value = Regex.Match(type.FileText, $@"\bconst\s+string\s+{Regex.Escape(constant)}\s*=\s*""(?<value>[^""]*)""");
        return value.Success ? value.Groups["value"].Value : null;
    }
    /// <summary>A parameter a Custom API class declares, as its definition test pins it.</summary>
    /// <param name="Name">The parameter name.</param>
    /// <param name="TypeName">The registered CLR type name (<c>System.Guid</c>...), as <c>CustomApiParameterDefinition.ParameterTypeName</c>.</param>
    /// <param name="IsCollection">A <c>string[]</c> (StringArray).</param>
    /// <param name="Optional">An optional input.</param>
    internal sealed record DeclaredParameter(string Name, string TypeName, bool IsCollection, bool Optional)
    {
        /// <summary>The pinned form, <c>Name[?]: Type[[]]</c>, which the test compares with the definition.</summary>
        public string Pin => $"{Name}{(Optional ? "?" : string.Empty)}: {TypeName}{(IsCollection ? "[]" : string.Empty)}";
    }

    private static readonly Regex LightParameter = new(@"\.\s*(?<kind>RequestParameter|ResponseParameter)\s*<\s*(?<type>[\w\.\[\]\?]+)\s*>\s*\(\s*""", RegexOptions.Compiled);
    private static readonly Regex TypedSection = new(@"\.\s*(?<kind>Request|Response)\s*\(", RegexOptions.Compiled);
    private static readonly Regex TypedAdd = new(@"\.\s*Add\s*\(\s*(?<p>[A-Za-z_]\w*)\s*=>\s*\k<p>\s*\.\s*(?<prop>[A-Za-z_]\w*)", RegexOptions.Compiled);
    private static readonly Regex OptionalTrue = new(@"^\s*,\s*(?:optional\s*:\s*)?true\b", RegexOptions.Compiled);
    private static readonly Regex NamedOptionalTrue = new(@"\boptional\s*:\s*true\b", RegexOptions.Compiled);

    /// <summary>
    /// The request and response parameters a Custom API class registers, in order, for the test that pins them
    /// (vela#778): the <c>RequestParameter&lt;T&gt;("Name", ...)</c> / <c>ResponseParameter&lt;T&gt;(...)</c> of a lightweight
    /// API, or the <c>.Request(r =&gt; r.Add(x =&gt; x.Prop, ...))</c> / <c>.Response(...)</c> of a typed one, each property typed
    /// from its request/response class. Null when none is read, or when a parameter's type cannot be read.
    /// </summary>
    internal static (List<DeclaredParameter> Inputs, List<DeclaredParameter> Outputs)? CustomApiParameters(SourceClass api, IReadOnlyList<SourceClass> classes, string? requestType, string? responseType)
    {
        string masked = StepInjector.MaskCommentsAndLiterals(api.Body);
        List<DeclaredParameter> inputs = [];
        List<DeclaredParameter> outputs = [];
        foreach (Match call in LightParameter.Matches(masked))
        {
            bool output = call.Groups["kind"].Value == "ResponseParameter";
            int nameStart = call.Index + call.Length;
            int nameEnd = api.Body.IndexOf('"', nameStart);
            int close = ClosingParenthesis(masked, masked.LastIndexOf('(', nameStart));
            if (nameEnd < 0 || close < 0)
            {
                return null;
            }

            string args = masked.Substring(nameEnd + 1, close - nameEnd - 1);
            bool optional = !output && (OptionalTrue.IsMatch(args) || NamedOptionalTrue.IsMatch(args));
            if (Declared(api.Body.Substring(nameStart, nameEnd - nameStart), call.Groups["type"].Value, optional) is not { } parameter)
            {
                return null;
            }

            (output ? outputs : inputs).Add(parameter);
        }

        foreach (Match section in TypedSection.Matches(masked))
        {
            bool output = section.Groups["kind"].Value == "Response";
            int close = ClosingParenthesis(masked, section.Index + section.Length - 1);
            SourceClass? model = classes.FirstOrDefault(c => c.Name == SimpleName(output ? responseType : requestType));
            if (close < 0 || model is null)
            {
                return null;
            }

            string body = masked.Substring(section.Index + section.Length, close - section.Index - section.Length);
            foreach (Match add in TypedAdd.Matches(body))
            {
                int addClose = ClosingParenthesis(body, body.IndexOf('(', add.Index));
                string args = addClose < 0 ? string.Empty : body.Substring(add.Index + add.Length, addClose - add.Index - add.Length);
                string prop = add.Groups["prop"].Value;
                Match property = Regex.Match(StepInjector.MaskCommentsAndLiterals(model.Body), $@"\bpublic\s+(?<type>[\w\.\[\]\?<>]+)\s+{Regex.Escape(prop)}\s*(?:\{{|=>)");
                bool optional = !output && (OptionalTrue.IsMatch(args) || NamedOptionalTrue.IsMatch(args));
                if (!property.Success || Declared(prop, property.Groups["type"].Value, optional) is not { } parameter)
                {
                    return null;
                }

                (output ? outputs : inputs).Add(parameter);
            }
        }

        return inputs.Count + outputs.Count == 0 ? null : (inputs, outputs);
    }

    private static string? SimpleName(string? type) => type?.Substring(type.LastIndexOf('.') + 1);

    // The registered type of a C# parameter type, as the framework describes it: a nullable unwrapped, string[] a
    // collection of System.String, an early-bound entity travels as Entity. Null for a type it cannot tell.
    private static DeclaredParameter? Declared(string name, string type, bool optional)
    {
        string bare = type.TrimEnd('?');
        if (bare.StartsWith("System.Nullable<", StringComparison.Ordinal) || bare.StartsWith("Nullable<", StringComparison.Ordinal))
        {
            bare = bare.Substring(bare.IndexOf('<') + 1).TrimEnd('>');
        }

        string simple = bare.Substring(bare.LastIndexOf('.') + 1);
        if (simple is "string[]" or "String[]")
        {
            return new DeclaredParameter(name, "System.String", true, optional);
        }

        string? full = simple switch
        {
            "bool" or "Boolean" => "System.Boolean",
            "int" or "Int32" => "System.Int32",
            "decimal" or "Decimal" => "System.Decimal",
            "double" or "Double" => "System.Double",
            "DateTime" => "System.DateTime",
            "Guid" => "System.Guid",
            "string" or "String" => "System.String",
            "Money" or "OptionSetValue" or "EntityReference" or "EntityCollection" or "Entity" => "Microsoft.Xrm.Sdk." + simple,
            _ => null,
        };
        return full is null || simple.Contains('[') || simple.Contains('<') ? null : new DeclaredParameter(name, full, false, optional);
    }

    // The index of the parenthesis closing the one at openIndex, in masked source (literals and comments blanked).
    private static int ClosingParenthesis(string masked, int openIndex)
    {
        if (openIndex < 0 || openIndex >= masked.Length || masked[openIndex] != '(')
        {
            return -1;
        }

        int depth = 0;
        for (int i = openIndex; i < masked.Length; i++)
        {
            if (masked[i] == '(')
            {
                depth++;
            }
            else if (masked[i] == ')' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }
}
