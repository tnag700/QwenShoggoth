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
    private void OnDraftInput(string? value)
    {
        draft = value ?? "";

        var now = DateTime.UtcNow;
        if (now - _lastDraftSave < DraftSaveInterval)
        {
            return;
        }

        _lastDraftSave = now;
        Drafts.SaveDraft(AgentId, draft);
    }

    private void ToggleChatMenu() => chatMenuOpen = !chatMenuOpen;

    private void CloseChatMenu() => chatMenuOpen = false;

    /// <summary>
    /// Замок скролла чата: 🔒 — клиентский pin-скролл (chatPin) тянет чат к
    /// концу на рост контента, пока пользователь у низа; 🔓 — свободный скролл.
    /// Состояние персистится per-agent.
    /// </summary>
    private async Task ToggleChatLock()
    {
        chatLocked = !chatLocked;
        try
        {
            await JS.InvokeVoidAsync("setItem", LockKey, chatLocked ? "1" : "0");
            await JS.InvokeVoidAsync("chatPin.setFollow", "chat-log", chatLocked);
        }
        catch
        {
            // localStorage недоступен — состояние живёт до перезагрузки
        }
    }

    private string ChatLockTitle => chatLocked
        ? "Замок закрыт: чат перемещается вниз на каждом новом сообщении. Кликни, чтобы открыть (свободный скролл)."
        : "Замок открыт: свободный скролл, новые сообщения чат не тянут вниз. Кликни, чтобы закрыть (перемещение на новое сообщение).";

    /// <summary>
    /// HIDE_TOOLS: тоггл «скрыть сообщения с инструментами» у поля ввода.
    /// Пишет весь объект UiPrefs обратно (тот же ключ, что у Settings и
    /// /workspace) — остальные настройки (подписи, анимации, стикер) не
    /// затираются. Фильтр истории действует и на этот чат, и на ноды
    /// /workspace; живой статус тулза скрыт только в этом чате (в ноде он
    /// всегда виден).
    /// </summary>
    private async Task ToggleHideTools()
    {
        _prefs.HideToolMessages = !_prefs.HideToolMessages;
        try
        {
            await JS.InvokeVoidAsync("setItem", UiPrefs.StorageKey, UiPrefs.Serialize(_prefs));
        }
        catch
        {
            // localStorage недоступен — состояние живёт до перезагрузки
        }
    }

    private string HideToolsTitle => hideToolMessages
        ? "Tool-вызовы, результаты тулзов и живой статус скрыты — виден только диалог. Кликни, чтобы показать инструменты."
        : "Скрыть tool-вызовы, результаты тулзов и живой статус — останется только диалог (что отправил / финальный ответ).";

    private async Task OnFileSelected(InputFileChangeEventArgs e)
    {
        if (session is null)
        {
            return;
        }

        var limit = Multimodal.MaxFilesPerPick;
        IReadOnlyList<IBrowserFile> files;
        if (limit < 0)
        {
            // -1 = без лимита: int.MaxValue никогда не сработает как «слишком много».
            files = e.GetMultipleFiles(int.MaxValue);
        }
        else
        {
            try
            {
                files = e.GetMultipleFiles(limit);
            }
            catch (InvalidOperationException)
            {
                statusText = $"Слишком много файлов за раз (лимит {limit})";
                return;
            }
        }

        // #101: блокируем отправку на время обработки пакета (чтение стрима +
        // запись на диск); owner-гард — смена агента посреди пакета прекращает
        // остаток. Счётчик разряжаем в finally с ЗАХВАЧЕННЫМ agentId: при смене
        // агента гард в OnUploadState отсеет устаревший сигнал (его и так сбросит
        // ReloadComposer), а при «агента убили, id тот же» — разрядит, иначе
        // uploads останется >0 и отправка зависнет навсегда.
        var owner = session;
        var agentId = AgentId;
        OnUploadState(agentId, true, null);
        try
        {
            foreach (var file in files)
            {
                await AddBrowserFileAsync(file);
                if (session != owner) return;
            }
        }
        finally
        {
            OnUploadState(agentId, false, null);
        }
    }

    /// <summary>Подсказка лимита мультивыбора для title 📎 (-1 = без лимита).</summary>
    private string AttachLimitHint => Multimodal.MaxFilesPerPick < 0
        ? "без лимита"
        : $"до {Multimodal.MaxFilesPerPick} за раз";

    /// <summary>
    /// Прочитать выбранный файл и положить в вложения (общий путь 📎/Ctrl+V;
    /// MIME не фильтруем — сервер различает multimodal/attachment при отправке).
    /// Ошибки — в statusText, ход не роняем.
    /// </summary>
    private async Task AddBrowserFileAsync(IBrowserFile file)
    {
        if (file.Size > Multimodal.MaxUploadBytes)
        {
            statusText = $"Файл крупнее лимита ({Multimodal.MaxUploadBytes / 1024 / 1024} МБ): {file.Name}";
            return;
        }

        // #101: смена агента во время чтения стрима — не докладываем файл в
        // композер, который уже не активен (остаток пакета прекратит OnFileSelected).
        var owner = session;
        try
        {
            await using var ms = new MemoryStream();
            await file.OpenReadStream(Multimodal.MaxUploadBytes).CopyToAsync(ms);
            if (session != owner) return;
            TryAddAttachment(file.Name, file.ContentType, ms.ToArray());
        }
        catch (Exception ex)
        {
            statusText = $"Не удалось прикрепить {file.Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// Положить байты в uploads/ и добавить чип неотправленных вложений
    /// (общее ядро — <see cref="ChatAttachments.NewAttachment"/>: имя/MIME-
    /// фолбэки там же). Картинка (whitelist) при отправке уйдёт multimodal-
    /// частью запроса; прочее — анонсом &lt;attachment path&gt; в тексте.
    /// </summary>
    private bool TryAddAttachment(string fileName, string mime, byte[] bytes)
    {
        if (session is null)
        {
            return false;
        }

        if (bytes.LongLength > Multimodal.MaxUploadBytes)
        {
            statusText = $"Файл крупнее лимита ({Multimodal.MaxUploadBytes / 1024 / 1024} МБ)";
            return false;
        }

        try
        {
            // AgentId (route-параметр) — чат, в котором юзер СЕЙЧАС. session.Agent.Id.Value
            // может отставать при переключении (перерешается лишь на Hub-событии), и
            // тогда файл лёг бы в uploads/ другого агента, а манифест — под AgentId.
            pendingAttachments.Add(ChatAttachments.NewAttachment(
                Store, AgentId, fileName, mime, bytes));
            Drafts.SavePending(AgentId, pendingAttachments);
            statusText = "";
            return true;
        }
        catch (Exception ex)
        {
            statusText = $"Не удалось прикрепить: {ex.Message}";
            return false;
        }
    }

    private void RemoveAttachment(ChatAttachment att)
    {
        pendingAttachments.Remove(att);
        // DropPending удаляет и файл из uploads/, и строку манифеста: файл ещё не
        // отправлен (не в истории) — иначе осиротеет в uploads/ навсегда.
        Drafts.DropPending(AgentId, att);
    }

    /// <summary>
    /// MULTIMODAL: Ctrl+V — привязать paste-обработчик (chatPaste.attach,
    /// scroll.js) к полю ввода. Blazor-события не несут буфер обмена, поэтому
    /// файл перехватывает JS, грузит его на сервер и зовёт OnUploadedFile
    /// (метаданные). Привязка идемпотентна: на том же элементе
    /// (ElementReference равен) — no-op; пересозданный элемент вешается заново.
    /// </summary>
    private async Task AttachPasteAsync()
    {
        // Поле ввода рендерится только при найденной сессии; без неё
        // _pasteInput — устаревшая ссылка, трогать нечего.
        if (session is null || _pasteInput.Equals(_pasteAttachedTo))
        {
            return;
        }

        _pasteAttachedTo = _pasteInput;
        _selfRef ??= DotNetObjectReference.Create(this);
        try
        {
            await JS.InvokeVoidAsync("chatPaste.attach", _pasteInput, _selfRef);
        }
        catch
        {
            // JS недоступен — Ctrl+V не сработает, страница жива.
        }
    }

    /// <summary>
    /// MULTIMODAL: Ctrl+V — файл/картинка из буфера обмена. Байты уже сохранены
    /// сервером (JS грузит их multipart-запросом в uploads/, фикс падения на
    /// больших скриншотах: base64 через SignalR ронял цикл) — сюда приходят
    /// только метаданные. Картинка (whitelist) станет multimodal-вложением;
    /// прочее — анонсируемым файлом (&lt;attachment&gt; при отправке, агент
    /// читает read_file'ом). Вызывается из JS, перерисовка явная
    /// (паттерн RailPanel.OnRailReorder).
    /// </summary>
    [JSInvokable]
    public void OnUploadedFile(string path, string mime, long size, string fileName)
    {
        if (session is null)
        {
            return;
        }

        var att = ChatAttachments.NewAttachmentFromSaved(fileName, mime, path, size);

        // Путь кодирует целевого агента (agents/<id>/uploads/<file>). Если юзер
        // переключил агента во время загрузки, файл принадлежит агенту из пути, а
        // не текущему AgentId — кладём в его манифест, не в текущий (иначе: битое
        // превью + cross-agent ссылка при отправке).
        var targetAgent = AgentFromUploadPath(path);
        if (targetAgent is not null &&
            !string.Equals(targetAgent, AgentId, StringComparison.OrdinalIgnoreCase))
        {
            var other = Drafts.LoadPending(targetAgent);
            other.Add(att);
            Drafts.SavePending(targetAgent, other);
            return;
        }

        pendingAttachments.Add(att);
        Drafts.SavePending(AgentId, pendingAttachments);
        statusText = "";
        StateHasChanged();
    }

    /// <summary>Id агента из пути загрузки (agents/&lt;id&gt;/uploads/&lt;file&gt;); null — структура не та.</summary>
    private static string? AgentFromUploadPath(string path)
    {
        var parts = path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 4 &&
               parts[0].Equals("agents", StringComparison.OrdinalIgnoreCase) &&
               parts[2].Equals("uploads", StringComparison.OrdinalIgnoreCase)
            ? parts[1]
            : null;
    }

    /// <summary>
    /// Состояние загрузки вложений (#101): JS сигналит о старте/финише пакета
    /// paste/drag&drop. Счётчик (не булево) корректен при перекрывающихся
    /// пакетах; >0 блокирует отправку (SendDisabled) и рисует спиннер.
    /// agentId — гард от устаревшего сигнала ПРЕДЫДУЩЕГО агента (экземпляр
    /// компонента переиспользуется при смене; сброс — в ReloadComposer).
    /// Вызывается из JS (scroll.js uploadFilesToComposer).
    /// </summary>
    [JSInvokable]
    public void OnUploadState(string agentId, bool started, string? error)
    {
        if (!string.Equals(agentId, AgentId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        uploads = Math.Max(0, uploads + (started ? 1 : -1));
        if (error is not null)
        {
            statusText = error;
        }
        StateHasChanged();
    }

    // Подсказка «png/jpeg/gif/webp» в title — из whitelist конфига
    // (Multimodal.AllowedMimeTypes), чтобы UI не расходился с серверным
    // разделением при отправке: whitelist-MIME → image-часть запроса,
    // прочее → <attachment> в тексте (ChatAttachments.PrepareSend).
    private string AllowedMimeHint => string.Join(
        '/', Multimodal.AllowedMimeTypes.Select(m => m.Contains('/') ? m[(m.IndexOf('/') + 1)..] : m));

    private async Task Send()
    {
        // #101: отправка гасится только на время загрузки вложений (uploads > 0)
        // — иначе текст уходит без файла, а файл прилетает в уже очищенное поле.
        // На генерации (Running) отправка РАЗРЕШЕНА: сообщение падает в inbox и
        // обрабатывается следующим ходом (очередь, DIRECTOR_PROTOCOL §3) — юзер
        // не обязан прерывать ход, чтобы донести мысль.
        if (SendDisabled)
        {
            return;
        }

        // MULTIMODAL (волна 2): отправить можно и без текста, если есть вложения.
        if (session is null
            || (string.IsNullOrWhiteSpace(draft) && pendingAttachments.Count == 0))
        {
            return;
        }

        // Агент мог быть убит между рендером и кликом (волна 2, P3-23).
        if (Supervisor.FindSession(session.Agent.Id) is null)
        {
            return;
        }

        // Вложения уходят в inbox ссылками (path/mime/size), не base64.
        // Картинки-whitelist — multimodal-частью запроса; файлы прочего типа
        // — анонсом <attachment path> в ТЕКСТЕ (ChatAttachments, паттерн QP
        // SendNowAsync: агент читает read_file'ом, MessageView рендерит
        // только картинки).
        var (text, images) = ChatAttachments.PrepareSend(
            draft, pendingAttachments, Store, session.Agent.Id.Value, Multimodal);

        // Ход уже идёт? Фиксируем ДО отправки: сообщение встанет в очередь —
        // его подхватят при ближайшей возможности (mid-turn инъекция: сливается
        // в разговор на границе итераций; если ход уже на финальной генерации —
        // следующим ходом). Статус — честный фидбек: иначе юзер видит
        // очищенный драфт, но пустой чат, и решает, что сообщение не ушло.
        var queuedBehindTurn = session.Running;

        Supervisor.Send(
            session.Agent.Id,
            text,
            "human",
            attachments: images.Count > 0 ? images : null);
        draft = "";
        pendingAttachments.Clear();
        _lastDraftSave = DateTime.UtcNow;

        if (queuedBehindTurn)
        {
            statusText = "Сообщение в очереди — агент подхватит его при ближайшей возможности.";
        }

        // COMPOSER_STATE: отправленное — не драфт, чистим серверное хранение.
        Drafts.ClearDraft(AgentId);
        Drafts.ClearPending(AgentId);

        // Драфт очищен — пересчитаем высоту поля после рендера. Blazor ставит
        // value="" программно, БЕЗ события `input`, поэтому autoGrow сам не
        // запустится и очищенное поле осталось бы распухшим на прежней высоте.
        _autoGrowPending = true;

        // Открыть конец чата принудительно (QP: отправка → force-скролл,
        // независимо от замка).
        try
        {
            await JS.InvokeVoidAsync("scrollToBottom", "chat-log");
        }
        catch
        {
            // best-effort
        }
    }

    private async Task OnKeyDown(KeyboardEventArgs e)
    {
        // Enter — отправить; Shift+Enter — перенос строки (textarea многострочный).
        // #101: !e.Repeat — автоповтор зажатой Enter не дублирует отправку.
        // _sendInFlight: двойной Enter до ре-рендера (Send() асинхронен, draft
        // очищается только после await Supervisor.Send) не должен продублировать
        // отправку — второй Enter попадает в этот гард, пока первый в полёте.
        // try/finally (не ContinueWith): сброс гарантирован и при исключении,
        // а не зависит от SynchronizationContext в точке вызова.
        if (e.Key == "Enter" && !e.ShiftKey && !e.Repeat && !_sendInFlight)
        {
            _sendInFlight = true;
            try
            {
                await Send();
            }
            finally
            {
                _sendInFlight = false;
            }
        }
    }

}
