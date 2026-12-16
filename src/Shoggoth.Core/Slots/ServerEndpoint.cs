namespace Shoggoth.Core.Slots;

/// <summary>Endpoint LLM-сервера (config/servers.json, DESIGN.md §5.3).</summary>
public sealed class ServerEndpoint
{
    public required string Id { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool GatewayManaged { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ExactRouting { get; init; }

    /// <summary>Публичные подсказки владельцев для выбора модели. Только текущий снимок шлюза.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> GatewayHints { get; set; } = [];

    internal bool GatewayOnline { get; set; } = true;

    /// <summary>Base URL вида http://host:8000/v1 (клиент добавляет chat/completions).</summary>
    public required string BaseUrl { get; init; }

    public string Model { get; set; } = "";

    /// <summary>Максимум параллельных генераций (SlotManager не знает internals сервера — §5.2).</summary>
    public int MaxParallel { get; set; } = 4;

    /// <summary>Приоритет выбора при нескольких доступных endpoint'ах (больше — раньше).</summary>
    public int Priority { get; set; }

    /// <summary>
    /// Лимит контекста модели в токенах (0 — неизвестен). Экстра-информация
    /// о ресурсе: сколько контекста сервер физически держит (аналог
    /// limit.context в opencode-провайдерах).
    /// </summary>
    public int ContextLimit { get; set; }

    /// <summary>Лимит выходных токенов модели (0 — неизвестен; аналог limit.output).</summary>
    public int OutputLimit { get; set; }

    /// <summary>
    /// Endpoint поддерживает зрение (мультимодальные запросы, MULTIMODAL волна 1).
    /// Дефолт false — консервативно («не знаем»): без явного true картинки не
    /// отправляются, а деградируют в текстовую заглушку (запрос НЕ падает). В
    /// стэке владельца все движки с зрением — выставлять true в servers.json.
    /// </summary>
    public bool Vision { get; set; }

    /// <summary>
    /// Bearer-ключ для OpenAI-совместимых серверов, требующих авторизацию
    /// (OpenRouter, прокси с токеном и т.п.). Null/пусто — заголовок не ставится
    /// (локальные llama.cpp/vLLM без ключа). Хранится в config/servers.json.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Включён ли endpoint в маршрутизацию (SERVER_TOGGLE). Выключенный сервер
    /// НЕ выбирается ни в авто-режиме, ни для пиннинга: агенты с пином на него
    /// мягко фолбэкаются на доступный (как при Down), а при повторном включении
    /// пины возвращаются на место. Сценарий: коммунальный сервер внезапно стал
    /// чужим (хост забрал его себе) — быстро гасим, не удаляя конфиг.
    /// Дефолт true — старые servers.json без поля продолжают работать.
    /// </summary>
    public bool Enabled { get; set; } = true;
}

public enum EndpointState
{
    Up,
    Down,
}

/// <summary>Здоровье endpoint'а (пассивное: по последним успехам/отказам, §5.2).</summary>
public sealed class EndpointHealth
{
    public EndpointState State { get; set; } = EndpointState.Up;

    public int ConsecutiveFailures { get; set; }

    public DateTimeOffset? LastFailureAt { get; set; }

    public DateTimeOffset? LastSuccessAt { get; set; }

    /// <summary>
    /// Момент последней half-open пробы Down endpoint'а (одна проба за раз —
    /// иначе волна запросов сразу роняет ещё живой сервер). Null — пробы нет.
    /// </summary>
    public DateTimeOffset? ProbeAt { get; set; }
}
