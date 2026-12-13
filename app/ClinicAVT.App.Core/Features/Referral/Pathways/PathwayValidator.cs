using System.Text.Json;

namespace ClinicAVT.App.Core.Features.Referral.Pathways;

/// <summary>
/// Validates graph, expression, enum, and flag integrity of a <see cref="PathwayDefinition"/>.
/// </summary>
public static class PathwayValidator
{
    private static readonly HashSet<string> ValidNodeTypes = new(StringComparer.Ordinal)
    {
        "entry",
        "assessment",
        "info",
        "decision",
        "referral",
        "investigation",
        "redirect",
        "action",
        "prescribing",
    };

    private static readonly HashSet<string> ValidUrgencies = new(StringComparer.Ordinal)
    {
        "emergency",
        "urgent",
        "two_week_wait",
        "routine",
    };

    private static readonly HashSet<string> ValidInputTypes = new(StringComparer.Ordinal)
    {
        "bool",
        "enum",
        "number",
        "string",
    };

    private static readonly HashSet<string> ValidInputSources = new(StringComparer.Ordinal)
    {
        "transcript",
        "telemetry",
        "derived",
        "ehr",
    };

    private static readonly HashSet<string> ValidOperators = new(StringComparer.Ordinal)
    {
        "==",
        "!=",
        "<",
        "<=",
        ">",
        ">=",
        "in",
    };

    private static readonly HashSet<string> ValidSeverities = new(StringComparer.Ordinal)
    {
        "high",
        "medium",
        "low",
    };

    public static IReadOnlyList<string> Validate(PathwayDefinition pathway)
    {
        ArgumentNullException.ThrowIfNull(pathway);
        var errors = new List<string>();

        ValidateMetadata(pathway, errors);
        var nodeIds = ValidateNodes(pathway, errors);
        var flagIds = ValidateFlags(pathway, errors);
        ValidateNodeReferences(pathway, flagIds, errors);
        ValidateInputs(pathway, errors);
        ValidateEdgesAndReachability(pathway, nodeIds, flagIds, errors);

        return errors;
    }

    private static void ValidateMetadata(PathwayDefinition pathway, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(pathway.SchemaVersion))
        {
            errors.Add("missing 'schema_version'");
        }

        if (string.IsNullOrWhiteSpace(pathway.Id))
        {
            errors.Add("missing 'id'");
        }

        if (pathway.Document is null)
        {
            errors.Add("missing 'document' metadata");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(pathway.Document.Title))
            {
                errors.Add("document.title is required");
            }

            if (string.IsNullOrWhiteSpace(pathway.Document.SourceFile))
            {
                errors.Add("document.source_file is required");
            }

            if (pathway.Document.Pages < 1)
            {
                errors.Add("document.pages must be >= 1");
            }
        }

        if (pathway.Selection is null)
        {
            errors.Add("missing 'selection' spec");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(pathway.Selection.Summary))
            {
                errors.Add("selection.summary is required");
            }

            if (pathway.Selection.Cues.Count == 0)
            {
                errors.Add("selection.cues must contain at least one cue");
            }
        }
    }

    private static HashSet<string> ValidateNodes(PathwayDefinition pathway, List<string> errors)
    {
        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        if (pathway.Nodes.Count == 0)
        {
            errors.Add("pathway must contain at least one node");
            return nodeIds;
        }

        var entryCount = 0;
        var terminalCount = 0;
        foreach (var node in pathway.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                errors.Add("node is missing 'id'");
                continue;
            }

            if (!nodeIds.Add(node.Id))
            {
                errors.Add($"duplicate node id: {node.Id}");
            }

            if (!ValidNodeTypes.Contains(node.Type))
            {
                errors.Add($"node '{node.Id}' has unsupported type '{node.Type}'");
            }

            if (string.IsNullOrWhiteSpace(node.Text))
            {
                errors.Add($"node '{node.Id}' is missing 'text'");
            }

            if (node.Type == "entry")
            {
                entryCount++;
            }

            if (node.Terminal)
            {
                terminalCount++;
            }

            if (node.Type == "referral")
            {
                if (string.IsNullOrWhiteSpace(node.Urgency) || !ValidUrgencies.Contains(node.Urgency))
                {
                    errors.Add(
                        $"referral node '{node.Id}' has invalid urgency '{node.Urgency ?? ""}'");
                }
            }
        }

        if (entryCount == 0)
        {
            errors.Add("pathway must have at least one 'entry' node");
        }

        if (terminalCount == 0)
        {
            errors.Add("pathway must have at least one terminal node");
        }

        return nodeIds;
    }

    private static HashSet<string> ValidateFlags(PathwayDefinition pathway, List<string> errors)
    {
        var flagIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var flag in pathway.Flags)
        {
            if (string.IsNullOrWhiteSpace(flag.Id))
            {
                errors.Add("flag is missing 'id'");
                continue;
            }

            if (!flagIds.Add(flag.Id))
            {
                errors.Add($"duplicate flag id: {flag.Id}");
            }

            if (!ValidSeverities.Contains(flag.Severity))
            {
                errors.Add($"flag '{flag.Id}' has invalid severity '{flag.Severity}'");
            }
        }

        return flagIds;
    }

    private static void ValidateNodeReferences(
        PathwayDefinition pathway, HashSet<string> flagIds, List<string> errors)
    {
        foreach (var node in pathway.Nodes)
        {
            foreach (var flagRef in node.FlagRefs)
            {
                if (!flagIds.Contains(flagRef))
                {
                    errors.Add($"node '{node.Id}' references unknown flag '{flagRef}'");
                }
            }
        }
    }

    private static void ValidateInputs(PathwayDefinition pathway, List<string> errors)
    {
        foreach (var (name, input) in pathway.Inputs)
        {
            if (!ValidInputTypes.Contains(input.Type))
            {
                errors.Add($"input '{name}' has unsupported type '{input.Type}'");
            }

            if (!ValidInputSources.Contains(input.Source))
            {
                errors.Add($"input '{name}' has unsupported source '{input.Source}'");
            }

            if (input.Type == "enum" && (input.Values is null || input.Values.Count == 0))
            {
                errors.Add($"enum input '{name}' requires non-empty 'values'");
            }

            if (input.Source == "derived")
            {
                if (input.Expr is null)
                {
                    errors.Add($"derived input '{name}' requires 'expr'");
                }
                else
                {
                    ValidateConditionShape(input.Expr, $"input '{name}'.expr", errors);
                    foreach (var refVar in input.Expr.ReferencedVars())
                    {
                        if (string.Equals(refVar, name, StringComparison.Ordinal))
                        {
                            errors.Add($"derived input '{name}' references itself");
                        }
                        else if (!pathway.Inputs.ContainsKey(refVar))
                        {
                            errors.Add($"derived input '{name}' references unknown input '{refVar}'");
                        }
                    }
                }
            }

            if (input.Type == "enum" && input.Values is not null && input.Cues?.ByValue is not null)
            {
                var allowed = new HashSet<string>(input.Values, StringComparer.Ordinal);
                foreach (var cueKey in input.Cues.ByValue.Keys)
                {
                    if (!allowed.Contains(cueKey))
                    {
                        errors.Add(
                            $"enum input '{name}' cues key '{cueKey}' is not in declared values");
                    }
                }
            }
        }
    }

    private static void ValidateEdgesAndReachability(
        PathwayDefinition pathway,
        HashSet<string> nodeIds,
        HashSet<string> flagIds,
        List<string> errors)
    {
        var outgoing = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in nodeIds)
        {
            outgoing[id] = 0;
        }

        for (var i = 0; i < pathway.Edges.Count; i++)
        {
            var edge = pathway.Edges[i];
            var edgeLabel = $"edge[{i}] ({edge.From}->{edge.To})";

            if (!nodeIds.Contains(edge.From))
            {
                errors.Add($"{edgeLabel} 'from' references unknown node '{edge.From}'");
            }
            else
            {
                outgoing[edge.From]++;
            }

            if (!nodeIds.Contains(edge.To))
            {
                errors.Add($"{edgeLabel} 'to' references unknown node '{edge.To}'");
            }

            foreach (var flagRef in edge.FlagRefs)
            {
                if (!flagIds.Contains(flagRef))
                {
                    errors.Add($"{edgeLabel} references unknown flag '{flagRef}'");
                }
            }

            if (edge.When is not null)
            {
                ValidateConditionShape(edge.When, $"{edgeLabel}.when", errors);
                ValidateConditionInputs(edge.When, pathway.Inputs, edgeLabel, errors);
            }
        }

        foreach (var node in pathway.Nodes)
        {
            if (!node.Terminal && outgoing.TryGetValue(node.Id, out var count) && count == 0)
            {
                errors.Add($"non-terminal node '{node.Id}' has no outgoing edges");
            }
        }
    }

    private static void ValidateConditionShape(
        ConditionExpr expr, string context, List<string> errors)
    {
        var kinds = 0;
        if (expr.Var is not null)
        {
            kinds++;
        }

        if (expr.Not is not null)
        {
            kinds++;
        }

        if (expr.Any is not null)
        {
            kinds++;
        }

        if (expr.All is not null)
        {
            kinds++;
        }

        if (kinds != 1)
        {
            errors.Add($"{context} must specify exactly one of 'var', 'not', 'any', or 'all'");
            return;
        }

        if (expr.Op is not null)
        {
            if (expr.Var is null)
            {
                errors.Add($"{context} 'op' requires 'var'");
            }

            if (!ValidOperators.Contains(expr.Op))
            {
                errors.Add($"{context} has unsupported operator '{expr.Op}'");
            }

            if (expr.Value is null || expr.Value.Value.ValueKind == JsonValueKind.Null)
            {
                errors.Add($"{context} 'op' requires a non-null 'value'");
            }
        }

        if (expr.Not is not null)
        {
            ValidateConditionShape(expr.Not, $"{context}.not", errors);
        }

        if (expr.Any is not null)
        {
            if (expr.Any.Count == 0)
            {
                errors.Add($"{context}.any must not be empty");
            }

            foreach (var child in expr.Any)
            {
                ValidateConditionShape(child, $"{context}.any", errors);
            }
        }

        if (expr.All is not null)
        {
            if (expr.All.Count == 0)
            {
                errors.Add($"{context}.all must not be empty");
            }

            foreach (var child in expr.All)
            {
                ValidateConditionShape(child, $"{context}.all", errors);
            }
        }
    }

    private static void ValidateConditionInputs(
        ConditionExpr expr,
        IReadOnlyDictionary<string, PathwayInput> inputs,
        string edgeLabel,
        List<string> errors)
    {
        foreach (var varName in expr.ReferencedVars())
        {
            if (!inputs.ContainsKey(varName))
            {
                errors.Add($"{edgeLabel} 'when' references unknown input '{varName}'");
            }
        }

        foreach (var (varName, op, value) in expr.Comparisons())
        {
            if (op is not ("==" or "!=") || value is null || value.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (inputs.TryGetValue(varName, out var input)
                && input.Type == "enum"
                && input.Values is not null)
            {
                var str = value.Value.GetString() ?? "";
                if (!input.Values.Contains(str, StringComparer.Ordinal))
                {
                    errors.Add(
                        $"{edgeLabel} compares enum '{varName}' to invalid value '{str}'");
                }
            }
        }
    }
}
