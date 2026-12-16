using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Исход отката от сообщения (хирургия истории). UI показывает точную причину
/// вместо единого «агент занят или system-сообщение» — иначе отказ «сообщение
/// уже удалено» читается как «агент занят» и сбивает с толку.
/// </summary>
public enum TruncateFailure
{
    /// <summary>Откат выполнен.</summary>
    None,

    /// <summary>Агент в ходе (мутация разговора параллельна циклу).</summary>
    AgentBusy,

    /// <summary>Сессия не найдена (агент убит).</summary>
    AgentNotFound,

    /// <summary>Сообщение не найдено (уже удалено откатом/правкой).</summary>
    MessageNotFound,

    /// <summary>System — основание разговора, не удаляется (инвариант QP).</summary>
    SystemMessage,
}

/// <summary>
/// Хирургия истории (QP-паттерны: правка / откат / реролл) — вынесено из
/// AgentSupervisor (аудит, разрез бог-класса). Работает по <see cref="AgentSession"/>:
/// мутации разговора — под <c>ConversationGate</c> сессии (порядок локов:
/// InboxGate → ConversationGate), снимки для персиста — через ConversationSnapshot.
/// Реролл проводит ход колбэком супервайзера (<c>continueTurn</c>) — цикл агента
/// остаётся в супервайзере, здесь только срезка хвоста и запуск.
/// </summary>
public sealed class AgentHistorySurgery
{
    private readonly Func<AgentId, AgentSession?> _findSession;
    private readonly IAgentStore? _store;
    private readonly Func<AgentId, Task<TurnOutcome>> _continueTurn;
    private readonly Action<AgentId>? _historyChanged;

    public AgentHistorySurgery(
        Func<AgentId, AgentSession?> findSession,
        IAgentStore? store,
        Func<AgentId, Task<TurnOutcome>> continueTurn,
        Action<AgentId>? historyChanged = null)
    {
        _findSession = findSession;
        _store = store;
        _continueTurn = continueTurn;
        _historyChanged = historyChanged;
    }

    /// <summary>
    /// Оверрайд усилия размышления сессии (QP: комбо у ввода, write-through).
    /// Null — значение из профиля. Действует со следующего хода.
    /// </summary>
    public void SetReasoningEffort(AgentId agentId, string? effort)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return;
        }

        session.ReasoningEffortOverride = effort;
        _store?.SaveState(SessionRecordMapper.ToRecord(session));
    }

    /// <summary>
    /// Правка сообщения (QP EditMessageWindow): человек правит контент и мысли.
    /// Только когда агент не в ходе (иначе цикл мутирует разговор параллельно).
    /// ID не переиспользуются (§16.16) — правка не трогает структуру.
    /// </summary>
    public bool EditMessage(AgentId agentId, int messageId, string content, string? reasoning)
    {
        var session = _findSession(agentId);
        if (session is null || session.Running)
        {
            return false;
        }

        lock (session.ConversationGate)
        {
            var message = session.Conversation.FirstOrDefault(m => m.Id == messageId);
            if (message is null)
            {
                return false;
            }

            message.Content = content;
            message.Reasoning = string.IsNullOrWhiteSpace(reasoning) ? null : reasoning;
            message.Evidence = null;
            message.OutputReceipt = null;
            message.DurationMs = null;
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());

        // Полный SaveHistory выровнял файл с памятью — счётчик персиста = длина.
        session.HistoryPersistedCount = session.Conversation.Count;

        // История изменилась — оповестить UI: страницы с кэшированным списком
        // сообщений (/workspace) иначе показывают старый разговор до
        // перезагрузки страницы.
        _historyChanged?.Invoke(agentId);
        return true;
    }

    /// <summary>
    /// Откат от сообщения (QP ChatLog.RemoveFrom): удалить сообщение и всё после.
    /// Группа tool_calls не рвётся: если цель — tool-ответ, откат идёт до
    /// assistant-сообщения, чьи вызовы он закрывает (иначе в разговоре остались
    /// висячие tool_calls — сервер отклонит). System не удаляется. ID счётчик
    /// не откатывается (§16.16: ID не переиспользуются).
    /// </summary>
    /// <returns><see cref="TruncateFailure.None"/> при успехе; иначе точная причина отказа.</returns>
    public TruncateFailure TruncateFrom(AgentId agentId, int messageId)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return TruncateFailure.AgentNotFound;
        }

        if (session.Running)
        {
            return TruncateFailure.AgentBusy;
        }

        lock (session.ConversationGate)
        {
            var index = session.Conversation.FindIndex(m => m.Id == messageId);
            if (index < 0)
            {
                return TruncateFailure.MessageNotFound;
            }

            // Хвост не может начинаться с tool-ответа — поднимаемся к владельцу
            // группы вызовов.
            while (index > 0 && session.Conversation[index].Role == ChatRole.Tool)
            {
                index--;
            }

            // System — основание разговора, не удаляется (инвариант QP ChatLog).
            if (index == 0 && session.Conversation[0].Role == ChatRole.System)
            {
                return TruncateFailure.SystemMessage;
            }

            session.Conversation.RemoveRange(index, session.Conversation.Count - index);
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());

        // Полный SaveHistory выровнял файл с памятью (длина уменьшилась) —
        // счётчик персиста синхронизирован.
        session.HistoryPersistedCount = session.Conversation.Count;

        // Откат изменил историю — оповестить UI (иначе кэш сообщений на
        // страницах остаётся старым до перезагрузки; см. EditMessage).
        _historyChanged?.Invoke(agentId);
        return TruncateFailure.None;
    }

    /// <summary>
    /// Откат ДО сообщения (кнопка «откат»): удалить всё, что строго после
    /// сообщения, — само сообщение остаётся последним. Группа tool_calls не
    /// рвётся: assistant-сообщение с вызовами живёт только вместе со своими
    /// tool-результатами (иначе в разговоре останутся висячие tool_calls —
    /// сервер отклонит), удаляется всё после группы. System не удаляется.
    /// ID счётчик не откатывается (§16.16: ID не переиспользуются).
    /// Отличие от <see cref="TruncateFrom"/>: тот удаляет сообщение ВКЛЮЧИТЕЛЬНО
    /// (нужен рероллу), этот — сохраняет цель и режет только хвост.
    /// </summary>
    /// <returns><see cref="TruncateFailure.None"/> при успехе; иначе точная причина отказа.</returns>
    public TruncateFailure TruncateAfter(AgentId agentId, int messageId)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return TruncateFailure.AgentNotFound;
        }

        if (session.Running)
        {
            return TruncateFailure.AgentBusy;
        }

        lock (session.ConversationGate)
        {
            var index = session.Conversation.FindIndex(m => m.Id == messageId);
            if (index < 0)
            {
                return TruncateFailure.MessageNotFound;
            }

            // System — основание разговора, не удаляется (инвариант QP ChatLog).
            if (session.Conversation[index].Role == ChatRole.System)
            {
                return TruncateFailure.SystemMessage;
            }

            // Точка отреза: всё строго после неё удаляется. Tool-группа не рвётся.
            var cut = index + 1;
            var target = session.Conversation[index];
            if (target.Role == ChatRole.Tool)
            {
                // Цель — tool-ответ: сохраняем весь смежный блок tool-ответов
                // (владельца вызовов и соседние результаты группы резать нельзя).
                var end = index;
                while (end + 1 < session.Conversation.Count
                       && session.Conversation[end + 1].Role == ChatRole.Tool)
                {
                    end++;
                }

                cut = end + 1;
            }
            else if (target.Role == ChatRole.Assistant && target.ToolCalls.Count > 0)
            {
                // Assistant с вызовами живёт только со своими результатами.
                while (cut < session.Conversation.Count
                       && session.Conversation[cut].Role == ChatRole.Tool)
                {
                    cut++;
                }
            }

            if (cut >= session.Conversation.Count)
            {
                // Удалять нечего — сообщение (вместе с группой) уже последнее.
                return TruncateFailure.None;
            }

            session.Conversation.RemoveRange(cut, session.Conversation.Count - cut);
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());

        // Полный SaveHistory выровнял файл с памятью (длина уменьшилась) —
        // счётчик персиста синхронизирован.
        session.HistoryPersistedCount = session.Conversation.Count;

        // Откат изменил историю — оповестить UI (иначе кэш сообщений на
        // страницах остаётся старым до перезагрузки; см. EditMessage).
        _historyChanged?.Invoke(agentId);
        return TruncateFailure.None;
    }

    /// <summary>
    /// Реролл последнего assistant-сообщения (QP: rollback + regenerate):
    /// срезать его (и всё после) и провести ход по текущему разговору.
    /// </summary>
    public async Task<(bool Ok, string Message)> RerollLastAsync(AgentId agentId)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return (false, "Агент не найден");
        }

        if (session.Running)
        {
            return (false, "Агент занят: реролл возможен в простое");
        }

        int targetId;
        int removedCount;
        lock (session.ConversationGate)
        {
            var index = -1;
            for (var i = session.Conversation.Count - 1; i >= 0; i--)
            {
                if (session.Conversation[i].Role == ChatRole.Assistant)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                return (false, "Нет assistant-сообщения для реролла");
            }

            targetId = session.Conversation[index].Id;
            removedCount = session.Conversation.Count - index;
        }

        if (TruncateFrom(agentId, targetId) != TruncateFailure.None)
        {
            return (false, "Откат не выполнен: агент занят или сообщение не найдено");
        }

        var outcome = await _continueTurn(agentId);
        if (outcome.Error is not null)
        {
            return (false, $"Реролл: ход завершился ошибкой: {outcome.Error}");
        }

        // Честность: если после ответа человек успел написать сообщение,
        // оно срезается вместе с ответом — статус должен это говорить.
        return removedCount > 1
            ? (true,
                $"Реролл выполнен: срезано {removedCount} сообщений (ответ и всё после него), сгенерировано заново")
            : (true, "Реролл выполнен: сообщение сгенерировано заново");
    }
}
