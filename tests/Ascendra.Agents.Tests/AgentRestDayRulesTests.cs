using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Tests;

public sealed class AgentRestDayRulesTests
{
    [Theory]
    [InlineData(AgentRestDay.Monday, "Lunes")]
    [InlineData(AgentRestDay.Wednesday, "Miércoles")]
    [InlineData(AgentRestDay.Sunday, "Domingo")]
    public void LabelsUseSpanishIsoWeekdays(AgentRestDay day, string expected)
    {
        Assert.Equal(expected, AgentRestDayRules.Label(day));
    }

    [Fact]
    public void AssignmentNormalizesStableAgentIdAndRejectsInvalidValues()
    {
        var assignment = AgentRestDayRules.Validate(new AgentRestDayAssignment(" 22111.0 ", AgentRestDay.Friday));
        Assert.Equal("22111", assignment.AgentId);
        Assert.Equal(AgentRestDay.Friday, assignment.Day);
        Assert.Throws<InvalidOperationException>(() => AgentRestDayRules.Validate(
            new AgentRestDayAssignment("", AgentRestDay.Monday)));
        Assert.Throws<InvalidOperationException>(() => AgentRestDayRules.Validate(
            new AgentRestDayAssignment("A", (AgentRestDay)0)));
        Assert.Throws<InvalidOperationException>(() => AgentRestDayRules.Validate(
            new AgentRestDayAssignment("A", AgentRestDay.Monday, -1)));
    }
}
