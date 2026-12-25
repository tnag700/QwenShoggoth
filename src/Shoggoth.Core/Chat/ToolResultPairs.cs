namespace Shoggoth.Core.Chat;

/// <summary>Общий обход для диагностики и скриптов. Читать живой список под ConversationGate.</summary>
internal static class ToolResultPairs
{
    // У результата позиция 1..N. В разных пакетах и даже внутри одного пакета
    // call_id может повторяться. После разрыва связь восстанавливает только новый ответ.
    internal static IEnumerable<(ChatMessage Message, ChatMessage? Assistant, int Position)> Enumerate(
        IReadOnlyList<ChatMessage> messages, int start)
    {
        ChatMessage? assistant = null;
        var position = 0;
        for (var i = start; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != ChatRole.Tool)
            {
                assistant = message.Role == ChatRole.Assistant ? message : null;
                position = 0;
            }
            else
            {
                position++;
                if (assistant?.ToolCalls is not { } calls || position > calls.Count ||
                    calls[position - 1] is not { } call || string.IsNullOrEmpty(call.Id) ||
                    call.Id != message.ToolCallId)
                {
                    assistant = null;
                }
            }

            yield return (message, assistant, position);
        }
    }
}
