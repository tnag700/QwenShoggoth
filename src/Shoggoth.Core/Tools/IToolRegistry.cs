using System.Collections.Concurrent;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Реестр тулз (DESIGN.md §16.6): имя → инструмент. Дубликат имени — ошибка
/// регистрации (не тихий last-wins). Исполнение: неизвестная тулза → текст ошибки;
/// исключение → "Error: ..." текст (агент может восстановиться); отмена — наверх.
/// Динамическая регистрация (MCP, §20.5-пререквизит): TryRegister (коллизия →
/// false, не throw) + UnregisterWhere (перерегистрация сервера, type-aware).
/// </summary>
public interface IToolRegistry
{
    IReadOnlyList<ToolDefinition> Definitions { get; }

    /// <summary>
    /// Runtime-порядок тулз (ROLE_TOOL_ACCESS §4): sparse-карта «имя → order»,
    /// перетирает compile-time <see cref="ToolDefinition.Order"/> при сортировке
    /// <see cref="Definitions"/>. Глобальна (одна карта на все проекты — хост сетит
    /// один экземпляр в каждый реестр). Пустая = все тулзы на дефолтах.
    /// </summary>
    ConcurrentDictionary<string, int> OrderOverrides { get; set; }

    /// <summary>Регистрация с гарантией: дубликат имени → исключение (builtin-тулзы).</summary>
    void Register(ITool tool);

    /// <summary>Регистрация без исключения: false — имя занято (MCP: коллизия с builtin → warn+skip).</summary>
    bool TryRegister(ITool tool);

    /// <summary>
    /// Снять тулзы, подходящие под предикат; число снятых. MCP-перерегистрация:
    /// снимает ТОЛЬКО свои тулзы (проверка типа), а не builtin'ы, случайно
    /// разделившие префикс (сервер «git» не должен сносить git_status/git_diff).
    /// </summary>
    int UnregisterWhere(Func<ITool, bool> predicate);

    Task<string> ExecuteAsync(
        string name,
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>Реестр в памяти (встроенные тулзы + тестовые фейки + динамические MCP).</summary>
public sealed class InMemoryToolRegistry : IToolRegistry
{
    // ConcurrentDictionary: MCP-регистрация приходит из фоновых потоков (reload,
    // ленивый реконнект), пока агенты исполняют тулзы (паттерн QP ToolRegistry).
    private readonly ConcurrentDictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);

    // Порядок регистрации — отдельно: обход ConcurrentDictionary НЕ сохраняет
    // порядок вставки, а Definitions обещает его тулзам без Order (стабильная
    // сортировка + «хвост» в порядке регистрации). Лок также закрывает
    // обновление MCP-каталога от читателей. Исполнение тулз идёт вне лока.
    private readonly List<ITool> _registrationOrder = [];
    internal object RegistrationGate { get; } = new();

    internal ITool? Find(string name)
    {
        lock (RegistrationGate)
        {
            return _tools.GetValueOrDefault(name);
        }
    }

    /// <summary>
    /// Runtime-порядок тулз (ROLE_TOOL_ACCESS §4): sparse-карта «имя → order»,
    /// задаётся хостом из config/tools-order.json и перетирает compile-time
    /// <see cref="ToolDefinition.Order"/>. Глобальна (одна карта на все проекты —
    /// хост сетит один экземпляр в каждый реестр). ConcurrentDictionary: UI правит
    /// из Blazor-потока, реестр читает на каждом запросе модели. Пустая = все тулзы
    /// на дефолтах.
    /// </summary>
    public ConcurrentDictionary<string, int> OrderOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public void Register(ITool tool)
    {
        if (!_tools.TryAdd(tool.Definition.Name, tool))
        {
            throw new InvalidOperationException(
                $"duplicate tool name '{tool.Definition.Name}': уже зарегистрирован");
        }

        lock (RegistrationGate)
        {
            _registrationOrder.Add(tool);
        }
    }

    public bool TryRegister(ITool tool)
    {
        if (!_tools.TryAdd(tool.Definition.Name, tool))
        {
            return false;
        }

        lock (RegistrationGate)
        {
            _registrationOrder.Add(tool);
        }

        return true;
    }

    public int UnregisterWhere(Func<ITool, bool> predicate)
    {
        var removed = 0;
        foreach (var key in _tools.Keys)
        {
            if (_tools.TryGetValue(key, out var tool) && predicate(tool)
                && _tools.TryRemove(key, out _))
            {
                removed++;
                lock (RegistrationGate)
                {
                    _registrationOrder.RemoveAll(candidate => ReferenceEquals(candidate, tool));
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// Определения тулз в порядке для запроса модели (порт QP ToolRegistry:
    /// стабильная сортировка по [Tool(Order=N)]). Приоритет ключа: runtime-override
    /// (<see cref="OrderOverrides"/>, ROLE_TOOL_ACCESS §4) → compile-time
    /// <see cref="ToolDefinition.Order"/> → «хвост» (int.MaxValue). OrderBy стабилен,
    /// поэтому тулзы без ключа сохраняют порядок регистрации (RegisterAll группирует
    /// их по категориям).
    /// </summary>
    public IReadOnlyList<ToolDefinition> Definitions
    {
        get
        {
            List<ITool> snapshot;
            lock (RegistrationGate)
            {
                snapshot = [.. _registrationOrder];
            }

            var overrides = OrderOverrides;
            return snapshot
                .Where(tool => tool.IsAdvertised)
                .Select(tool => tool.Definition)
                .OrderBy(definition => overrides.TryGetValue(definition.Name, out var overrideOrder)
                    ? overrideOrder
                    : definition.Order ?? int.MaxValue)
                .ToList();
        }
    }

    public async Task<string> ExecuteAsync(
        string name,
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (Find(name) is not { } tool)
        {
            return context.Fail($"Error: unknown tool '{name}'");
        }

        try
        {
            using var write = tool.Definition.Name is ToolNames.WriteFile or ToolNames.EditFile
                ? context.BeforeFileWrite?.Invoke() : null;
            return await tool.ExecuteAsync(argumentsJson, context, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Отмена хода — не ошибка тулзы: пробрасываем наверх (§16.6).
            throw;
        }
        catch (Exception ex)
        {
            return context.Fail($"Error: {ex.Message}");
        }
    }
}
