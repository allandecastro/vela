using System;
using System.Collections.Generic;
using System.Linq;

namespace Vela.Cli;

/// <summary>
/// A plugin step reduced to the coordinates that decide its pipeline execution order: message, primary
/// entity, stage, mode and rank. <see cref="Label"/> is the human-readable step name used in warnings.
/// <see cref="Ours"/>: a step of the deployment. <see cref="EveryTable"/>: a step registered with no table filter,
/// placed on a table's coordinate because it runs there too (vela#720). <see cref="Managed"/>: a live step of a managed
/// solution, which the deployment cannot reorder (vela#804).
/// </summary>
internal readonly record struct RankStep(string Message, string EntityLogicalName, int Stage, int Mode, int Rank, string Label, bool Ours = false, bool EveryTable = false, bool Managed = false);

/// <summary>
/// Pure detection of execution-order (rank) collisions. Dataverse runs the steps registered on the same
/// message + primary entity + stage + mode in ascending <c>rank</c>; two steps that share a rank there
/// execute in an order Dataverse does not define. This finds those clashes so <c>plan</c>/<c>apply</c> can
/// warn about them. It is deliberately I/O-free: the caller supplies the full step set to examine (both the
/// steps being deployed and the ones already registered in the environment), so it can be unit-tested offline.
/// </summary>
internal static class RankCollisionDetector
{
    /// <summary>
    /// Returns one warning per colliding (coordinate, rank) group, ordered stably (by message, entity, stage,
    /// mode, then rank) so output is deterministic. Steps identical in every coordinate, label and ownership are
    /// treated as the same registration and collapsed, so supplying a step twice never fabricates a collision. A
    /// deployment step and a live step of another plugin type stay two steps even with the same name: both run.
    /// Callers are expected to have already excluded disabled steps, which never execute.
    /// </summary>
    /// <remarks>With <paramref name="oursOnly"/>, a group is reported only when one of its steps is the deployment's:
    /// steps the deployment does not own are not its to order (vela#720). With <paramref name="info"/>, a group where
    /// one step of the deployment shares its rank only with steps of managed solutions goes there instead of the
    /// warnings: nothing on the other side can be reordered, so it is a fact to know, not a problem (vela#804).</remarks>
    internal static IReadOnlyList<string> Detect(IEnumerable<RankStep> steps, bool oursOnly = false, List<string>? info = null)
    {
        List<string> warnings = [];

        var groups = steps
            .Distinct()
            .GroupBy(s => (s.Message, s.EntityLogicalName, s.Stage, s.Mode))
            .OrderBy(g => g.Key.Message, StringComparer.Ordinal)
            .ThenBy(g => g.Key.EntityLogicalName, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Stage)
            .ThenBy(g => g.Key.Mode);

        foreach (var group in groups)
        {
            foreach (IGrouping<int, RankStep> rankGroup in group.GroupBy(s => s.Rank).Where(r => r.Count() > 1).OrderBy(r => r.Key))
            {
                if (oursOnly && !rankGroup.Any(s => s.Ours))
                {
                    continue;
                }

                string[] labels = rankGroup
                    .Select(s => s.EveryTable ? $"{s.Label} (every table: no table filter)" : s.Label)
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToArray();
                // Only the deployment's own steps are its to move: name them when the group also holds others.
                string[] ours = rankGroup.Any(s => !s.Ours) && rankGroup.Any(s => s.Ours)
                    ? rankGroup.Where(s => s.Ours).Select(s => s.Label).OrderBy(x => x, StringComparer.Ordinal).ToArray()
                    : [];
                string text = FormatWarning(group.Key.Message, group.Key.EntityLogicalName, group.Key.Stage, group.Key.Mode, rankGroup.Key, labels, ours);
                bool onlyManagedOthers = rankGroup.Count(s => s.Ours) == 1 && rankGroup.Where(s => !s.Ours).All(s => s.Managed);
                if (info is not null && onlyManagedOthers)
                {
                    info.Add(text + " Every other step here is managed (the step or its plugin assembly), so only yours can move.");
                }
                else
                {
                    warnings.Add(text);
                }
            }
        }

        return warnings;
    }

    private static string FormatWarning(string message, string entity, int stage, int mode, int rank, string[] labels, string[] ours)
    {
        string lifecycle = DefinitionNormalizer.BuildStepLifecycleLabel(stage, mode);
        string scope = string.IsNullOrWhiteSpace(entity) ? message : $"{message} of {entity}";
        string head = $"Execution-order collision: {labels.Length} steps share rank {rank} on {scope} at {lifecycle}. ";
        if (ours.Length == 0)
        {
            return head + $"Their execution order is undefined; give them distinct WithExecutionOrder(...) values. Steps: {string.Join("; ", labels)}.";
        }

        string it = ours.Length == 1 ? "its" : "their";
        string them = ours.Length == 1 ? "it a WithExecutionOrder(...) value" : "them WithExecutionOrder(...) values";
        return head + $"Their execution order is undefined. Steps: {string.Join("; ", labels)}. Yours: {string.Join("; ", ours)}. " +
            $"If {it} order relative to the other steps matters, give {them} no other step uses here.";
    }
}
