using Shoggoth.Core.Board;

namespace Shoggoth.Core.Agents;

public static class DeliveryReport
{
    /// <summary>Вердикт зависит только от проверок текущего снимка и состояния доски.</summary>
    public static string Format(string text, BuildProof? proof, bool allTasksDone)
    {
        var reason = proof switch
        {
            null => "Нет актуальной проверки проекта.",
            { RuntimePassed: false } => "Проверка запуска завершилась ошибкой.",
            { Success: false } => "Сборка не подтверждена.",
            { RuntimePassed: null } => "Нет подтверждения запуска.",
            _ when !allTasksDone => "Не все задачи завершены.",
            _ => null,
        };
        var verdict = reason is null
            ? "Результат принят. Харнес подтвердил сборку и запуск, все задачи завершены."
            : "Результат не принят. " + reason;
        if (proof?.ArtifactSha256 is { Length: >= 12 } sha)
            verdict += $" SHA-256 файла начинается с `{sha[..12]}`.";

        return verdict + "\n\nКомментарий агента\n\n> " + text.ReplaceLineEndings("\n> ");
    }
}
