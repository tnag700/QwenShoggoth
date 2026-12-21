using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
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

namespace Shoggoth.Host.Components.Pages;

public partial class Agents
{
    private readonly Dictionary<string, ChatComposer?> _composers = [];

    private void OnComposerStatusText(string id, string? text) => Ui(id).StatusText = text ?? "";

    private void OnComposerSend(AgentSession session, (string Text, IReadOnlyList<ChatAttachment> Attachments) payload)
    {
        var key = session.Agent.Id.Value;
        if (Ui(key).Uploads > 0)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
        {
            return;
        }
        if (Supervisor.FindSession(session.Agent.Id) is not { } target || Supervisor.SelectionFor(target).Blocked)
        {
            return;
        }
        var (message, images) = ChatAttachments.PrepareSend(payload.Text, payload.Attachments, Store, key, Multimodal);
        Supervisor.Send(session.Agent.Id, message, "human", attachments: images.Count > 0 ? images : null);
        if (_composers.TryGetValue(key, out var composer) && composer is not null)
        {
            _ = composer.ClearAfterSend();
        }
    }

    private Task SendButton(string id) => _composers.TryGetValue(id, out var composer) && composer is not null
        ? composer.SendNow()
        : Task.CompletedTask;

    [JSInvokable]
    public void OnUploadedFileForAgent(string agentId, string path, string mime, long size, string fileName)
    {
        if (_composers.TryGetValue(agentId, out var composer) && composer is not null)
        {
            composer.AddUploadedFile(path, mime, size, fileName);
        }
    }

    [JSInvokable]
    public void OnUploadState(string agentId, bool started, string? error)
    {
        if (_composers.TryGetValue(agentId, out var composer) && composer is not null)
        {
            composer.NotifyUploadState(started, error);
        }
    }

    private void CancelTurn(AgentId id) => Supervisor.CancelTurn(id);

    private void TogglePin(string id)
    {
        if (!pinned.Remove(id))
        {
            pinned.Add(id);
        }

        _ = SavePins();
    }

    private void ToggleCollapse(string id)
    {
        if (!collapsed.Remove(id))
        {
            collapsed.Add(id);
        }
    }

    private void ToggleFocus(string id) =>
        focused = focused == id ? null : id;

    private async Task SavePins()
    {
        try
        {
            await JS.InvokeVoidAsync("setStoredSet", PinStorageKey, pinned.ToArray());
        }
        catch
        {
            // localStorage недоступен — не критично
        }
    }

    private void OnPriorityChange(ChangeEventArgs e, AgentSession session)
    {
        if (int.TryParse(e.Value?.ToString(), out var priority))
        {
            Supervisor.SetSlotPriority(session.Agent.Id, priority);
        }
    }

}
