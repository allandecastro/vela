using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Vela.Cli;

/// <summary>A parameter <c>vela add customapi</c> declares from <c>--in</c> / <c>--out</c>.</summary>
/// <param name="Name">The parameter name: the property of the typed request/response and the Dataverse unique name.</param>
/// <param name="Type">The C# type written in the source (<c>Guid</c>, <c>string[]</c>, <c>EntityReference</c>...).</param>
/// <param name="Optional">An optional input (<c>Name:type?</c>); a response property has no optionality.</param>
/// <param name="Description">The description, or null for the TODO placeholder.</param>
internal sealed record CustomApiScaffoldParameter(string Name, string Type, bool Optional, string? Description)
{
    /// <summary>True when the C# type is a value type (its optional form is <c>T?</c>).</summary>
    public bool IsValueType => CustomApiScaffold.ValueTypes.Contains(Type);

    /// <summary>The C# type of the property or input read: <c>T?</c> for an optional value-type input.</summary>
    public string PropertyType => Optional && IsValueType ? Type + "?" : Type;

    /// <summary>The description literal content: the given text, else a TODO.</summary>
    public string DescriptionText(bool output) =>
        Description ?? (output ? "TODO: describe this value." : Optional ? "TODO: describe this input and when to send it." : "TODO: describe this input.");
}

/// <summary>
/// The naming and parameter rules of <c>vela add customapi</c> (vela#778): the class, unique name and display name
/// derived from one name, and the <c>--in</c> / <c>--out</c> parameter syntax.
/// </summary>
internal static class CustomApiScaffold
{
    private const string Suffix = "CustomApi";

    // The --in / --out type names, case-insensitive, to the C# type written in the source. Each is a type the
    // framework maps to a Dataverse Custom API type (CustomApiParameterTypes).
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bool"] = "bool",
        ["boolean"] = "bool",
        ["int"] = "int",
        ["integer"] = "int",
        ["decimal"] = "decimal",
        ["double"] = "double",
        ["float"] = "double",
        ["datetime"] = "DateTime",
        ["guid"] = "Guid",
        ["string"] = "string",
        ["string[]"] = "string[]",
        ["stringarray"] = "string[]",
        ["money"] = "Money",
        ["optionsetvalue"] = "OptionSetValue",
        ["picklist"] = "OptionSetValue",
        ["choice"] = "OptionSetValue",
        ["entityreference"] = "EntityReference",
        ["entity"] = "Entity",
        ["entitycollection"] = "EntityCollection",
    };

    internal static readonly HashSet<string> ValueTypes = new(StringComparer.Ordinal) { "bool", "int", "decimal", "double", "DateTime", "Guid" };

    /// <summary>The type names <c>--in</c> / <c>--out</c> accept, for the help and errors.</summary>
    internal const string SupportedTypes = "bool, int, decimal, double, datetime, guid, string, string[], money, optionsetvalue, entityreference, entity, entitycollection";

    /// <summary>
    /// The name without a trailing <c>CustomApi</c>: the stem of the unique name (<c>prefix_Stem</c>), the class
    /// (<c>StemCustomApi</c>) and the request/response types (<c>StemRequest</c>). So the class and the Dataverse
    /// message match one to one, as in the <c>vela init</c> samples.
    /// </summary>
    internal static string Stem(string name) =>
        name.Length > Suffix.Length && name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            ? name.Substring(0, name.Length - Suffix.Length)
            : name;

    /// <summary>The class name: the stem plus <c>CustomApi</c>.</summary>
    internal static string ClassName(string name) => Stem(name) + Suffix;

    /// <summary>
    /// A readable display name from a PascalCase stem: words split, the first capitalized, the rest lower case, and an
    /// acronym kept whole (<c>GetMyThings</c> gives "Get my things", <c>ExportCRMData</c> "Export CRM data").
    /// </summary>
    internal static string DisplayName(string stem)
    {
        List<string> words = [];
        StringBuilder current = new();
        for (int i = 0; i < stem.Length; i++)
        {
            char c = stem[i];
            if (c == '_' || c == ' ')
            {
                Flush();
                continue;
            }

            bool boundary = current.Length > 0 && (
                (char.IsUpper(c) && (char.IsLower(current[^1]) || char.IsDigit(current[^1])))
                || (char.IsUpper(c) && char.IsUpper(current[^1]) && i + 1 < stem.Length && char.IsLower(stem[i + 1])));
            if (boundary)
            {
                Flush();
            }

            current.Append(c);
        }

        Flush();
        return string.Join(" ", words.Select((w, i) => i == 0 ? char.ToUpperInvariant(w[0]) + w.Substring(1) : IsAcronym(w) ? w : w.ToLowerInvariant()));

        void Flush()
        {
            if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
    }

    // A word kept as written: an acronym (CRM) or a word with a digit (V2, Sync2).
    private static bool IsAcronym(string word) => word.Length > 1 && (word.All(c => char.IsUpper(c) || char.IsDigit(c)) || word.Any(char.IsDigit));

    /// <summary>
    /// Parses one <c>--in</c> / <c>--out</c> value, <c>Name:type[?][=description]</c>: an input is required unless its
    /// type ends with <c>?</c>; a response property cannot be optional.
    /// </summary>
    internal static CustomApiScaffoldParameter? Parse(string spec, bool output, out string error)
    {
        error = string.Empty;
        string option = output ? "--out" : "--in";
        string? description = null;
        string head = spec;
        int equals = spec.IndexOf('=');
        if (equals >= 0)
        {
            head = spec.Substring(0, equals);
            description = spec.Substring(equals + 1).Trim();
            if (description.Length == 0)
            {
                description = null;
            }
        }

        int colon = head.IndexOf(':');
        if (colon <= 0 || colon == head.Length - 1)
        {
            error = $"Invalid {option} '{spec}'. Expected Name:type{(output ? string.Empty : "[?]")}[=description], e.g. {(output ? "Level:string" : "ItemId:guid or Note:string?")}.";
            return null;
        }

        string name = head.Substring(0, colon).Trim();
        string type = head.Substring(colon + 1).Trim();
        bool optional = type.EndsWith('?');
        if (optional)
        {
            type = type.Substring(0, type.Length - 1).TrimEnd();
        }

        if (!IsIdentifier(name))
        {
            error = $"Invalid {option} name '{name}'. A parameter name is a C# identifier (letters, digits, underscore; not starting with a digit), e.g. ItemId.";
            return null;
        }

        if (!Types.TryGetValue(type, out string? csharp))
        {
            error = $"Unsupported {option} type '{type}' for '{name}'. Use one of: {SupportedTypes}.";
            return null;
        }

        if (optional && output)
        {
            error = $"--out '{name}' is marked optional ('?'): a response property has no optionality.";
            return null;
        }

        return new CustomApiScaffoldParameter(name, csharp, optional, description);
    }

    /// <summary>
    /// Parses every <c>--in</c> and <c>--out</c>, refusing a name used twice on one side (the framework refuses it too,
    /// case-insensitive), a description longer than Dataverse stores, and, for a bound (typed) Custom API, a name its
    /// request/response class cannot take: a member of the base class (<c>Parameters</c>, <c>Equals</c>...), the class's
    /// own name (CS0542), or the <c>Target</c> input Dataverse creates for a bound API.
    /// </summary>
    internal static bool TryParseAll(IEnumerable<string> inputs, IEnumerable<string> outputs, string stem, bool bound, out List<CustomApiScaffoldParameter> requestParameters, out List<CustomApiScaffoldParameter> responseParameters, out string error)
    {
        requestParameters = [];
        responseParameters = [];
        foreach ((IEnumerable<string> specs, bool output, List<CustomApiScaffoldParameter> target) in new[] { (inputs, false, requestParameters), (outputs, true, responseParameters) })
        {
            string option = output ? "--out" : "--in";
            foreach (string spec in specs)
            {
                CustomApiScaffoldParameter? parameter = Parse(spec, output, out error);
                if (parameter is null)
                {
                    return false;
                }

                if (target.Any(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    error = $"{option} '{parameter.Name}' is declared twice.";
                    return false;
                }

                int max = output ? DataverseRegistration.CustomApiResponsePropertyDescriptionMaxLength : DataverseRegistration.CustomApiRequestParameterDescriptionMaxLength;
                if (parameter.Description is { } description && description.Length > max)
                {
                    error = $"The description of {option} '{parameter.Name}' has {description.Length} characters; Dataverse stores at most {max}.";
                    return false;
                }

                if (bound)
                {
                    string modelClass = stem + (output ? "Response" : "Request");
                    if (ReservedMembers.Contains(parameter.Name) || string.Equals(parameter.Name, modelClass, StringComparison.Ordinal))
                    {
                        error = $"{option} '{parameter.Name}' cannot be a property of the generated {modelClass} class (a member of its base class, or the class's own name). Use another name.";
                        return false;
                    }

                    // Learn, Custom APIs, "Select a binding type": for a bound API Dataverse creates the Target request
                    // parameter itself.
                    if (!output && string.Equals(parameter.Name, "Target", StringComparison.OrdinalIgnoreCase))
                    {
                        error = "--in 'Target' is the record a bound Custom API runs on: Dataverse creates that request parameter itself. Read it from the request's Target.";
                        return false;
                    }
                }

                target.Add(parameter);
            }
        }

        error = string.Empty;
        return true;
    }

    /// <summary>The display name and description of the Custom API, refused when longer than Dataverse stores.</summary>
    internal static bool TryCheckLabels(string displayName, string? description, out string error)
    {
        error = displayName.Length > DataverseRegistration.CustomApiDisplayNameMaxLength
            ? $"--display-name has {displayName.Length} characters; Dataverse stores at most {DataverseRegistration.CustomApiDisplayNameMaxLength}."
            : description is not null && description.Length > DataverseRegistration.CustomApiDescriptionMaxLength
                ? $"--description has {description.Length} characters; Dataverse stores at most {DataverseRegistration.CustomApiDescriptionMaxLength}."
                : string.Empty;
        return error.Length == 0;
    }

    // Members of OrganizationRequest / OrganizationResponse (and object) that a typed property of the same name would
    // hide (CS0108) or that the framework reserves.
    private static readonly HashSet<string> ReservedMembers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Parameters", "Results", "RequestName", "ResponseName", "RequestId", "ExtensionData", "Item",
        "Equals", "GetHashCode", "GetType", "ToString",
    };

    /// <summary>A name usable as a C# identifier: a keyword gets the <c>@</c> prefix (<c>@class</c>).</summary>
    internal static string Identifier(string name) => CSharpKeywords.Contains(name) ? "@" + name : name;

    internal static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
        "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
        "using", "virtual", "void", "volatile", "while",
    };

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_') && name.All(c => c < 128);

    /// <summary>True when a parameter type needs <c>using System;</c> / <c>using Microsoft.Xrm.Sdk;</c>.</summary>
    internal static bool NeedsSystem(IEnumerable<CustomApiScaffoldParameter> parameters) => parameters.Any(p => p.Type is "Guid" or "DateTime");

    /// <inheritdoc cref="NeedsSystem"/>
    internal static bool NeedsSdk(IEnumerable<CustomApiScaffoldParameter> parameters) => parameters.Any(p => p.Type is "Money" or "OptionSetValue" or "EntityReference" or "Entity" or "EntityCollection");

    /// <summary>A C# string literal: quotes, backslashes and control characters (a newline...) escaped.</summary>
    internal static string Literal(string value)
    {
        StringBuilder literal = new("\"");
        foreach (char c in value)
        {
            literal.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }

        return literal.Append('"').ToString();
    }

    /// <summary>Text for a one-line XML doc comment: XML-escaped, every line break and control character a space.</summary>
    internal static string DocText(string value) =>
        System.Security.SecurityElement.Escape(new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray())) ?? string.Empty;

    /// <summary>
    /// The value a generated handler writes for a response property until the logic is written, or null when the type
    /// has no obvious empty value (the handler then carries a TODO line instead).
    /// </summary>
    internal static string? PlaceholderValue(string type) => type switch
    {
        "string" => "string.Empty",
        "bool" => "false",
        "int" => "0",
        "decimal" => "0m",
        "double" => "0d",
        "Guid" => "Guid.Empty",
        _ => null,
    };
}
