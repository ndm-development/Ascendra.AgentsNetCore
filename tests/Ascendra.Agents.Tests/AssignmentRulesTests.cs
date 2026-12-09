using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Tests;

public sealed class AssignmentRulesTests
{
    [Fact]
    public void ProductAndDiqueAreBalancedWithinEveryStratum()
    {
        var rows = Enumerable.Range(1, 12)
            .Select(index => new AssignmentDistributionInput(new AssignmentPortfolioRow($"1-1-{index:D4}",
                index <= 8 ? "CONSUMO" : "CREDIMAX", 100m, index <= 8 ? "12" : "20")))
            .ToArray();

        var result = AssignmentRules.Distribute(rows, ["101", "102", "103"]);

        Assert.Equal(12, result.Count);
        Assert.All(result.GroupBy(item => item.AgentId), group => Assert.InRange(group.Count(), 4, 4));
        foreach (var group in rows.GroupBy(item => (item.Row.ProductGroup, item.Row.DiqueGroup)))
        {
            var counts = result.Where(item => group.Select(row => row.Row.ClientId).Contains(item.ClientId))
                .GroupBy(item => item.AgentId).Select(item => item.Count()).DefaultIfEmpty().ToArray();
            Assert.True(counts.Max() - counts.Min() <= 1);
        }
    }

    [Fact]
    public void ValidPromiseAnchorStaysWithItsAgentAndCountsTowardDistribution()
    {
        var rows = new[]
        {
            new AssignmentDistributionInput(new AssignmentPortfolioRow("A", "CONSUMO", 1m, "10"),
                Anchor: new AssignmentPromiseAnchor("A", "202", 77)),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("B", "CONSUMO", 1m, "10")),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("C", "CONSUMO", 1m, "10"))
        };

        var result = AssignmentRules.Distribute(rows, ["101", "202"]);

        var anchored = Assert.Single(result, item => item.ClientId == "A");
        Assert.Equal("202", anchored.AgentId);
        Assert.True(anchored.IsPromiseAnchored);
        Assert.Equal(77, anchored.AnchorPromiseId);
        Assert.InRange(result.Count(item => item.AgentId == "101"), 1, 2);
    }

    [Theory]
    [InlineData("OTROS", "OTROS")]
    [InlineData("producto nuevo", "SIN CATEGORÍA")]
    [InlineData("CONSUMO", "CONSUMO")]
    public void ProductCategoryDoesNotDropUnknownValues(string product, string expected)
    {
        Assert.Equal(expected, AssignmentRules.ProductGroup(product));
    }

    [Theory]
    [InlineData("13", "0 a 13")]
    [InlineData("14", "14 a 18")]
    [InlineData("23", "19 a 23")]
    [InlineData("28", "24 a 28")]
    [InlineData("0 a 13", "0 a 13")]
    [InlineData("", "SIN CATEGORÍA")]
    public void DiqueUsesTheAgreedBuckets(string value, string expected)
    {
        Assert.Equal(expected, AssignmentRules.DiqueGroup(value));
    }
}
