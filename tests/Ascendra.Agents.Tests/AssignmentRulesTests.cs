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

    [Fact]
    public void DripGivesEachActiveAgentANewAccountBeforeRepeating()
    {
        var rows = new[]
        {
            new AssignmentDistributionInput(new AssignmentPortfolioRow("OLD-1", "CONSUMO", 1m, "10"), "101"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("OLD-2", "CONSUMO", 1m, "10"), "101"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("OLD-3", "CONSUMO", 1m, "10"), "101"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("NEW-1", "CONSUMO", 1m, "10")),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("NEW-2", "CONSUMO", 1m, "10")),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("NEW-3", "CONSUMO", 1m, "10")),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("NEW-4", "CONSUMO", 1m, "10")),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("NEW-5", "CONSUMO", 1m, "10"))
        };

        var result = AssignmentRules.Distribute(rows, ["101", "102", "103"]);
        var drip = result.Where(item => item.ClientId.StartsWith("NEW-", StringComparison.Ordinal)).ToArray();

        Assert.Equal(5, drip.Length);
        var counts = new[] { "101", "102", "103" }
            .Select(agent => drip.Count(item => item.AgentId == agent))
            .ToArray();
        Assert.True(counts.Max() - counts.Min() <= 1);
        Assert.All(new[] { "101", "102", "103" }, agent => Assert.Contains(drip, item => item.AgentId == agent));
    }

    [Fact]
    public void RecalculateKeepsAccountsWithActiveAgents()
    {
        var rows = new[]
        {
            new AssignmentDistributionInput(new AssignmentPortfolioRow("A", "CONSUMO", 1m, "10"), "101"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("B", "CONSUMO", 1m, "10"), "102"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("C", "CONSUMO", 1m, "10"), "101")
        };

        var result = AssignmentRules.Recalculate(rows, ["101", "102"]);

        Assert.Equal("101", Assert.Single(result, item => item.ClientId == "A").AgentId);
        Assert.Equal("102", Assert.Single(result, item => item.ClientId == "B").AgentId);
        Assert.Equal("101", Assert.Single(result, item => item.ClientId == "C").AgentId);
    }

    [Fact]
    public void RecalculateMovesOnlyWhatIsNeededToIncludeANewAgent()
    {
        var rows = Enumerable.Range(1, 8)
            .Select(index => new AssignmentDistributionInput(new AssignmentPortfolioRow($"C{index}", "CONSUMO", 1m, "10"), index <= 4 ? "101" : "102"))
            .ToArray();

        var result = AssignmentRules.Recalculate(rows, ["101", "102", "103"]);

        Assert.Equal(8, result.Count);
        Assert.Equal(2, result.Count(item => item.AgentId == "103"));
        Assert.Equal(3, result.Count(item => item.AgentId == "101"));
        Assert.Equal(3, result.Count(item => item.AgentId == "102"));
        Assert.Equal(2, result.Count(item => item.AgentId != rows.Single(row => row.Row.ClientId == item.ClientId).ExistingAgentId));
    }

    [Fact]
    public void RecalculateRedistributesAccountsFromInactiveAgentsOnly()
    {
        var rows = new[]
        {
            new AssignmentDistributionInput(new AssignmentPortfolioRow("A", "CONSUMO", 1m, "10"), "101"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("B", "CONSUMO", 1m, "10"), "999"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("C", "CONSUMO", 1m, "10"), "999")
        };

        var result = AssignmentRules.Recalculate(rows, ["101", "102"]);

        Assert.Equal("101", Assert.Single(result, item => item.ClientId == "A").AgentId);
        Assert.All(result.Where(item => item.ClientId is "B" or "C"), item => Assert.Equal("102", item.AgentId));
    }

    [Fact]
    public void MixRedistributesAllUnanchoredAccountsFromTheirCurrentAgents()
    {
        var rows = new[]
        {
            new AssignmentDistributionInput(new AssignmentPortfolioRow("A", "CONSUMO", 1m, "10"), "101"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("B", "CONSUMO", 1m, "10"), "101"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("C", "CONSUMO", 1m, "10"), "102"),
            new AssignmentDistributionInput(new AssignmentPortfolioRow("D", "CONSUMO", 1m, "10"),
                Anchor: new AssignmentPromiseAnchor("D", "102", 77))
        };

        var result = AssignmentRules.Mix(rows, ["101", "102"]);

        Assert.Equal(4, result.Count);
        Assert.Equal("102", Assert.Single(result, item => item.ClientId == "D").AgentId);
        Assert.True(Assert.Single(result, item => item.ClientId == "D").IsPromiseAnchored);
        Assert.Equal(2, result.Count(item => item.AgentId == "101"));
        Assert.Equal(2, result.Count(item => item.AgentId == "102"));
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
