namespace Vela.StepApiGen;

/// <summary>
/// Emits src/Vela.Plugins/Plugin/StepImageGuards.cs: for each step config that offers no <c>WithPreImage</c> or no
/// <c>WithPostImage</c>, an extension method of that name marked <c>[Obsolete(..., error: true)]</c> (vela#741). An
/// extension method is only considered when the config has no such member, so the guards never shadow a real image
/// method; a call that the image rules forbid then fails with CS0619 and the reason, instead of a bare CS1061. The
/// guards live in <c>Vela.Plugin</c>, the namespace a plugin imports for its base class, so they are in scope where
/// steps are registered.
/// </summary>
internal static class StepImageGuardsEmitter
{
    public const string RelativePath = "src/Vela.Plugins/Plugin/StepImageGuards.cs";

    public static string Emit()
    {
        var w = new CodeWriter();
        w.Header("Image guards of the step builder.");
        w.Block(Preamble);

        foreach (var message in MessageModel.Messages)
        {
            foreach (var stage in StageExtensions.All)
            {
                StepConfig config = StepConfig.ForMessage(message, stage);
                WriteGuards(w, config, "<TEntity>", " where TEntity : Entity", MissingPre(message), MissingPost(message, stage));
            }
        }

        foreach (var stage in StageExtensions.All)
        {
            WriteGuards(w, StepConfig.ForPermissive(stage), "<TEntity>", " where TEntity : Entity", null, PostOnlyAtPostOperation(stage));
            WriteGuards(w, StepConfig.ForTyped(stage), "<TEntity, TRequest>",
                " where TEntity : Entity where TRequest : OrganizationRequest, new()", null, PostOnlyAtPostOperation(stage));
        }

        w.Line("    }");
        w.Line("}");
        return w.ToString();
    }

    // Why a message offers no pre-image. The reasons state what Vela's step builder offers; only the record lifecycle
    // (no row before a Create) is stated as a platform fact.
    private static string MissingPre(Message message) => message.Images switch
    {
        Images.Post => $"{message.Name} has no pre-image: the record does not exist yet. Read the Target, or capture a post-image at PostOperation.",
        _ => $"On{message.Name}() steps capture no entity image.",
    };

    private static string MissingPost(Message message, Stage stage) => message.Images switch
    {
        Images.Pre => $"{message.Name} has no post-image: the record no longer exists after the operation. Capture a pre-image.",
        Images.None => $"On{message.Name}() steps capture no entity image.",
        _ => PostOnlyAtPostOperation(stage),
    };

    private static string PostOnlyAtPostOperation(Stage stage) =>
        $"A post-image is captured at PostOperation only: at {stage} the operation has not run yet. Register the step at PostOperation, or read the Target.";

    private static void WriteGuards(CodeWriter w, StepConfig config, string typeParameters, string constraints, string? missingPre, string missingPost)
    {
        if (!config.PreImage && missingPre is not null)
        {
            WriteGuard(w, config.Type, "WithPreImage", typeParameters, constraints, missingPre);
        }
        if (!config.PostImage)
        {
            WriteGuard(w, config.Type, "WithPostImage", typeParameters, constraints, missingPost);
        }
    }

    private static void WriteGuard(CodeWriter w, string type, string method, string typeParameters, string constraints, string reason)
    {
        string literal = reason.Replace("\\", "\\\\").Replace("\"", "\\\"");
        foreach (string parameters in new[] { StepConfig.Attributes, $"string alias, {StepConfig.Attributes}" })
        {
            w.Line($"        /// <summary>Not available: {System.Security.SecurityElement.Escape(reason)}</summary>");
            w.Line($"        [Obsolete(\"{literal}\", error: true)]");
            w.Line("        [EditorBrowsable(EditorBrowsableState.Never)]");
            w.Line($"        public static {type} {method}{typeParameters}(this {type} step, {parameters}){constraints} =>");
            w.Line($"            throw new NotSupportedException(\"{literal}\");");
            w.Line();
        }
    }

    private const string Preamble = """
        using System;
        using System.ComponentModel;
        using System.Linq.Expressions;
        using Microsoft.Xrm.Sdk;
        using Vela.Steps;

        namespace Vela.Plugin
        {
            /// <summary>
            /// The image methods a step config does not offer, as compile errors that say why (CS0619). An image the
            /// message and stage do not support has no <c>WithPreImage</c> / <c>WithPostImage</c> on the config; these
            /// extension methods take their place only there, so the compiler reports the reason instead of CS1061.
            /// </summary>
            [EditorBrowsable(EditorBrowsableState.Never)]
            public static class StepImageGuards
            {
        """;
}
