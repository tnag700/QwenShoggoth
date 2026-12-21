namespace Shoggoth.Core.Runtime;

/// <summary>
/// Настройки рантайма хоста (config/settings.json). QP-паттерн: сохранение
/// промптов (SaveGenerationPrompts) по умолчанию ВЫКЛ — полный промпт есть
/// копия растущего чата на каждую итерацию, запись его в историю раздувает
/// хранилище (урок QP: «чтобы не раздувать chat.json», AgentLoop.cs:293-295).
/// Вкл — кнопка «промпт» в чате даст точный срез для диагностики.
///
/// Имя не «HostOptions»: это имя занято в Microsoft.Extensions.Hosting —
/// неоднозначность в любом файле с импортом обоих неймспейсов (Program.cs).
/// </summary>
public sealed class HostRuntimeOptions
{
    /// <summary>
    /// Сохранять снапшот промпта per assistant-сообщение (видимость «что модель
    /// реально видела»). Дефолт — false.
    /// </summary>
    public bool SavePrompts { get; set; }

    /// <summary>
    /// Idle-таймаут LLM-стрима (секунды): нет данных от сервера столько —
    /// соединение обрывается (OpenAiLlmClient; зависший SSE-стрим висел бы
    /// вечно, удерживая слот). -1 = без таймаута (ждать сколько нужно; отмена
    /// хода всё равно убивает запрос). 0 и значения &lt; -1 — мусор (ручная
    /// правка файла) → дефолт при загрузке (Sanitize).
    /// </summary>
    public const int DefaultLlmStreamIdleTimeoutSeconds = 120;

    // CancelAfter принимает не более uint.MaxValue - 1 миллисекунд.
    public const int MaxStreamIdleSeconds = (int)((uint.MaxValue - 1) / 1000);

    public static bool IsValidStreamIdleTimeout(int seconds) => seconds is -1 or >= 1 and <= MaxStreamIdleSeconds;

    public int LlmStreamIdleTimeoutSeconds { get; set; } = DefaultLlmStreamIdleTimeoutSeconds;

    // До заголовков шлюз может ждать в очереди 75 с и выполнять задание 600 с,
    // включая холодный старт модели. Оставляем 45 с на передачу и ответ.
    public const int DefaultGatewayHeadersTimeoutSeconds = 720;

    public int GatewayHeadersTimeoutSeconds { get; set; } = DefaultGatewayHeadersTimeoutSeconds;

    /// <summary>
    /// Глобальный потолок итераций агентного цикла за ход
    /// (AgentLoop.MaxIterations): одна итерация = один вызов LLM + исполнение
    /// его тулз. Защита от бесконечных циклов: исчерпал — агент останавливается.
    /// -1 — без лимита (зацикливание ловят другими способами: sanity-check,
    /// отмена, idle-таймаут стрима). 0 и значения &lt; -1 — мусор (ручная
    /// правка файла) → дефолт при загрузке (Sanitize).
    ///
    /// Единственный источник потолка: пер-профильных капов нет — решение
    /// владельца 2026-12-14 (пер-ролевые лимиты, в т.ч. ходов, вредят
    /// автономии; тот же принцип, что у MaxToolCallsPerTurn в tools.json).
    /// Имя «MaxTurns» — ради совместимости wire-словаря профилей
    /// (config/profiles/*.json исторически звал это maxTurns); семантически
    /// это «итерации цикла», а не «ходы диалога».
    /// </summary>
    public int MaxTurns { get; set; } = 300;

    /// <summary>
    /// Политика ретраев хода при серверных ошибках (5xx) и нехватке слотов
    /// (issue #48): «failfast» — ход падает на первой ошибке; «bounded» —
    /// бюджет <see cref="RetryMaxAttempts"/> повторов с бэкоффом (дефолт,
    /// прежнее поведение); «persistent» — повторять, пока не освободится слот
    /// или не исчерпается <see cref="PersistentRetryMaxMinutes"/> (кап от
    /// бесконечных циклов). Неизвестное значение → «bounded» (Sanitize).
    /// </summary>
    public string RetryMode { get; set; } = RetryModes.Bounded;

    /// <summary>Бюджет повторов хода для режима «bounded» (0 = без повторов).</summary>
    public int RetryMaxAttempts { get; set; } = 3;

    /// <summary>База экспоненциального бэкоффа ретраев хода, мс.</summary>
    public int RetryBackoffBaseMs { get; set; } = 200;

    /// <summary>Кэп экспоненциального бэкоффа ретраев хода, мс.</summary>
    public int RetryBackoffMaxMs { get; set; } = 2000;

    /// <summary>
    /// Кап суммарного ожидания для режима «persistent», минуты: сколько ход
    /// долбится до слота, прежде чем объявить ошибку (защита от бесконечных
    /// циклов — критерий приёмки issue #48).
    /// </summary>
    public int PersistentRetryMaxMinutes { get; set; } = 30;

    /// <summary>
    /// Таймаут ожидания свободного серверного слота на одну аренду, секунды
    /// (SlotManager.SlotWaitTimeout): насыщенный endpoint не вешает ход вечно.
    /// По исчерпании — SlotWaitTimeoutException, которую политика ретраев
    /// решает судьбу хода (см. <see cref="RetryMode"/>).
    /// </summary>
    public int SlotWaitTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Стратегия сжатия при выборе сервера из явного списка (SERVER_PREFERENCE):
    /// «compress_on_first_match» (дефолт, строгий порядок: сжимаем на первом
    /// сервере, способном обслужить ход) или «first_without_compaction» (сначала
    /// сервер, где полный ход влезает; лишь затем первый, способный со сжатием).
    /// См. <see cref="CompactionStrategies"/>.
    /// </summary>
    public string CompactionStrategy { get; set; } = CompactionStrategies.CompressOnFirstMatch;

    /// <summary>
    /// «Пропускать занятые»: если в явном списке совместимый, но занятый сервер
    /// (нет свободного устройства), перейти к следующему в списке, а не ждать на
    /// нём. Дефолт — false (ждать, порядок свят).
    /// </summary>
    public bool SkipBusyServers { get; set; }

    private readonly object _retrySync = new();

    /// <summary>
    /// Снимок всей политики ретраев одним куском (issue #51): ход берёт его на
    /// старте, поэтому смена настроек в UI действует со следующего хода. Лок
    /// гарантирует, что параллельное сохранение UI либо весь старый, либо весь
    /// новый набор.
    /// </summary>
    public RetryPolicySnapshot SnapshotRetryPolicy()
    {
        lock (_retrySync)
        {
            return new RetryPolicySnapshot(
                RetryModes.Normalize(RetryMode),
                RetryMaxAttempts,
                RetryBackoffBaseMs,
                RetryBackoffMaxMs,
                PersistentRetryMaxMinutes);
        }
    }

    /// <summary>Записать политику ретраев одним набором под тем же локом, что и <see cref="SnapshotRetryPolicy"/>.</summary>
    public void ApplyRetryPolicy(string mode, int maxAttempts, int backoffBaseMs, int backoffMaxMs, int persistentMaxMinutes)
    {
        lock (_retrySync)
        {
            RetryMode = RetryModes.Normalize(mode);
            RetryMaxAttempts = maxAttempts;
            RetryBackoffBaseMs = backoffBaseMs;
            RetryBackoffMaxMs = backoffMaxMs;
            PersistentRetryMaxMinutes = persistentMaxMinutes;
        }
    }

    /// <summary>Нелегитимные значения (правки руками) → дефолты (паттерн ToolLimitsOptions.Sanitize).</summary>
    public void Sanitize()
    {
        // Дефолты — из инициализаторов класса (единый источник; границы клампов
        // остаются инлайн: это страховки, а не настраиваемые значения).
        var defaults = new HostRuntimeOptions();

        if (!IsValidStreamIdleTimeout(LlmStreamIdleTimeoutSeconds))
        {
            LlmStreamIdleTimeoutSeconds = defaults.LlmStreamIdleTimeoutSeconds;
        }

        if (GatewayHeadersTimeoutSeconds is < 1 or > 86_400)
        {
            GatewayHeadersTimeoutSeconds = DefaultGatewayHeadersTimeoutSeconds;
        }

        // Потолок ходов: -1 («без лимита») или положительное; 0 и мусор глубже -1
        // (ручная правка settings.json) → дефолт (иначе -5 стал бы безлимитом).
        if (MaxTurns is 0 or < -1)
        {
            MaxTurns = defaults.MaxTurns;
        }

        RetryMode = RetryModes.Normalize(RetryMode);
        if (RetryMaxAttempts is < 0 or > 1000)
        {
            RetryMaxAttempts = defaults.RetryMaxAttempts;
        }

        if (RetryBackoffBaseMs is < 1 or > 60_000)
        {
            RetryBackoffBaseMs = defaults.RetryBackoffBaseMs;
        }

        if (RetryBackoffMaxMs is < 1 or > 600_000)
        {
            RetryBackoffMaxMs = defaults.RetryBackoffMaxMs;
        }

        if (RetryBackoffMaxMs < RetryBackoffBaseMs)
        {
            RetryBackoffMaxMs = RetryBackoffBaseMs;
        }

        if (PersistentRetryMaxMinutes is < 1 or > 1440)
        {
            PersistentRetryMaxMinutes = defaults.PersistentRetryMaxMinutes;
        }

        if (SlotWaitTimeoutSeconds is < 1 or > 86_400)
        {
            SlotWaitTimeoutSeconds = defaults.SlotWaitTimeoutSeconds;
        }

        CompactionStrategy = CompactionStrategies.Normalize(CompactionStrategy);
    }
}

/// <summary>
/// Неизменяемый снапшот политики ретраев хода (issue #51, DESIGN §16.1): весь
/// набор читается одним куском на старте принятого хода, текущий ход идёт в
/// стабильном профиле, смена настроек действует со следующего.
/// </summary>
public sealed record RetryPolicySnapshot(
    string Mode,
    int MaxAttempts,
    int BackoffBaseMs,
    int BackoffMaxMs,
    int PersistentMaxMinutes)
{
    /// <summary>
    /// Дефолт, когда у хоста нет опций (тесты, минимальная сборка). Снимок
    /// свежего <see cref="HostRuntimeOptions"/> — единый источник дефолтов:
    /// смена инициализаторов не разъедется с этим фолбэком.
    /// </summary>
    public static RetryPolicySnapshot Default { get; } = new HostRuntimeOptions().SnapshotRetryPolicy();
}

/// <summary>
/// Имена режимов политики ретраев хода (<see cref="HostRuntimeOptions.RetryMode"/>).
/// Строки, а не enum: settings.json правят руками и через UI, строка прощает
/// регистр/пробелы; неизвестное значение нормализуется в bounded.
/// </summary>
public static class RetryModes
{
    /// <summary>Ход падает на первой серверной ошибке / нехватке слота.</summary>
    public const string FailFast = "failfast";

    /// <summary>Бюджет повторов с бэкоффом (прежнее поведение, дефолт).</summary>
    public const string Bounded = "bounded";

    /// <summary>Повторять до освобождения слота, с капом по времени.</summary>
    public const string Persistent = "persistent";

    /// <summary>Нормализовать имя режима: регистр/пробелы/дефисы → канон; мусор → bounded.</summary>
    public static string Normalize(string? mode)
    {
        var raw = (mode ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return raw switch
        {
            FailFast or "fail_fast" => FailFast,
            Persistent => Persistent,
            _ => Bounded,
        };
    }
}

/// <summary>
/// Имена стратегий сжатия при выборе сервера из явного списка
/// (<see cref="HostRuntimeOptions.CompactionStrategy"/>). Строки, а не enum:
/// settings.json правят руками и через UI, строка прощает регистр/пробелы;
/// неизвестное значение нормализуется в дефолт.
/// </summary>
public static class CompactionStrategies
{
    /// <summary>Строгий порядок: сжимаем на первом сервере, способном обслужить ход (дефолт).</summary>
    public const string CompressOnFirstMatch = "compress_on_first_match";

    /// <summary>Сначала без сжатия: берём сервер, где полный ход влезает целиком.</summary>
    public const string FirstWithoutCompaction = "first_without_compaction";

    /// <summary>Нормализовать имя: регистр/пробелы/дефисы → канон; мусор → дефолт.</summary>
    public static string Normalize(string? strategy)
    {
        var raw = (strategy ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return raw switch
        {
            FirstWithoutCompaction or "without_compaction" => FirstWithoutCompaction,
            _ => CompressOnFirstMatch,
        };
    }
}
