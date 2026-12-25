using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Политика доступа тулз к профилям (DESIGN.md §16.14, ROLE_TOOL_ACCESS §1/§3):
/// DeniedTools — чёрный список (применяется ПЕРЕД белым), AllowedTools — белый
/// список, stance (<see cref="AgentProfile.EffectiveStance"/>) — дефолт для тулз без
/// явного override. Терминальные тулзы — примитивы коммуникации: AllowedTools и stance
/// их не фильтруют. Учитываются роль и DeniedTools.
/// </summary>
public static class ToolPolicy
{
    /// <summary>
    /// Эффективный доступ: DeniedTools → запрет; AllowedTools → разрешение; иначе
    /// stance. Legacy-профили (ToolStance=null) выводят stance из AllowedTools, поэтому
    /// поведение старой модели (пустой белый = все, непустой = только listed) сохранено.
    /// </summary>
    public static bool IsRegistryAllowed(AgentProfile profile, string toolName)
    {
        if (profile.DeniedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (profile.AllowedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return profile.EffectiveStance == ToolStance.Allow;
    }

    /// <summary>Ограничение роли, которое нельзя снять настройками профиля.</summary>
    public static bool SupportsTerminal(AgentProfile profile, string toolName) =>
        toolName != ToolNames.YieldUntilMessage || profile.EffectiveRole is AgentRole.Manager or AgentRole.Director;

    /// <summary>
    /// Разрешена ли терминальная тулза профилю. Stance НЕ применяется: терминальные
    /// тулзы учитывают DeniedTools. Тихое ожидание доступно только руководителям.
    /// </summary>
    public static bool IsTerminalAllowed(AgentProfile profile, string toolName) =>
        SupportsTerminal(profile, toolName)
        && !profile.DeniedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Переключение эффективного доступа тулзы (ROLE_TOOL_ACCESS §1): сетка — «умный
    /// вид» над stance+overrides, а не третий источник правды. Тулза не оказывается в
    /// обоих списках; override добавляется только когда stance не даёт нужного состояния
    /// по умолчанию (иначе список засоряется избыточными записями).
    /// </summary>
    public static void SetAllowed(AgentProfile profile, string toolName, bool allowed)
    {
        // Материализуем производный stance (легаси: Stance=null выводится из
        // AllowedTools) ДО мутации списков: иначе снятие последней разрешённой
        // тулзы переключает производный stance с Deny на Allow, и переключение
        // «двигает» не только нажатую ячейку, а все остальные.
        profile.Stance ??= profile.EffectiveStance;

        if (allowed)
        {
            RemoveIgnoreCase(profile.DeniedTools, toolName);
            if (profile.Stance == ToolStance.Deny)
            {
                AddIfMissingIgnoreCase(profile.AllowedTools, toolName);
            }
        }
        else
        {
            RemoveIgnoreCase(profile.AllowedTools, toolName);
            if (profile.Stance == ToolStance.Allow)
            {
                AddIfMissingIgnoreCase(profile.DeniedTools, toolName);
            }
        }
    }

    /// <summary>[✓ все]: stance=Allow + очистка overrides — все тулзы доступны.</summary>
    public static void AllowAll(AgentProfile profile)
    {
        profile.Stance = ToolStance.Allow;
        profile.AllowedTools.Clear();
        profile.DeniedTools.Clear();
    }

    /// <summary>[✗ все]: stance=Deny + очистка overrides — все реестровые тулзы запрещены
    /// (терминальные остаются: stance на них не действует).</summary>
    public static void DenyAll(AgentProfile profile)
    {
        profile.Stance = ToolStance.Deny;
        profile.AllowedTools.Clear();
        profile.DeniedTools.Clear();
    }

    // ── Baseline: «сброс к дефолтам» (ROLE_TOOL_ACCESS) ────────────────────

    /// <summary>Снять снапшот текущего tool-доступа как baseline.</summary>
    public static ToolAccessBaseline CaptureBaseline(AgentProfile profile) => new()
    {
        Stance = profile.Stance,
        AllowedTools = [.. profile.AllowedTools],
        DeniedTools = [.. profile.DeniedTools],
    };

    /// <summary>Восстановить tool-доступ из baseline.</summary>
    public static void ApplyBaseline(AgentProfile profile, ToolAccessBaseline baseline)
    {
        profile.Stance = baseline.Stance;
        profile.AllowedTools = [.. baseline.AllowedTools];
        profile.DeniedTools = [.. baseline.DeniedTools];
    }

    /// <summary>
    /// Сброс tool-доступа к baseline. Если baseline нет (легаси-профиль) — фолбэк на
    /// текущий доступ директора (решение владельца 2026-12-12). Baseline при этом НЕ
    /// выставляется: фолбэк — поведение сброса, а не «сохранить дефолты».
    /// </summary>
    public static void ResetToBaseline(AgentProfile profile, AgentProfile? director)
    {
        if (profile.ToolBaseline is { } baseline)
        {
            ApplyBaseline(profile, baseline);
        }
        else if (director is not null)
        {
            profile.Stance = director.Stance;
            profile.AllowedTools = [.. director.AllowedTools];
            profile.DeniedTools = [.. director.DeniedTools];
        }
    }

    private static void RemoveIgnoreCase(List<string> list, string item) =>
        list.RemoveAll(x => string.Equals(x, item, StringComparison.OrdinalIgnoreCase));

    private static void AddIfMissingIgnoreCase(List<string> list, string item)
    {
        if (!list.Any(x => string.Equals(x, item, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(item);
        }
    }
}