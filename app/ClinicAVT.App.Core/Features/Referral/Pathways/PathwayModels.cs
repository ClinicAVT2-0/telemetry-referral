using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClinicAVT.App.Core.Features.Referral.Pathways;

/// <summary>
/// Pre-processed clinical pathway graph matching <c>schema_version: "0.2"</c>.
/// </summary>
public sealed record PathwayDefinition
{
    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; init; } = "";

    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("document")]
    public DocumentMeta? Document { get; init; }

    [JsonPropertyName("extraction")]
    public ExtractionMeta? Extraction { get; init; }

    [JsonPropertyName("selection")]
    public SelectionSpec? Selection { get; init; }

    [JsonPropertyName("nodes")]
    public IReadOnlyList<PathwayNode> Nodes { get; init; } = [];

    [JsonPropertyName("edges")]
    public IReadOnlyList<PathwayEdge> Edges { get; init; } = [];

    [JsonPropertyName("inputs")]
    public IReadOnlyDictionary<string, PathwayInput> Inputs { get; init; } =
        new Dictionary<string, PathwayInput>(StringComparer.Ordinal);

    [JsonPropertyName("flags")]
    public IReadOnlyList<PathwayFlag> Flags { get; init; } = [];
}

public sealed record DocumentMeta
{
    [JsonPropertyName("title")]
    public string Title { get; init; } = "";

    [JsonPropertyName("issuer")]
    public string Issuer { get; init; } = "";

    [JsonPropertyName("source_file")]
    public string SourceFile { get; init; } = "";

    [JsonPropertyName("guideline_file")]
    public string? GuidelineFile { get; init; }

    [JsonPropertyName("pages")]
    public int Pages { get; init; }

    [JsonPropertyName("version")]
    public string Version { get; init; } = "";

    [JsonPropertyName("date")]
    public string Date { get; init; } = "";

    [JsonPropertyName("setting")]
    public string Setting { get; init; } = "primary care";

    [JsonPropertyName("status")]
    public string Status { get; init; } = "active";

    [JsonPropertyName("review_warning")]
    public string? ReviewWarning { get; init; }
}

public sealed record ExtractionMeta
{
    [JsonPropertyName("method")]
    public string Method { get; init; } = "";

    [JsonPropertyName("model")]
    public string Model { get; init; } = "";

    [JsonPropertyName("extracted_at")]
    public string ExtractedAt { get; init; } = "";

    [JsonPropertyName("reviewed_by")]
    public string? ReviewedBy { get; init; }

    [JsonPropertyName("review_status")]
    public string ReviewStatus { get; init; } = "pending_clinical_review";
}

public sealed record SelectionSpec
{
    [JsonPropertyName("summary")]
    public string Summary { get; init; } = "";

    [JsonPropertyName("cues")]
    public IReadOnlyList<string> Cues { get; init; } = [];
}

public sealed record PathwayNode
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("text")]
    public string Text { get; init; } = "";

    [JsonPropertyName("items")]
    public IReadOnlyList<string>? Items { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    [JsonPropertyName("urgency")]
    public string? Urgency { get; init; }

    [JsonPropertyName("destination")]
    public string? Destination { get; init; }

    [JsonPropertyName("terminal")]
    public bool Terminal { get; init; }

    [JsonPropertyName("flag_refs")]
    public IReadOnlyList<string> FlagRefs { get; init; } = [];
}

public sealed record PathwayEdge
{
    [JsonPropertyName("from")]
    public string From { get; init; } = "";

    [JsonPropertyName("to")]
    public string To { get; init; } = "";

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("condition")]
    public string? Condition { get; init; }

    [JsonPropertyName("confidence")]
    public string Confidence { get; init; } = "high";

    [JsonPropertyName("when")]
    public ConditionExpr? When { get; init; }

    [JsonPropertyName("flag_refs")]
    public IReadOnlyList<string> FlagRefs { get; init; } = [];
}

/// <summary>
/// Recursive boolean or comparison expression used in edge <c>when</c> clauses and derived inputs.
/// </summary>
public sealed record ConditionExpr
{
    [JsonPropertyName("var")]
    public string? Var { get; init; }

    [JsonPropertyName("op")]
    public string? Op { get; init; }

    [JsonPropertyName("value")]
    public JsonElement? Value { get; init; }

    [JsonPropertyName("not")]
    public ConditionExpr? Not { get; init; }

    [JsonPropertyName("any")]
    public IReadOnlyList<ConditionExpr>? Any { get; init; }

    [JsonPropertyName("all")]
    public IReadOnlyList<ConditionExpr>? All { get; init; }

    public IEnumerable<string> ReferencedVars()
    {
        if (!string.IsNullOrEmpty(Var))
        {
            yield return Var;
        }

        if (Not is not null)
        {
            foreach (var v in Not.ReferencedVars())
            {
                yield return v;
            }
        }

        if (Any is not null)
        {
            foreach (var child in Any)
            {
                foreach (var v in child.ReferencedVars())
                {
                    yield return v;
                }
            }
        }

        if (All is not null)
        {
            foreach (var child in All)
            {
                foreach (var v in child.ReferencedVars())
                {
                    yield return v;
                }
            }
        }
    }

    public IEnumerable<(string VarName, string Op, JsonElement? Value)> Comparisons()
    {
        if (!string.IsNullOrEmpty(Var) && !string.IsNullOrEmpty(Op))
        {
            yield return (Var, Op, Value);
        }

        if (Not is not null)
        {
            foreach (var c in Not.Comparisons())
            {
                yield return c;
            }
        }

        if (Any is not null)
        {
            foreach (var child in Any)
            {
                foreach (var c in child.Comparisons())
                {
                    yield return c;
                }
            }
        }

        if (All is not null)
        {
            foreach (var child in All)
            {
                foreach (var c in child.Comparisons())
                {
                    yield return c;
                }
            }
        }
    }
}

public sealed record PathwayInput
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("source")]
    public string Source { get; init; } = "";

    [JsonPropertyName("label")]
    public string Label { get; init; } = "";

    [JsonPropertyName("question")]
    public string? Question { get; init; }

    [JsonPropertyName("group")]
    public string? Group { get; init; }

    [JsonPropertyName("values")]
    public IReadOnlyList<string>? Values { get; init; }

    [JsonPropertyName("cues")]
    [JsonConverter(typeof(PathwayCueSetConverter))]
    public PathwayCueSet? Cues { get; init; }

    [JsonPropertyName("neg_cues")]
    public IReadOnlyList<string>? NegCues { get; init; }

    [JsonPropertyName("expr")]
    public ConditionExpr? Expr { get; init; }
}

/// <summary>
/// Input cues: either a flat list (for boolean inputs) or a value-to-phrases map (for enum inputs).
/// </summary>
public sealed record PathwayCueSet(
    IReadOnlyList<string>? Phrases,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? ByValue);

public sealed class PathwayCueSetConverter : JsonConverter<PathwayCueSet>
{
    public override PathwayCueSet? Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var list = JsonSerializer.Deserialize<List<string>>(ref reader, options) ?? [];
            return new PathwayCueSet(list, null);
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
                ref reader, options) ?? [];
            var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var (key, val) in raw)
            {
                map[key] = val;
            }

            return new PathwayCueSet(null, map);
        }

        throw new JsonException($"Expected array or object for 'cues', got {reader.TokenType}.");
    }

    public override void Write(
        Utf8JsonWriter writer, PathwayCueSet value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Phrases is not null)
        {
            JsonSerializer.Serialize(writer, value.Phrases, options);
        }
        else if (value.ByValue is not null)
        {
            JsonSerializer.Serialize(writer, value.ByValue, options);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

public sealed record PathwayFlag
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("severity")]
    public string Severity { get; init; } = "";

    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("location")]
    public string Location { get; init; } = "";

    [JsonPropertyName("text")]
    public string Text { get; init; } = "";
}
