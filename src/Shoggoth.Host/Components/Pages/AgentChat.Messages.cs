using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Host.Components.Chat;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using System.IO;
using System.Text;

namespace Shoggoth.Host.Components.Pages;

public partial class AgentChat
{
    private void StartEdit(ChatMessage message)
    {
        editingId = message.Id;
        editContent = message.Content;
        editReasoning = message.Reasoning ?? "";
    }

    private void CancelEdit() => editingId = null;

    private void OnEditReasoningInput(ChangeEventArgs e) => editReasoning = e.Value?.ToString() ?? "";

    private void OnEditContentInput(ChangeEventArgs e) => editContent = e.Value?.ToString() ?? "";

    // — CHAT_STYLE_EDGES (волна 3): цвет пузыря живого стрима —

    /// <summary>Цвет рамки живого пузыря = цвет профиля (санитизированный).</summary>
    private string? LiveAccentStyle =>
        ChatStyle.SanitizeColor(session?.Profile.Color) is { } color
            ? $"border-left-color:{color};"
            : null;

    private void SaveEdit()
    {
        if (session is null || editingId is not { } id)
        {
            return;
        }

        var ok = Supervisor.EditMessage(session.Agent.Id, id, editContent, editReasoning);
        statusText = ok
            ? "Сообщение обновлено"
            : "Не удалось обновить: агент занят или сообщение не найдено";
        editingId = null;
    }

    private void Rollback(ChatMessage message)
    {
        if (session is null)
        {
            return;
        }

        var failure = Supervisor.TruncateAfter(session.Agent.Id, message.Id);
        statusText = failure switch
        {
            TruncateFailure.None => $"Откат выполнен: всё после сообщения #{message.Id} удалено",
            TruncateFailure.AgentBusy => "Откат не выполнен: агент занят (идёт ход)",
            TruncateFailure.AgentNotFound => "Откат не выполнен: агент не найден",
            TruncateFailure.MessageNotFound =>
                "Откат не выполнен: сообщение не найдено (возможно, уже удалено)",
            TruncateFailure.SystemMessage => "Откат не выполнен: system-сообщение",
            _ => "Откат не выполнен",
        };
        editingId = null;
    }

    private async Task Reroll()
    {
        if (session is null)
        {
            return;
        }

        var (_, message) = await Supervisor.RerollLastAsync(session.Agent.Id);
        statusText = message;
    }

    // Статус-точка кнопки-группы: ошибка хода > идёт ход > inbox не пуст.
    private string? GroupDotClass => session is null
        ? null
        : session.LastError is not null ? "dot-err"
        : session.Agent.State == AgentState.Running ? "dot-run"
        : session.Inbox.Count > 0 ? "dot-inbox"
        : null;

    private string GroupDotTitle => session is null
        ? ""
        : session.LastError is not null ? "Ошибка последнего хода"
        : session.Agent.State == AgentState.Running ? "Идёт ход агента"
        : session.Inbox.Count > 0 ? "inbox не пуст: сообщения ждут хода"
        : "";

    private string ChatGroupTitle =>
        "Операции над чатом: копирование в буфер обмена, сохранение в файл, переключение панелей файлов и событий."
        + (GroupDotTitle.Length > 0 ? $" Сейчас: {GroupDotTitle.ToLowerInvariant()}." : "");

    private async Task CopyChatAsync()
    {
        if (session is null)
        {
            return;
        }

        chatMenuOpen = false;
        await Copy(ChatExport.BuildChatText(session.ConversationSnapshot()));
        statusText = "Чат скопирован в буфер обмена";
    }

    private async Task SaveChatAsync()
    {
        if (session is null)
        {
            return;
        }

        chatMenuOpen = false;
        var rawName = $"chat_{session.Agent.Name}_{DateTime.Now:yyyy-MM-dd_HH-mm}.md";
        var name = string.Join("_", rawName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        try
        {
            await JS.InvokeVoidAsync("downloadFile", name, ChatExport.BuildChatText(session.ConversationSnapshot()));
            statusText = $"Чат сохранён: {name}";
        }
        catch (Exception ex)
        {
            statusText = $"Не удалось сохранить чат: {ex.Message}";
        }
    }

    private void OpenFile(string path)
    {
        if (session is null)
        {
            return;
        }

        var (ok, content, error) = Files.Read(session.Agent.Id, path);
        openFileContent = ok ? content : $"Ошибка: {error}";
    }

    private AgentSession? FindSession() =>
        Supervisor.Sessions.FirstOrDefault(s =>
            s.Agent.Id.Value.Equals(AgentId, StringComparison.OrdinalIgnoreCase));

    private void OnChanged() => _ = InvokeAsync(RefreshAsync);
    private void OnEnabledChanged() => InvokeAsync(StateHasChanged);

    /// <summary>
    /// D-20 (волна 4): один InvokeAsync на событие + наблюдаемые исключения —
    /// поздний пришедший после Dispose рендер не должен становиться unobserved
    /// task exception (раньше было два вложенных fire-and-forget вызова).
    /// </summary>
    private async Task RefreshAsync()
    {
        var profiler = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Перерешаем сессию: если агента убили — страница покажет «не найден»,
            // а не мёртвый stale-образ.
            var resolved = FindSession();
            if (!ReferenceEquals(resolved, session))
            {
                // CHAT_VISUALS волна 1: при смене сессии базовая линия анимации —
                // хвост НОВОГО разговора, иначе весь чат анимировался бы при смене.
                _animateBaseline = MaxConversationId(resolved);
            }

            session = resolved;
            if (!TargetCurrent()) _target = null;
            if (session is not null)
            {
                recentEvents = Hub.RecentEvents(session.Agent.Id);

                // Панель памяти открыта — перечитываем слои (компакция могла
                // завершиться фоном: файл layers.json обновился).
                if (memoryOpen)
                {
                    ReloadLayers();
                }
            }

            // CHAT_VISUALS волна 1: автоскролл ушёл на клиент (chatPin в
            // scroll.js) — сервер больше не двигает чат на Hub-событиях.
            StateHasChanged();
        }
        catch (ObjectDisposedException)
        {
            // Компонент уже disposed — событие пришло поздно (гонка с Dispose).
        }
        finally
        {
            NoteRender(profiler);
        }
    }

    /// <summary>
    /// CHAT_VISUALS волна 4: счётчики профайлера — число Hub-событий и время
    /// серверного рендера (last/max). Браузерная сторона (DOM-узлы, longtasks)
    /// приходит из chatProfiler.stats при открытии панели.
    /// </summary>
    private void NoteRender(System.Diagnostics.Stopwatch sw)
    {
        _hubEvents++;
        _lastRenderMs = sw.ElapsedMilliseconds;
        if (_lastRenderMs > _maxRenderMs)
        {
            _maxRenderMs = _lastRenderMs;
        }

        // CHAT_VISUALS волна 4: те же счётчики — в общий сервис, чтобы виджет
        // «Чат» на релсе workspace видел рендеры открытых чатов.
        Profiler.NoteRender(new AgentId(AgentId), _lastRenderMs);
    }

    /// <summary>
    /// Переместить чат вниз (отправка сообщения, фолбэк первой загрузки T-13).
    /// Автоскролл на новые сообщения — на клиенте (chatPin в scroll.js).
    /// </summary>
    private async Task ScrollToBottom()
    {
        try
        {
            await JS.InvokeVoidAsync("scrollToBottom", "chat-log");
        }
        catch
        {
            // элемент ещё не отрендерен — не критично
        }
    }

    /// <summary>
    /// T-13: восстановление позиции скролла при загрузке страницы.
    /// </summary>
    private async Task RestoreScrollPosition()
    {
        try
        {
            var restored = await JS.InvokeAsync<bool>("restoreScrollPosition", "chat-log");
            if (!restored)
            {
                // Если позиция не восстановлена — скроллим вниз (дефолт).
                await ScrollToBottom();
            }
        }
        catch
        {
            // JS может быть ещё не загружен — скроллим вниз.
            await ScrollToBottom();
        }
    }

    /// <summary>
    /// 📎 — единая кнопка вложений ЛЮБОГО типа (мультивыбор, паттерн QP
    /// AttachFiles): картинки-whitelist при отправке уходят multimodal-частью
    /// запроса, прочее — анонсом &lt;attachment&gt; при отправке
    /// (ChatAttachments.PrepareSend). Невалидные по размеру отсеивает
    /// <see cref="AddBrowserFileAsync"/>; MIME на стороне клиента не фильтруем —
    /// сервер (upload-эндпоинт/PrepareSend) всё равно своё.
    /// </summary>
}
