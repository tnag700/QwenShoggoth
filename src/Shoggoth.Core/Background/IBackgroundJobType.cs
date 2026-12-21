namespace Shoggoth.Core.Background;

/// <summary>
/// Тип фоновой джобы (BACKGROUND_JOBS.md): код-определение операции — как собрать
/// промпт шага и что сделать с результатом. Настройки (endpoint'ы, systemPrompt,
/// enabled) приходят из <see cref="BackgroundJobTypeOptions"/>, не отсюда.
/// </summary>
public interface IBackgroundJobType
{
    /// <summary>Id типа («kanban-beautify»); совпадает с <see cref="BackgroundJob.Type"/>.</summary>
    string Id { get; }

    /// <summary>Человекочитаемое имя (UI).</summary>
    string DisplayName { get; }

    /// <summary>
    /// Собрать пользовательский промпт шага. <paramref name="previousOutput"/> — выход
    /// предыдущего шага (для stepIndex 0 — пустая строка; тип читает базу из payload).
    /// <paramref name="options"/> — настройки типа из конфига (systemPrompt сюда НЕ
    /// входит — раннер кладёт его отдельным system-сообщением).
    /// </summary>
    string BuildPrompt(
        BackgroundJob job,
        int stepIndex,
        BackgroundJobStep step,
        string previousOutput,
        BackgroundJobTypeOptions options);

    /// <summary>Повтор с тем же jobId и ответом безопасен даже после частичной записи. Требует явной гарантии типа.</summary>
    bool CanReplayApply => false;

    /// <summary>
    /// Применить финальный ответ. При <see cref="CanReplayApply"/> тип отвечает за идемпотентность.
    /// <paramref name="endpointId"/> — id endpoint'а (слота), выполнившего шаги:
    /// тип может сохранить его как автора результата (версия описания — «имя_автора
    /// (слот)», BACKGROUND_JOBS волна 3).
    /// </summary>
    Task ApplyAsync(
        BackgroundJob job,
        string output,
        string? endpointId = null,
        CancellationToken cancellationToken = default);
}