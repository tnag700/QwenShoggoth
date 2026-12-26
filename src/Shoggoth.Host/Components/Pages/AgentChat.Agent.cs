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
    private void CancelTurn()
    {
        if (session is not null)
        {
            Supervisor.CancelTurn(session.Agent.Id);
        }
    }

    // — Приоритеты серверов чата (CHAT_SLOTS + SERVER_PREFERENCE) —

    /// <summary>Быстрый контроль: выбор одного = оверрайд, пусто = наследовать профиль.</summary>
    private void OnServerPreferenceChanged(IReadOnlyList<string> ids)
    {
        if (session is null)
        {
            return;
        }

        serverMenuOpen = false;
        try
        {
            // Мягкость сохраняем: быстрый Single-пикер меняет только список,
            // а не режим (пустой список флаг сам сбрасывает SetServerPreference).
            Supervisor.SetServerPreference(session.Agent.Id, ids.Count == 0 ? null : ids,
                session.Agent.SoftServerPreference);
        }
        catch (InvalidOperationException)
        {
            // Endpoint удалён/выключен (SERVER_TOGGLE) между рендером и выбором —
            // игнор: перерисовка покажет актуальный список (тот же guard, что был
            // у старого <select> пиннинга).
        }
    }

    private void ForgetServer(string serverId) => ServerRefs.Forget(serverId);

    /// <summary>
    /// «Продолжить» (▶) доступна, когда разговор непуст, последнее сообщение —
    /// не system и ход не идёт (QP CanContinue, MessageCommandsViewModel.cs:259-260).
    /// </summary>
    private bool CanContinue => session is { } s
        && s.Agent.State != AgentState.Running
        && s.ConversationSnapshot() is { Count: > 0 } conv
        && conv[^1].Role != ChatRole.System;

    private async Task ContinueAsync()
    {
        if (session is null)
        {
            return;
        }

        var id = session.Agent.Id;

        // Агент мог быть убит между рендером и кликом (волна 2, P3-23).
        if (Supervisor.FindSession(id) is null)
        {
            return;
        }

        try
        {
            await Supervisor.ContinueTurnAsync(id);
        }
        catch (InvalidOperationException)
        {
            // Убит между проверкой и вызовом — тихо (состояние покажет страница).
        }
    }

    private Task Copy(string text) =>
        JS.InvokeVoidAsync("copyToClipboard", text).AsTask();

    private bool _sendInFlight;

    public void Dispose()
    {
        Hub.Changed -= OnChanged;
        Slots.EnabledChanged -= OnEnabledChanged;
        _selfRef?.Dispose();

        // COMPOSER_STATE: выгрести драфт на сервер при уходе со страницы
        // (источник истины). БЕЗУСЛОВНО: SaveDraft чистит файл при пустом тексте —
        // очищенное поле не должно воскресить старый драфт. Проект уже удалён
        // (Active == null) — некуда писать, не сохраняем (Proj бросил бы).
        if (Projects.Active is not null)
        {
            Drafts.SaveDraft(AgentId, draft);
        }
    }
}
