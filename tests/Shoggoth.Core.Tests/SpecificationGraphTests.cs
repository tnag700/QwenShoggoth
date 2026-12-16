using System.Collections.Immutable;
using Shoggoth.Core.Specifications;
using static Shoggoth.Core.Specifications.SpecKind;

namespace Shoggoth.Core.Tests;

public sealed class SpecificationGraphTests
{
    [Fact]
    public void G1_MovingRequirementShowsOldAndNewImpactPathsWithoutInvalidatingOtherSiblings()
    {
        using var f = new SpecFixture();
        f.Save(f.Doc);
        var old = f.Doc.Nodes;
        var moved = old.SetItem(1, old[1] with { Parent = "X" });
        var plan = f.Service.Preview(1, new(1, moved));
        Assert.Equal(["K", "R"], plan.Change!.Affected.Order());
        var path = plan.Change.PathTo("K");
        Assert.Contains("S → R → K", path);
        Assert.Contains("X → R → K", path);
        Assert.Equal(1, plan.Next.Versions["X"].CheckRevision);
        Assert.Equal(2, plan.Next.Versions["K"].CheckRevision);
    }

    [Fact]
    public void G2_EdgeBoundaryAndMalformedJson()
    {
        var nodes = Enumerable.Range(0, 5000).Select(i => new SpecNode($"N{i}", Specification, "Ref")
            { References = ["N0", "N1", "N2", "N3"] }).ToImmutableArray();
        Assert.Equal(5000, SpecificationGraph.Create(new(1, nodes)).Referrers["N0"].Count());
        var extra = nodes.SetItem(0, nodes[0] with { References = [.. nodes[0].References, "N4"] });
        Assert.Throws<InvalidDataException>(() => SpecificationGraph.Create(new(1, extra)));
        Assert.Throws<InvalidDataException>(() => SpecJson.Import("""{"format":1,"nodes":[{"id":"S","kind":1,"title":"X"}]}"""));
        Assert.Throws<InvalidDataException>(() => SpecJson.Import("""{"format":1,"nodes":[],"attempts":[]}"""));
        Assert.Throws<InvalidDataException>(() => SpecJson.Import("""{"format":1,"nodes":[{"id":"X","id":"Y"}]}"""));
        Assert.Throws<InvalidDataException>(() => SpecJson.Import("""{"format":1,"nodes":[{"id":"X","kind":"1","title":"X"}]}"""));
        var deep = """{"format":1,"nodes":""" + new string('[', 32) + new string(']', 32) + "}";
        Assert.Throws<InvalidDataException>(() => SpecJson.Import(deep));
    }

    [Fact]
    public void G1_MixedCycleRejectedWithPath_ReferencesAndDiamondAllowed()
    {
        SpecNode root = new("A", Specification, "Project") { References = ["K"] };
        SpecNode left = new("B", Requirement, "Left") { Parent = "A" };
        SpecNode right = new("C", Requirement, "Right") { Parent = "A" };
        SpecNode leaf = new("K", Criterion, "Timeout") { Parent = "B", DependsOn = ["C"], References = ["A"] };
        SpecNode decision = new("D", Decision, "How") { Implements = ["B"] };
        var graph = SpecificationGraph.Create(new(1, [root, left, right, leaf, decision]));
        Assert.Equal(5, graph.Impact(["A"]).Count);
        Assert.Contains("K", graph.Referrers["A"]);
        var error = Assert.Throws<InvalidDataException>(() =>
            SpecificationGraph.Create(new(1, [root with { References = [], DependsOn = ["D"] }, left, decision])));
        Assert.Contains("A → D → B → A", error.Message);
    }

    [Fact]
    public void G2_LimitsAndStrictImport()
    {
        var nodes = Enumerable.Range(0, 5000).Select(i => new SpecNode($"S{i}", Specification, "Deep")
            { Parent = i == 4999 ? null : $"S{i + 1}" }).ToImmutableArray();
        Assert.Equal(5000, SpecificationGraph.Create(new(1, nodes)).Impact(["S4999"]).Count);
        Assert.Throws<InvalidDataException>(() => SpecificationGraph.Create(new(1, nodes.Add(new("A", Specification, "Extra")))));
        Assert.Throws<InvalidDataException>(() => SpecificationGraph.Create(new(1, [nodes[0], nodes[0]])));
        Assert.Throws<InvalidDataException>(() => SpecificationGraph.Create(new(1, [nodes[0]])));
        Assert.Throws<InvalidDataException>(() => SpecificationGraph.Create(new(1, [new("K", Criterion, "No parent")])));
        Assert.Throws<InvalidDataException>(() => SpecJson.Import("""{"format":1,"nodes":[],"nodes":[]}"""));
        Assert.Throws<InvalidDataException>(() => SpecJson.Import(new string(' ', 8 * 1024 * 1024 + 1)));
    }
}
