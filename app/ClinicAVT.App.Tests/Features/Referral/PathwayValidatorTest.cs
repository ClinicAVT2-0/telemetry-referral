using System.Text.Json;
using ClinicAVT.App.Core.Features.Referral.Pathways;

namespace ClinicAVT.App.Tests.Features.Referral;

public sealed class PathwayValidatorTest
{
    private static PathwayDefinition LoadGolden()
    {
        var dir = PathwayStore.FindPathwaysDirectory(AppContext.BaseDirectory);
        Assert.NotNull(dir);
        var result = PathwayStore.LoadFile(Path.Combine(dir, "ncl-palpitations.json"));
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.NotNull(result.Pathway);
        return result.Pathway;
    }

    [Fact]
    public void AllShippedPathwayFilesAreValid()
    {
        var dir = PathwayStore.FindPathwaysDirectory(AppContext.BaseDirectory);
        Assert.NotNull(dir);

        var results = PathwayStore.LoadDirectory(dir);
        Assert.NotEmpty(results);
        Assert.All(results, r => Assert.True(r.IsValid, $"{r.FileName}: {string.Join("; ", r.Errors)}"));
    }

    [Fact]
    public void GoldenPalpitationsPathwayParsesAllFields()
    {
        var pathway = LoadGolden();

        Assert.Equal("0.2", pathway.SchemaVersion);
        Assert.Equal("ncl-palpitations", pathway.Id);
        Assert.Equal("Palpitations Primary Care Protocol", pathway.Document?.Title);
        Assert.Equal(23, pathway.Nodes.Count);
        Assert.Equal(22, pathway.Edges.Count);
        Assert.Equal(13, pathway.Inputs.Count);
        Assert.Equal(5, pathway.Flags.Count);

        var chestPain = pathway.Inputs["chest_pain_now"];
        Assert.Equal("bool", chestPain.Type);
        Assert.NotNull(chestPain.Cues?.Phrases);
        Assert.Contains("chest pain", chestPain.Cues.Phrases);

        var ecg = pathway.Inputs["ecg_result"];
        Assert.Equal("enum", ecg.Type);
        Assert.NotNull(ecg.Cues?.ByValue);
        Assert.Contains("atrial fibrillation", ecg.Cues.ByValue["atrial fibrillation"]);

        var derived = pathway.Inputs["any_emergency_red_flag"];
        Assert.Equal("derived", derived.Source);
        Assert.NotNull(derived.Expr?.Any);
        Assert.Equal(3, derived.Expr.Any.Count);
    }

    [Fact]
    public void RejectsUnknownEdgeTarget()
    {
        var pathway = LoadGolden();
        var broken = pathway with
        {
            Edges = [.. pathway.Edges, new PathwayEdge { From = "E1", To = "MISSING_NODE" }],
        };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("MISSING_NODE", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsUnknownInputInEdgeWhenClause()
    {
        var pathway = LoadGolden();
        var broken = pathway with
        {
            Edges =
            [
                .. pathway.Edges,
                new PathwayEdge
                {
                    From = "D1",
                    To = "U1",
                    When = new ConditionExpr { Var = "does_not_exist" },
                },
            ],
        };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("does_not_exist", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsInvalidEnumValueInWhenClause()
    {
        var pathway = LoadGolden();
        using var doc = JsonDocument.Parse("\"ventricular_storm\"");
        var broken = pathway with
        {
            Edges =
            [
                .. pathway.Edges,
                new PathwayEdge
                {
                    From = "I2",
                    To = "B1",
                    When = new ConditionExpr
                    {
                        Var = "ecg_result",
                        Op = "==",
                        Value = doc.RootElement.Clone(),
                    },
                },
            ],
        };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("ventricular_storm", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsUnknownFlagReference()
    {
        var pathway = LoadGolden();
        var first = pathway.Nodes[0] with { FlagRefs = ["F999"] };
        var broken = pathway with { Nodes = [first, .. pathway.Nodes.Skip(1)] };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("F999", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsNonTerminalNodeWithoutOutgoingEdge()
    {
        var pathway = LoadGolden();
        var broken = pathway with
        {
            Nodes =
            [
                .. pathway.Nodes,
                new PathwayNode { Id = "ORPHAN", Type = "info", Text = "Dead end", Terminal = false },
            ],
        };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("ORPHAN", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsDuplicateNodeId()
    {
        var pathway = LoadGolden();
        var broken = pathway with { Nodes = [.. pathway.Nodes, pathway.Nodes[0]] };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("duplicate node id: E1", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsDerivedInputSelfReference()
    {
        var pathway = LoadGolden();
        var inputs = new Dictionary<string, PathwayInput>(pathway.Inputs, StringComparer.Ordinal)
        {
            ["self_loop"] = new PathwayInput
            {
                Type = "bool",
                Source = "derived",
                Label = "Self loop",
                Expr = new ConditionExpr { Var = "self_loop" },
            },
        };
        var broken = pathway with { Inputs = inputs };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("references itself", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsReferralNodeWithoutValidUrgency()
    {
        var pathway = LoadGolden();
        var broken = pathway with
        {
            Nodes =
            [
                .. pathway.Nodes,
                new PathwayNode
                {
                    Id = "BAD_REF",
                    Type = "referral",
                    Text = "Refer somewhere",
                    Urgency = "whenever",
                    Terminal = true,
                },
            ],
        };

        var errors = PathwayValidator.Validate(broken);
        Assert.Contains(errors, e => e.Contains("BAD_REF", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadFileReportsMalformedJsonCleanly()
    {
        var temp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(temp, "{ not valid json");
            var result = PathwayStore.LoadFile(temp);
            Assert.False(result.IsValid);
            Assert.Null(result.Pathway);
            Assert.NotEmpty(result.Errors);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
