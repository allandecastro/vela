using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Vela.Cli;

/// <summary>
/// Reads the plugin and Custom API classes a <c>vela add test</c> test is written for, from the source of the projects
/// the test project references and the directories its <c>Compile Include</c> items draw from (else the solution), so
/// the generated test uses the real class, namespace, steps, unique name and request type instead of names guessed
/// from the command line. Text-based (no compilation): it reads the
/// shapes <c>vela add</c> and <c>vela init</c> generate, with comments and literal contents masked.
/// </summary>
internal static class AddTestSources
{
    /// <summary>A class declared in a source file.</summary>
    internal sealed record SourceClass(string Name, string Namespace, string BaseList, string Body, string FileText, string FilePath);

    /// <summary>One <c>RegisterStep()</c> chain: its message, the TRequest of an <c>On&lt;TRequest&gt;()</c> trigger, its FilterOn members, its stage (null when unreadable).</summary>
    internal sealed record PluginStep(string Message, string? RequestType, string[] Filters, string? Stage = null);

    private static readonly Regex ProjectReference = new(@"<ProjectReference\s+Include\s*=\s*""(?<path>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex CompileInclude = new(@"<Compile\b[^>]*?\sInclude\s*=\s*""(?<path>[^""]+)""", RegexOptions.Compiled);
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
    /// The directories whose sources are searched: those of the projects <paramref name="projectFile"/> references and
    /// those its <c>Compile Include</c> items draw sources from (a scaffolded test project compiles the plugin sources
    /// rather than referencing the plugin project), or, when none exists, the solution root (see
    /// <see cref="AddCommand.FindSolutionRoot"/>).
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

        // A wildcard include (..\..\src\Zava.Plugins\**\*.cs) searches the directory before its first wildcard; a
        // single file, its directory. A pattern with no directory (Local.cs, *.cs) is the project directory, and the
        // two properties that name it are expanded; a pattern with any other property is skipped.
        foreach (Match include in CompileInclude.Matches(project))
        {
            foreach (string pattern in include.Groups["path"].Value.Split(';'))
            {
                string relative = pattern.Trim();
                foreach (string property in new[] { "$(MSBuildProjectDirectory)", "$(MSBuildThisFileDirectory)" })
                {
                    if (relative.StartsWith(property, StringComparison.OrdinalIgnoreCase))
                    {
                        relative = relative.Substring(property.Length).TrimStart('\\', '/');
                    }
                }

                if (relative.Length == 0 || relative.Contains("$(", StringComparison.Ordinal))
                {
                    continue;
                }

                relative = relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                int wildcard = relative.IndexOfAny(['*', '?']);
                string dir = wildcard >= 0
                    ? relative.Substring(0, relative.LastIndexOf(Path.DirectorySeparatorChar, wildcard) + 1)
                    : Path.GetDirectoryName(relative) ?? string.Empty;
                string full = Path.GetFullPath(Path.Combine(projectDir, dir)).TrimEnd(Path.DirectorySeparatorChar);
                if (Directory.Exists(full) && !roots.Contains(full, StringComparer.Ordinal))
                {
                    roots.Add(full);
                }
            }
        }

        // A root inside another (the Shared project's Messages folder, under the Shared project) is already searched.
        string sep = Path.DirectorySeparatorChar.ToString();
        roots = roots
            .Where(root => !roots.Any(other => other != root && root.StartsWith(other.TrimEnd(Path.DirectorySeparatorChar) + sep, StringComparison.Ordinal)))
            .ToList();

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
    private static readonly Regex LightToken = new(@"\.\s*(?:RequestParameter|ResponseParameter)\b", RegexOptions.Compiled);
    private static readonly Regex TypedSection = new(@"\.\s*(?<kind>Request|Response)\s*\(", RegexOptions.Compiled);
    private static readonly Regex TypedAdd = new(@"\.\s*Add\s*\(\s*(?:\(\s*(?<p>[A-Za-z_]\w*)\s*\)|(?<p>[A-Za-z_]\w*))\s*=>\s*\k<p>\s*\.\s*@?(?<prop>[A-Za-z_]\w*)\s*(?=[,)])", RegexOptions.Compiled);
    private static readonly Regex AddToken = new(@"\.\s*Add\s*\(", RegexOptions.Compiled);
    private static readonly Regex NamedArgument = new(@"^\s*(?<name>[A-Za-z_]\w*)\s*:(?!:)", RegexOptions.Compiled);
    private static readonly Regex BoolLiteral = new(@"^\s*(?<value>true|false)\s*$", RegexOptions.Compiled);

    /// <summary>
    /// The request and response parameters a Custom API class registers, in order, for the test that pins them
    /// (vela#778): the <c>RequestParameter&lt;T&gt;("Name", ...)</c> / <c>ResponseParameter&lt;T&gt;(...)</c> of a lightweight
    /// API, or the <c>.Request(r =&gt; r.Add(x =&gt; x.Prop, ...))</c> / <c>.Response(...)</c> of a typed one, each property typed
    /// from its request/response class. Null, so no test is written rather than a wrong one, when nothing is declared or
    /// any declaration cannot be read exactly: a name or optional flag that is not a literal, a type it cannot tell, a
    /// call shape it does not know, or a typed side without its .Request/.Response call (the framework then infers the
    /// parameters from the properties and their attributes).
    /// </summary>
    internal static (List<DeclaredParameter> Inputs, List<DeclaredParameter> Outputs)? CustomApiParameters(SourceClass api, IReadOnlyList<SourceClass> classes, string? requestType, string? responseType)
    {
        string masked = StepInjector.MaskCommentsAndLiterals(api.Body);
        List<DeclaredParameter> inputs = [];
        List<DeclaredParameter> outputs = [];

        MatchCollection lightCalls = LightParameter.Matches(masked);
        if (lightCalls.Count != LightToken.Matches(masked).Count)
        {
            return null; // a non-generic overload, a computed name, a type the pattern does not cover
        }

        foreach (Match call in lightCalls)
        {
            bool output = call.Groups["kind"].Value == "ResponseParameter";
            int nameStart = call.Index + call.Length;
            int nameEnd = api.Body.IndexOf('"', nameStart);
            int open = masked.LastIndexOf('(', nameStart);
            int close = ClosingParenthesis(masked, open);
            if (nameEnd < 0 || close < 0 || TopLevelArguments(masked.Substring(open + 1, close - open - 1)) is not { } args
                || ReadOptional(args, output) is not { } optional
                || Declared(api.Body.Substring(nameStart, nameEnd - nameStart), call.Groups["type"].Value, optional) is not { } parameter)
            {
                return null;
            }

            (output ? outputs : inputs).Add(parameter);
        }

        bool requestSeen = false;
        bool responseSeen = false;
        foreach (Match section in TypedSection.Matches(masked))
        {
            bool output = section.Groups["kind"].Value == "Response";
            int close = ClosingParenthesis(masked, section.Index + section.Length - 1);
            SourceClass? model = classes.FirstOrDefault(c => c.Name == SimpleName(output ? responseType : requestType));
            if (close < 0 || model is null)
            {
                return null;
            }

            requestSeen |= !output;
            responseSeen |= output;
            string body = masked.Substring(section.Index + section.Length, close - section.Index - section.Length);
            MatchCollection adds = TypedAdd.Matches(body);
            if (adds.Count != AddToken.Matches(body).Count)
            {
                return null; // an Add the pattern does not read (a block lambda, a member chain...)
            }

            string modelBody = StepInjector.MaskCommentsAndLiterals(model.Body);
            foreach (Match add in adds)
            {
                int open = body.IndexOf('(', add.Index);
                int addClose = ClosingParenthesis(body, open);
                string prop = add.Groups["prop"].Value;
                Match property = Regex.Match(modelBody, $@"\bpublic\s+(?<type>[\w\.\[\]\?<>]+)\s+@?{Regex.Escape(prop)}\s*(?:\{{|=>)");
                if (addClose < 0 || !property.Success
                    || TopLevelArguments(body.Substring(open + 1, addClose - open - 1)) is not { } args
                    || ReadOptional(args, output) is not { } optional
                    || Declared(prop, property.Groups["type"].Value, optional) is not { } parameter)
                {
                    return null;
                }

                (output ? outputs : inputs).Add(parameter);
            }
        }

        // A typed API whose request or response has no .Request/.Response call: inferred by the framework, not read here.
        if ((requestType is not null && !requestSeen) || (responseType is not null && !responseSeen))
        {
            return null;
        }

        return inputs.Count + outputs.Count == 0 ? null : (inputs, outputs);
    }

    // Whether an input is optional, from the arguments of RequestParameter<T>(name, optional, description, table) or
    // Add(property, optional, description, table): the literal second positional argument or the literal optional:
    // named argument, else required. Null when the flag is not a literal. A response property is never optional.
    private static bool? ReadOptional(List<string> args, bool output)
    {
        if (output)
        {
            return false;
        }

        bool optional = false;
        for (int i = 1; i < args.Count; i++)
        {
            Match named = NamedArgument.Match(args[i]);
            if (named.Success)
            {
                if (named.Groups["name"].Value == "optional")
                {
                    Match value = BoolLiteral.Match(args[i].Substring(named.Length));
                    if (!value.Success)
                    {
                        return null;
                    }

                    optional = value.Groups["value"].Value == "true";
                }
            }
            else if (i == 1)
            {
                Match value = BoolLiteral.Match(args[i]);
                if (!value.Success)
                {
                    return null;
                }

                optional = value.Groups["value"].Value == "true";
            }
        }

        return optional;
    }

    // The arguments of a call, split on the commas at depth 0 (masked source, so literals hold no comma), or null when
    // the brackets do not balance.
    private static List<string>? TopLevelArguments(string arguments)
    {
        List<string> args = [];
        int depth = 0;
        int start = 0;
        for (int i = 0; i < arguments.Length; i++)
        {
            char c = arguments[i];
            if (c is '(' or '[' or '{' or '<')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}' or '>' && !(c == '>' && i > 0 && arguments[i - 1] == '='))
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                args.Add(arguments.Substring(start, i - start));
                start = i + 1;
            }
        }

        args.Add(arguments.Substring(start));
        return depth == 0 ? args : null;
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
