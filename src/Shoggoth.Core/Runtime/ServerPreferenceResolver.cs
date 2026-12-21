using Shoggoth.Core.Agents;
using Shoggoth.Core.Slots;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Разрешение серверных предпочтений (SERVER_PREFERENCE), вынесено из
/// <see cref="AgentSupervisor"/> (CONSOLIDATION, фронт AgentSupervisor).
/// Чистая логика над тремя уровнями «нода → профиль → глобал → авто»:
/// ни состояния супервайзера, ни I/O — только входные списки и флаги.
/// Поведение зафиксировано characterization-тестами
/// (<c>AgentSupervisorCharacterizationTests</c>) до выноса.
/// </summary>
public static class ServerPreferenceResolver
{
    /// <summary>
    /// Нормализация + миграция легаси-пина (SERVER_PREFERENCE): список null
    /// («serverPreference»: null в ручном JSON / шаблоне воркфлоу) — это
    /// «авто»; одиночный serverId старого профиля/шаблона становится списком
    /// из одного элемента, иначе пин молча игнорировался бы (резолв читает
    /// только ServerPreference). Единая точка для ProfileLoader,
    /// WorkflowService.ApplyAsync и SyncProfiles (иначе профиль с null-списком
    /// пережил бы «перезагрузить с диска» и уронил Forget/переименование).
    /// </summary>
    public static void NormalizeProfile(AgentProfile profile)
    {
        if (profile.ServerPreference is null)
        {
            profile.ServerPreference = [];
        }

        if (profile.ServerId is { } legacy && profile.ServerPreference.Count == 0)
        {
            profile.ServerPreference = [legacy];
            profile.ServerId = null;
        }
    }

    /// <summary>
    /// Валидация списка приоритетов серверов (SERVER_PREFERENCE): каждый Id
    /// должен существовать в конфигурации и быть включён (выключенный сервер
    /// в списке — тихий пропуск на каждом ходе). Пустой/null — ок (авто).
    /// </summary>
    public static void Validate(
        IReadOnlyList<ServerEndpoint> endpoints,
        IReadOnlyList<string>? preference)
    {
        if (preference is null)
        {
            return;
        }

        foreach (var serverId in preference)
        {
            var endpoint = endpoints.FirstOrDefault(e => e.Id == serverId);
            if (endpoint is null)
            {
                throw new InvalidOperationException(
                    $"Endpoint '{serverId}' не найден в конфигурации серверов");
            }

            if (!endpoint.Enabled)
            {
                throw new InvalidOperationException(
                    $"Endpoint '{serverId}' выключен — включите его в настройках серверов");
            }
        }
    }

    /// <summary>Порядок и разрешение на выход за пределы списка берём из одного снимка.</summary>
    public static ServerSelection Resolve(Agent agent, AgentProfile profile, ServerPreferenceOptions global)
        => global.Resolve(agent.ServerPreference, agent.SoftServerPreference,
            profile.ServerPreference, profile.SoftServerPreference);

    public static IReadOnlyList<string>? Effective(Agent agent, AgentProfile profile, ServerPreferenceOptions global)
        => Resolve(agent, profile, global).Listed;

    public static bool IsSoft(Agent agent, AgentProfile profile, ServerPreferenceOptions global)
        => Resolve(agent, profile, global).ExpandList;
}
