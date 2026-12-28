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
                || (char.IsUpper(c) && char.IsUpper(current[^1]) && i + 1 < stem.Length && char.IsLower(stem[i + 1]))
                || (char.IsDigit(c) && char.IsLetter(current[^1])));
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

    private static bool IsAcronym(string word) => word.Length > 1 && word.All(c => char.IsUpper(c) || char.IsDigit(c));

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
    /// case-insensitive) or a name a typed request/response already has (<c>Parameters</c>, <c>Results</c>...).
    /// </summary>
    internal static bool TryParseAll(IEnumerable<string> inputs, IEnumerable<string> outputs, out List<CustomApiScaffoldParameter> requestParameters, out List<CustomApiScaffoldParameter> responseParameters, out string error)
    {
        requestParameters = [];
        responseParameters = [];
        foreach ((IEnumerable<string> specs, bool output, List<CustomApiScaffoldParameter> target) in new[] { (inputs, false, requestParameters), (outputs, true, responseParameters) })
        {
            foreach (string spec in specs)
            {
                CustomApiScaffoldParameter? parameter = Parse(spec, output, out error);
                if (parameter is null)
                {
                    return false;
                }

                if (target.Any(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    error = $"{(output ? "--out" : "--in")} '{parameter.Name}' is declared twice.";
                    return false;
                }

                if (ReservedMembers.Contains(parameter.Name))
                {
                    error = $"{(output ? "--out" : "--in")} '{parameter.Name}' is a member of the generated request/response class. Use another name.";
                    return false;
                }

                target.Add(parameter);
            }
        }

        error = string.Empty;
        return true;
    }

    // Members of OrganizationRequest / OrganizationResponse (and the typed request/response bases) that a property of
    // the same name would hide.
    private static readonly HashSet<string> ReservedMembers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Parameters", "Results", "RequestName", "ResponseName", "RequestId", "ExtensionData", "Item",
    };

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_') && name.All(c => c < 128);

    /// <summary>True when a parameter type needs <c>using System;</c> / <c>using Microsoft.Xrm.Sdk;</c>.</summary>
    internal static bool NeedsSystem(IEnumerable<CustomApiScaffoldParameter> parameters) => parameters.Any(p => p.Type is "Guid" or "DateTime");

    /// <inheritdoc cref="NeedsSystem"/>
    internal static bool NeedsSdk(IEnumerable<CustomApiScaffoldParameter> parameters) => parameters.Any(p => p.Type is "Money" or "OptionSetValue" or "EntityReference" or "Entity" or "EntityCollection");

    /// <summary>A C# literal for a string (quotes and backslashes escaped).</summary>
    internal static string Literal(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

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
