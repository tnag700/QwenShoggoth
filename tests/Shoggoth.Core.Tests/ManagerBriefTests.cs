using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Tests;

public class ManagerBriefTests
{
    [Theory]
    [InlineData("[RESULT] T-1 готово, см. docs/api.md")]
    [InlineData("[BLOCKED] T-2 нужен доступ")]
    [InlineData("[DECISION] T-3 согласовать API")]
    [InlineData("T-0004: [RESULT] smoke.log")]
    [InlineData("T-5 [blocked] нет данных")]
    public void DeliversExplicitOutcomesWhileTeamIsBusy(string brief)
    {
        Assert.Equal(brief, ManagerBrief.ForDirector(" \n " + brief + "  \r\nвнутренний отчёт", true));
    }

    [Theory]
    [InlineData("[PROGRESS] T-1 передано", false)]
    [InlineData("T-1: [progress] жду", false)]
    [InlineData("[PROGRESS] T-1 передано\n[RESULT] цитата", true)]
    [InlineData("Промежуточный текст с [BLOCKED]", true)]
    [InlineData("[RESULTS] это другой тег", true)]
    [InlineData(" \t\r\n", false)]
    [InlineData("[RESULT]", true)]
    [InlineData("[RESULT]\n[PROGRESS] промежуточный текст", false)]
    [InlineData("[RESULT]\n{\n\"state\": \"busy\"\n}", true)]
    [InlineData("[\r\n1,2,3\r\n]", false)]
    [InlineData("[Статус подчинённых — 1 агент:]\n- Воркер: Busy", false)]
    [InlineData("```cs\nConsole.WriteLine();\n```", false)]
    [InlineData("[RESULT] ~~~json\n{}\n~~~", false)]
    public void DoesNotForwardNoise(string text, bool active)
    {
        Assert.Null(ManagerBrief.ForDirector(text, active));
    }

    [Theory]
    [InlineData("T-1 готово\nлог\nлог", "T-1 готово")]
    [InlineData("T-2 в review\r[Статус подчинённых — 2 агента:]\r- A", "T-2 в review")]
    [InlineData("[RESULT] T-3 api.h [Статус подчинённых — 1 агент:] - A", "[RESULT] T-3 api.h")]
    [InlineData("[DECISION] T-4 выбор ```sh\ncommand", "[DECISION] T-4 выбор")]
    [InlineData("[RESULT]\nT-5 готово, см. result.md\nлоги", "[RESULT] T-5 готово, см. result.md")]
    public void KeepsOnlySummary(string text, string expected)
    {
        Assert.Equal(expected, ManagerBrief.ForDirector(text, false));
    }

    [Fact]
    public void LimitsUtf16WithoutBreakingPairsOrDroppingTaskId()
    {
        string prefix = "T-10 [RESULT] ";
        string full = prefix.PadRight(600, 'x');
        Assert.Equal(full, ManagerBrief.ForDirector(full, true));
        foreach (int length in new[] { 598, 599, 600 })
        {
            string input = prefix.PadRight(length, 'x') + "🌐more";
            string? brief = ManagerBrief.ForDirector(input, true);
            Assert.NotNull(brief);
            Assert.StartsWith(prefix, brief);
            Assert.InRange(brief.Length, 599, 600);
            Assert.EndsWith("…", brief);
            Assert.False(char.IsHighSurrogate(brief[^2]));
            Assert.Equal(brief, ManagerBrief.ForDirector(brief, true));
        }
    }
}
