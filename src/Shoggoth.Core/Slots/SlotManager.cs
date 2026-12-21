using System.Diagnostics;
using System.Runtime.CompilerServices;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Slots;

/// <summary>
/// Менеджер слотов (DESIGN.md §5.2): выбор endpoint'а по пиннингу/приоритету/
/// доступности, пассивное здоровье (успех/отказ), fallback при упавшем пиннутом
/// сервере. Слоты перемещаются между агентами — модель аренды, не жёсткой привязки.
/// Возвращаемый клиент репортит здоровье обратно в менеджер.
/// </summary>
public sealed partial class SlotManager
{
    public ModelProfiles ModelProfiles { get; }
    public event Action? EnabledChanged;

    private readonly List<ServerEndpoint> _endpoints;
    private readonly Dictionary<string, EndpointHealth> _health;
    private readonly Dictionary<string, PriorityGate> _gates;

    /// <summary>
    /// Фабрика LLM-клиента по endpoint'у (не только по BaseUrl: клиенту нужны
    /// ApiKey и прочие поля конфигурации). Кэширование клиентов — забота хоста.
    /// </summary>
    private readonly Func<ServerEndpoint, ILlmClient> _clientFactory;
    private readonly Action<string>? _onClientEvict;
    private readonly object _gate = new();

    /// <summary>Cooldown, по истечении Down endpoint'а пробуют снова (half-open).</summary>
    public TimeSpan DownCooldown { get; }

    /// <summary>Число подряд отказов до перевода endpoint'а в Down.</summary>
    public int FailureThreshold { get; }

    /// <summary>
    /// Сколько считается «активной» half-open пробой: пока проба не завершилась
    /// (успех/отказ), другие запросы Down endpoint не получают.
    /// </summary>
    public TimeSpan ProbeTimeout { get; }

    /// <summary>
    /// Таймаут ожидания свободного слота (волна 2, P2-6): без него насыщенный
    /// endpoint вешает ходы навсегда (директор стоит в очереди за собственным
    /// же зависшим стримом). Устанавливаемый: политика ретраев хода
    /// (config/settings.json, HostRuntimeOptions.SlotWaitTimeoutSeconds)
    /// применяется из UI без рестарта хоста.
    /// </summary>
    public TimeSpan SlotWaitTimeout { get; set; }

    /// <summary>
    /// Учёт аренд слотов (DESIGN.md §16.2): кто из агентов сейчас держит
    /// endpoint и с какого момента (дашборд «занято: имена»).
    /// </summary>
    public SlotUsageTracker Usage { get; } = new();

    public SlotManager(
        IEnumerable<ServerEndpoint> endpoints,
        Func<ServerEndpoint, ILlmClient> clientFactory,
        TimeSpan? downCooldown = null,
        int failureThreshold = 3,
        TimeSpan? probeTimeout = null,
        TimeSpan? slotWaitTimeout = null,
        Action<string>? onClientEvict = null,
        ModelProfiles? modelProfiles = null)
    {
        ModelProfiles = modelProfiles ?? new ModelProfiles();
        _clientFactory = clientFactory;
        _onClientEvict = onClientEvict;

        // W3-8: дубли Id в servers.json роняли хост на старте (ToDictionary
        // бросает). Оставляем первое вхождение — дедупликация честнее краша;
        // AddEndpoint дубликаты и так отвергает.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        _endpoints = endpoints.Where(endpoint => seen.Add(endpoint.Id)).ToList();

        _health = _endpoints.ToDictionary(endpoint => endpoint.Id, _ => new EndpointHealth());
        _gates = _endpoints.ToDictionary(
            endpoint => endpoint.Id,
            endpoint => new PriorityGate(endpoint.MaxParallel));
        DownCooldown = downCooldown ?? TimeSpan.FromSeconds(30);
        FailureThreshold = Math.Max(1, failureThreshold);
        ProbeTimeout = probeTimeout ?? TimeSpan.FromSeconds(30);
        SlotWaitTimeout = slotWaitTimeout ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>Все endpoint'ы (для UI/дашборда).</summary>
    public IReadOnlyList<ServerEndpoint> Endpoints
    {
        get { lock (_gate) return _endpoints.Where(e => e.GatewayOnline).ToArray(); }
    }

    /// <summary>
    /// Включить/выключить endpoint в маршрутизации (SERVER_TOGGLE): выключенный
    /// не выбирается ни в авто-режиме, ни для пиннинга (существующие пины на него
    /// мягко фолбэкаются). Возвращает false, если endpoint не найден. Персист
    /// конфига — забота вызывающего (UI пишет servers.json).
    /// </summary>
    public bool SetEnabled(string id, bool enabled)
    {
        bool changed;
        lock (_gate)
        {
            var endpoint = _endpoints.Find(e => e.Id == id);
            if (endpoint is null)
            {
                return false;
            }

            changed = endpoint.Enabled != enabled;
            endpoint.Enabled = enabled;
            if (!enabled && endpoint.ExactRouting) _gates[id].RejectWaiters();
            Dispatch();
        }
        if (changed) Events.SafeEvents.Invoke(EnabledChanged);
        return true;
    }

    /// <summary>
    /// Endpoint существует И выключен вручную (SERVER_TOGGLE)? Для
    /// <see cref="MigratingTurnClient"/>: отличить «пин уехал/сервер выключен —
    /// мигрируем» от «endpoint удалён из конфига» (там старое поведение: ход
    /// достраивается на текущем).
    /// </summary>
    public bool IsEndpointDisabled(string id)
    {
        lock (_gate)
        {
            var endpoint = _endpoints.Find(e => e.Id == id);
            return endpoint is not null && (!endpoint.Enabled || !Allows(endpoint));
        }
    }

    /// <summary>Добавить endpoint (горячее обновление конфига, DESIGN.md §5.3).</summary>
    public void AddEndpoint(ServerEndpoint endpoint)
    {
        lock (_gate)
        {
            if (_endpoints.Any(e => e.Id == endpoint.Id))
            {
                throw new InvalidOperationException($"Endpoint '{endpoint.Id}' уже существует");
            }

            _endpoints.Add(endpoint);
            _health[endpoint.Id] = new EndpointHealth();
            _gates[endpoint.Id] = new PriorityGate(endpoint.MaxParallel);
        }
    }

    /// <summary>Удалить endpoint (вместе с здоровьем и шлюзом слотов).</summary>
    public bool RemoveEndpoint(string id)
    {
        lock (_gate)
        {
            var endpoint = _endpoints.Find(e => e.Id == id);
            var removed = _endpoints.RemoveAll(e => e.Id == id) > 0;
            _health.Remove(id);
            _gates.Remove(id);

            // W3-9: вытеснить из кэша клиентов baseUrl, который больше не занят
            // ни одним endpoint'ом (иначе OpenAiLlmClient/HttpClient течёт при
            // смене/удалении URL).
            if (removed && endpoint is not null &&
                !_endpoints.Any(e => e.BaseUrl == endpoint.BaseUrl))
            {
                _onClientEvict?.Invoke(endpoint.BaseUrl);
            }

            return removed;
        }
    }

    /// <summary>
    /// Обновить параметры endpoint'а (объект заменяется, здоровье и слоты сохраняются).
    /// <paramref name="apiKey"/> — новый Bearer-ключ (null/пусто — ключевика нет;
    /// объект заменяется целиком, поэтому непереданный ключ сбрасывается —
    /// вызывающий обязан передать текущее значение, если не хочет его потерять).
    /// <paramref name="vision"/> — поддержка зрения (MULTIMODAL): null — не менять
    /// (сохраняется текущее значение), bool — явная установка из UI-формы.
    /// </summary>
    public bool UpdateEndpoint(
        string id,
        string baseUrl,
        string model,
        int maxParallel,
        int contextLimit = 0,
        int outputLimit = 0,
        string? apiKey = null,
        bool? vision = null)
    {
        lock (_gate)
        {
            var index = _endpoints.FindIndex(e => e.Id == id);
            if (index < 0)
            {
                return false;
            }

            var old = _endpoints[index];
            var newApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
            _endpoints[index] = new ServerEndpoint
            {
                Id = id,
                BaseUrl = baseUrl,
                Model = model,
                MaxParallel = maxParallel,
                ContextLimit = contextLimit,
                OutputLimit = outputLimit,
                ApiKey = newApiKey,
                // Vision: объект заменяется целиком — null (параметр не передан)
                // сохраняет текущее значение (правка модели/URL не сбрасывает
                // зрение), bool — явная установка из UI-формы (MULTIMODAL волна 1).
                Vision = vision ?? old.Vision,
                // SERVER_TOGGLE: правка формы не должна молча включать выключенный
                // сервер — состояние вкл/выкл живёт вне формы (кнопка в таблице).
                Enabled = old.Enabled,
            };

            if (_gates.TryGetValue(id, out var gate))
            {
                gate.Capacity = Math.Max(1, maxParallel);
            }

            // W3-9: вытеснить кэш старого baseUrl, если его больше не использует
            // ни один endpoint (иначе клиент с HttpClient течёт при смене URL).
            // Аудит: смена ApiKey тоже вытесняет — кэш хоста ключуется парой
            // (baseUrl, apiKey), иначе старая запись останется с протухшим ключом.
            // Проверка «другие ещё используют» исключает сам обновлённый endpoint:
            // при смене только ключа он и так остаётся с тем же baseUrl.
            var urlOrKeyChanged =
                !string.Equals(old.BaseUrl, baseUrl, StringComparison.Ordinal)
                || !string.Equals(old.ApiKey, newApiKey, StringComparison.Ordinal);
            var anotherUsesOldUrl = false;
            for (var i = 0; i < _endpoints.Count; i++)
            {
                if (i != index
                    && string.Equals(_endpoints[i].BaseUrl, old.BaseUrl, StringComparison.Ordinal))
                {
                    anotherUsesOldUrl = true;
                    break;
                }
            }

            if (urlOrKeyChanged && !anotherUsesOldUrl)
            {
                _onClientEvict?.Invoke(old.BaseUrl);
            }

            return true;
        }
    }

    /// <summary>
    /// Переименовать endpoint (правка Id в UI): объект заменяется с новым Id,
    /// здоровье и шлюз слотов переезжают под новый ключ — состояние (Down-счётчики,
    /// активные аренды шлюза) сохраняется. Возвращает false, если старый Id не
    /// найден или новый уже занят другим endpoint'ом.
    /// </summary>
    public bool RenameEndpoint(string oldId, string newId)
    {
        lock (_gate)
        {
            var index = _endpoints.FindIndex(e => e.Id == oldId);
            if (index < 0 || _endpoints.Any(e => e.Id == newId))
            {
                return false;
            }

            var old = _endpoints[index];
            _endpoints[index] = new ServerEndpoint
            {
                Id = newId,
                BaseUrl = old.BaseUrl,
                Model = old.Model,
                MaxParallel = old.MaxParallel,
                ContextLimit = old.ContextLimit,
                OutputLimit = old.OutputLimit,
                ApiKey = old.ApiKey,
                Vision = old.Vision,
                Enabled = old.Enabled,
            };

            if (_health.Remove(oldId, out var health))
            {
                _health[newId] = health;
            }

            if (_gates.Remove(oldId, out var gate))
            {
                _gates[newId] = gate;
            }

            return true;
        }
    }

    /// <summary>
    /// Выбрать endpoint: пиннутый (если доступен) либо первый в авто-порядке
    /// пула (свободные слоты вперёд, затем Id). Пиннутый упал — fallback на
    /// доступный (аренда слотов, §5.2). Выключенный вручную (SERVER_TOGGLE)
    /// недоступен всегда: и как пиннутый (→ fallback), и как авто-кандидат.
    ///
    /// AUTO (и fallback) учитывают ЗАНЯТОСТЬ слотов: среди доступных
    /// endpoint'ов предпочтительны те, у которых есть свободная ёмкость шлюза
    /// — иначе авто-агент сидит в очереди насыщенного сервера, хотя на другом
    /// endpoint'е слоты свободны (DESIGN §5.2: «выбор сервера агента ограничен
    /// доступными слотами»). Пиннинг при этом остаётся жёстким предпочтением:
    /// пиннутый сервер занят — очередь НА НЁМ (решение владельца: пиннутый
    /// сервер выбран осознанно, ради его модели). Если свободных нет ни у
    /// кого — очередь у первого в авто-порядке.
    /// </summary>
    public ServerEndpoint ResolveEndpoint(string? pinnedServerId)
    {
        lock (_gate) return SelectRoute(pinnedServerId, null).Route;
    }

    internal ServerEndpoint PreviewPinnedOrFallback(string pin, TurnSlotLease held)
    {
        lock (_gate)
        {
            var preferred = Baseline(pin, out _);
            // Пока пин недоступен, сохраняем выбранную замену до конца хода.
            if (preferred.Id != pin && held.RequestedPin == pin && held.Endpoint.ExactRouting
                && Current(held.Endpoint)) return held.Endpoint;
            return preferred;
        }
    }

    // В режиме совместимости шлюз тоже не использует ExactRouting.
    private IOrderedEnumerable<ServerEndpoint> AutoOrder(IEnumerable<ServerEndpoint> pool) =>
        pool.OrderBy(e => e.GatewayManaged)
            .ThenByDescending(HasFreeSlot)
            .ThenBy(e => e.Id, StringComparer.Ordinal);

    /// <summary>Порядок кандидатов до проверки требований хода. Не занимает слот и не расходует пробу.</summary>
    public IReadOnlyList<string> CandidateIds(ServerSelection selection)
    {
        if (selection.Blocked) return [];
        var listed = selection.Listed ?? [];
        lock (_gate)
        {
            // Отключение скрывает кандидата, но сохраняет его место в настройках.
            var available = _endpoints.Where(IsAvailable).ToArray();
            var ids = available.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var preferred = new List<string>();
            foreach (var id in listed)
            {
                if (ids.Remove(id)) preferred.Add(id);
            }
            if (listed.Count > 0 && !selection.ExpandList) return preferred;
            var pool = available.Where(e => ids.Contains(e.Id));
            return [.. preferred, .. AutoOrder(pool).Select(e => e.Id)];
        }
    }

    private ServerEndpoint Baseline(string? pin, out ServerEndpoint[] ordered, TurnRequirements? requirements = null)
    {
        // Авто-порядок пула: прямые серверы раньше гейтвея, внутри группы —
        // свободные слоты вперёд, затем Id. Гейтвей первым нельзя: его занятость
        // живёт в удалённом пуле устройств, а не в локальном гейте (Active=0
        // при занятом устройстве), а цикл ниже запускается только когда
        // primary — прямой сервер. Это авто-путь (preference пуст): ранжирование
        // непустого мягкого списка делает SelectFromPreference, а здесь — только пул.
        ordered = AutoOrder(_endpoints.Where(IsAvailable)).ToArray();
        var primary = ordered.FirstOrDefault(e => e.Id == pin)
            ?? ordered.FirstOrDefault()
            ?? throw new InvalidOperationException("Нет доступных LLM endpoint'ов (все Down/выключены или список пуст)");
        if (primary.ExactRouting || primary.Id == pin) return primary;
        // Если первый прямой сервер занят, у шлюза проверяем и физическое место.
        // Первая модель шлюза остаётся исходной для проверки группы замен.
        ServerEndpoint? gateway = null;
        foreach (var route in ordered)
        {
            if (!route.ExactRouting)
            {
                if (HasFreeSlot(route)) return route;
                continue;
            }
            gateway ??= route;
            if (HasAdmission(route) && Candidate(gateway, route, pin, requirements ?? new(0, 0, false, false))
                is { } needs && FindDevice(route, needs, route != gateway, preview: true) is not null)
                return gateway;
        }
        return primary;
    }

    private (ServerEndpoint Route, Grant? Preview, bool Substitute) SelectRoute(
        string? pin, TurnRequirements? needs)
    {
        var primary = Baseline(pin, out var ordered, needs);
        if (!primary.ExactRouting) return (ClaimProbe(primary), null, false);
        var selected = SelectExact(primary, pin, needs ?? new TurnRequirements(0, 0, false, false), ordered);
        ClaimProbe(selected.Route);
        return selected;
    }

    private ServerEndpoint ClaimProbe(ServerEndpoint selected)
    {
        var health = _health[selected.Id];
        if (health.State == EndpointState.Down) health.ProbeAt = DateTimeOffset.UtcNow;
        return selected;
    }

    /// <summary>
    /// Есть ли у endpoint'а свободная ёмкость слотов (Active &lt; Capacity)?
    /// Читается под локом SlotManager; PriorityGate._sync — вложенный лок
    /// (обратного порядка SlotManager._gate ← PriorityGate._sync нет).
    /// </summary>
    private bool HasFreeSlot(ServerEndpoint endpoint) =>
        _gates.TryGetValue(endpoint.Id, out var gate) && gate.Active < gate.Capacity;

    /// <summary>Стратегия выбора сервера при нехватке контекста (настройка явного списка).</summary>
    public enum CompactionStrategy
    {
        /// <summary>Строгий порядок: сжимаем на первом сервере, который может обслужить ход
        /// (даже если следующий влезает целиком без сжатия). Дефолтное поведение.</summary>
        CompressOnFirstMatch,
        /// <summary>Сначала без сжатия: берём сервер, где полный ход влезает; если нет —
        /// откатываемся к первому, способному сжаться. Осознанное исключение из строгого порядка.</summary>
        FirstWithoutCompaction,
    }

    /// <summary>Вердикт одного кандидата на ход — срез проверки #73, вынесенный
    /// для явного списка без полного пересорта <see cref="Baseline"/>.</summary>
    private enum CandidateVerdict
    {
        /// <summary>Влезает целиком (без сжатия) и есть свободное устройство + допуск — берём сейчас.</summary>
        Ready,
        /// <summary>Возможности есть, но контекста не хватает — может обслужить со сжатием.</summary>
        Compaction,
        /// <summary>Влезает, но сейчас нет свободного устройства/допуска — ждём устройство (skipBusy может пропустить).</summary>
        Busy,
        /// <summary>Снимок шлюза устарел — ждём свежего опроса (не можем определить).</summary>
        Wait,
        /// <summary>Не может обслужить ход (несовместим/выключен) — к следующему в списке.</summary>
        Skip,
    }

    /// <summary>
    /// Проверяет ОДИН endpoint-кандидат на требования хода. Не занимает слот, не
    /// тратит пробу, не шлёт в сеть. Собирается из хелперов #73 (<see cref="FindDevice"/>/
    /// <see cref="HasAdmission"/>/<see cref="TurnRequirements.Fits"/>), ядро Baseline/
    /// SelectExact не рефакторит. <paramref name="reason"/> — человекочитаемая причина
    /// (для диагностики/UI).
    /// </summary>
    private CandidateVerdict EvaluateCandidate(ServerEndpoint endpoint, TurnRequirements? requirements,
        SlotLeaseLlmClient? current, out string reason)
    {
        if (!IsAvailable(endpoint))
        {
            reason = "выключен или недоступен";
            return CandidateVerdict.Skip;
        }

        if (!endpoint.ExactRouting)
        {
            // Прямой сервер: пула устройств нет — свободный слот есть Ready, занят — Busy.
            if (HasAdmission(endpoint, current))
            {
                reason = "есть свободный слот";
                return CandidateVerdict.Ready;
            }
            reason = "все слоты заняты";
            return CandidateVerdict.Busy;
        }

        // Шлюз (ExactRouting): пул устройств из снимка.
        if (!Ready)
        {
            reason = "снимок ёмкости шлюза устарел — ждём свежего опроса";
            return CandidateVerdict.Wait;
        }

        var profile = ModelProfiles.Find(endpoint) ?? new();
        var adjusted = (requirements ?? new TurnRequirements(0, 0, false, false)).ForProfile(endpoint, profile);

        // Пул endpoint'а ограничен его владельцем (адресный режим): чужие устройства
        // не могут обслужить ход, даже если модель и возможности совпадают.
        var devices = DevicesOf(endpoint);

        // Жёсткие возможности: есть ли устройство с моделью + требованиями?
        // Если нет — Skip (не обслужит ход даже со сжатием).
        if (!devices.Any(d => adjusted.FitsCapabilities(d, endpoint, substitute: false)))
        {
            reason = "нет устройства с требуемой моделью/возможностями";
            return CandidateVerdict.Skip;
        }

        // Контекст: влезает ли полный ход БЕЗ сжатия?
        if (devices.Any(d => adjusted.Fits(d, endpoint, substitute: false)))
        {
            // Свой допуск остаётся за ходом, физическое устройство между стримами освобождается.
            if (HasAdmission(endpoint, current)
                && FindDevice(endpoint, adjusted, substitute: false, preview: true, current) is { } grant)
            {
                reason = grant.Cold ? "разрешена загрузка модели по запросу"
                    : "есть свободное совместимое устройство и локальный допуск";
                return CandidateVerdict.Ready;
            }
            reason = "контекст влезает, но совместимое устройство занято";
            return CandidateVerdict.Busy;
        }

        // Полный ход не влезает — поможет ли сжатие? (предрасчёт: дословный хвост)
        if (adjusted.CompactedPrompt > 0)
        {
            var compacted = adjusted with { Prompt = adjusted.CompactedPrompt };
            if (devices.Any(d => compacted.Fits(d, endpoint, substitute: false)))
            {
                reason = "полный ход не влезает, но сожмётся";
                return CandidateVerdict.Compaction;
            }
        }
        reason = "контекст не влезает и со сжатием не влезет";
        return CandidateVerdict.Skip;
    }

    /// <summary>
    /// Endpoint'а для агента с приоритетами серверов (SERVER_PREFERENCE):
    /// preference null/пусто — авто по свободным слотам (как
    /// <see cref="ResolveEndpoint"/> с null); непусто — идём по списку в порядке
    /// согласно <paramref name="strategy"/>. <paramref name="skipBusy"/> —
    /// считать Busy пропуском (переходить к следующему). Если ничего не
    /// подошло — null: агент ЖДЁТ, без фолбэка на авто (решение владельца: юзер
    /// знает, какая модель нужна задаче; тихая подмена ломает ожидание).
    /// <paramref name="soft"/> — мягкий список (нода/профиль/глобал): после
    /// перечисленных оценивается пул остальных серверов (свободные слоты
    /// вперёд), поэтому null возвращается только если не подошёл никто.
    /// <paramref name="requirements"/>
    /// — требования хода для проверки кандидата (null — мягкая проверка:
    /// только наличие модели).
    /// </summary>
    public ServerEndpoint? TryResolveFromPreference(
        IReadOnlyList<string>? preference,
        TurnRequirements? requirements = null,
        CompactionStrategy strategy = CompactionStrategy.CompressOnFirstMatch,
        bool skipBusy = false,
        bool soft = false) =>
        SelectFromPreference(preference, requirements, strategy, skipBusy, soft, current: null);

    private ServerEndpoint? SelectFromPreference(IReadOnlyList<string>? preference, TurnRequirements? requirements,
        CompactionStrategy strategy, bool skipBusy, bool soft, SlotLeaseLlmClient? current,
        List<string>? reasons = null)
    {
        lock (_gate)
        {
            if (preference is null || preference.Count == 0)
            {
                // Авто по свободным слотам — как ResolveEndpoint(null), но
                // без device-routing Baseline: прямые раньше гейтвея (его
                // занятость живёт в удалённом пуле устройств, а не в локальном
                // гейте — HasFreeSlot для него врёт), затем Id.
                return AutoOrder(_endpoints.Where(IsAvailable)).FirstOrDefault();
            }

            // Позиции в словарь (первое вхождение побеждает) — как в
            // TryResolveFromAllowed: порядок списка и есть приоритет.
            var position = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < preference.Count; i++)
            {
                position.TryAdd(preference[i], i);
            }

            var listed = _endpoints
                .Where(e => position.ContainsKey(e.Id))
                .OrderBy(e => position[e.Id])
                .ThenBy(e => e.Id, StringComparer.Ordinal);
            // Мягкий список: перечисленные первыми, затем пул остальных —
            // список ранжирует, а не ограничивает. Пул — как авто-порядок
            // Baseline: прямые раньше гейтвея (его занятость живёт в удалённом
            // пуле устройств, а не в локальном гейте — HasFreeSlot для него
            // врёт), внутри группы свободные слоты вперёд, затем Id.
            var ordered = soft
                ? listed.Concat(AutoOrder(_endpoints.Where(e => !position.ContainsKey(e.Id))))
                : listed;

            // Оцениваем кандидатов в порядке (skipBusy: Busy → Skip).
            var evaluated = new List<(ServerEndpoint Endpoint, CandidateVerdict Verdict)>();
            foreach (var endpoint in ordered)
            {
                var verdict = EvaluateCandidate(endpoint, requirements, current, out var reason);
                if (skipBusy && verdict == CandidateVerdict.Busy) reason += ", пропускаем";
                reasons?.Add($"{endpoint.Id} — {reason}");
                evaluated.Add((endpoint, ApplySkipBusy(verdict, skipBusy)));
            }

            if (strategy == CompactionStrategy.FirstWithoutCompaction)
            {
                // Проход 1: сервер, где полный ход влезает БЕЗ сжатия (Ready или Busy —
                // Busy просто ждёт устройство, а не сжатие).
                var noCompaction = evaluated.FirstOrDefault(x =>
                    x.Verdict is CandidateVerdict.Ready or CandidateVerdict.Busy);
                if (noCompaction.Endpoint is not null)
                {
                    return noCompaction.Endpoint;
                }
                // Проход 2: первый, кто обслужит ход со сжатием (Compaction или Wait).
                var withCompaction = evaluated.FirstOrDefault(x =>
                    x.Verdict is CandidateVerdict.Compaction or CandidateVerdict.Wait);
                if (withCompaction.Endpoint is not null)
                {
                    return withCompaction.Endpoint;
                }
                return null;
            }

            // CompressOnFirstMatch: первый не-Skip (строгий порядок, порядок свят).
            var first = evaluated.FirstOrDefault(x => x.Verdict != CandidateVerdict.Skip);
            return first.Endpoint is not null ? first.Endpoint : null;
        }
    }

    private static CandidateVerdict ApplySkipBusy(CandidateVerdict verdict, bool skipBusy) =>
        skipBusy && verdict == CandidateVerdict.Busy ? CandidateVerdict.Skip : verdict;

    /// <summary>
    /// То же, что <see cref="TryResolveFromPreference"/>, но бросает, когда
    /// endpoint'а нет: пустой preference и ничего доступного —
    /// InvalidOperationException (жёсткая ошибка, как раньше); непустой список
    /// и ничего доступного — ServerListUnavailableException (агент ждёт:
    /// ретраи хода трактуют его как «сервер недоступен»).
    /// </summary>
    public ServerEndpoint ResolveEndpointFromPreference(IReadOnlyList<string>? preference, TurnRequirements? requirements = null,
        CompactionStrategy strategy = CompactionStrategy.CompressOnFirstMatch, bool skipBusy = false, bool soft = false)
    {
        var endpoint = TryResolveFromPreference(preference, requirements, strategy, skipBusy, soft);
        if (endpoint is not null)
        {
            return endpoint;
        }

        return preference is { Count: > 0 }
            ? throw new ServerListUnavailableException(
                "Ни один сервер из списка приоритетов недоступен — агент ждёт восстановления")
            : throw new InvalidOperationException(
                "Нет доступных LLM endpoint'ов (все Down/выключены или список пуст)");
    }

    /// <summary>Клиент для агента с приоритетами серверов (см. <see cref="TryResolveFromPreference"/>).</summary>
    public ILlmClient ResolveFromPreference(IReadOnlyList<string>? preference, int slotPriority = 0, string? agentId = null, TurnRequirements? requirements = null, bool soft = false) =>
        Wrap(ResolveEndpointFromPreference(preference, requirements, soft: soft), slotPriority, agentId);

    /// <summary>Endpoint + клиент для агента с приоритетами серверов.</summary>
    public (ServerEndpoint Endpoint, ILlmClient Client) ResolveWithEndpointFromPreference(
        IReadOnlyList<string>? preference, int slotPriority, string? agentId = null, TurnRequirements? requirements = null,
        bool soft = false, Func<ServerSelection>? selectionProvider = null)
    {
        var endpoint = ResolveEndpointFromPreference(preference, requirements, soft: soft);
        return (endpoint, Wrap(endpoint, slotPriority, agentId, selectionProvider));
    }

    /// <summary>
    /// Аренда слота на весь ход с приоритетами серверов (SLOT_LIFETIME).
    /// <paramref name="requirements"/> просачиваются в аренду: без них device-routing
    /// (#73) для ходов не работает — <c>WaitForDevice</c>/<c>AddressedAsync</c> берут
    /// требования именно отсюда (<see cref="TurnSlotLease.Requirements"/>). В
    /// preference-режиме подмену модели НЕ делаем (список юзера — вся политика),
    /// поэтому <c>Substitute=false</c>; device-preview для ExactRouting — как в
    /// <see cref="AcquireTurnLease"/>.
    /// </summary>
    public TurnSlotLease AcquireTurnLeaseFromPreference(
        IReadOnlyList<string>? preference, int slotPriority, string? agentId = null,
        TurnRequirements? requirements = null,
        CompactionStrategy strategy = CompactionStrategy.CompressOnFirstMatch, bool skipBusy = false, bool soft = false)
    {
        // Авто (явного списка нет) — полный device-routing #73: Baseline/SelectExact
        // с подменой внутри групп совместимости. Preference-режим — ниже.
        if (preference is null || preference.Count == 0)
        {
            var auto = AcquireTurnLease(null, slotPriority, agentId, requirements);
            auto.Selection = (strategy, skipBusy, false);
            return auto;
        }

        var endpoint = ResolveEndpointFromPreference(preference, requirements, strategy, skipBusy, soft);
        return AcquirePreferredEndpoint(endpoint, slotPriority, agentId, requirements, (strategy, skipBusy, soft));
    }

    private TurnSlotLease AcquirePreferredEndpoint(ServerEndpoint endpoint, int slotPriority, string? agentId,
        TurnRequirements? requirements, (CompactionStrategy Strategy, bool SkipBusy, bool Soft) selection,
        SlotLeaseLlmClient? current = null)
    {
        lock (_gate)
        {
            if (!_gates.TryGetValue(endpoint.Id, out var gate))
            {
                throw new InvalidOperationException(
                    $"Endpoint '{endpoint.Id}' удалён между выбором и арендой слота");
            }

            Grant? preview = endpoint.ExactRouting
                ? FindDevice(endpoint, requirements ?? new TurnRequirements(0, 0, false, false),
                    substitute: false, preview: true, current)
                : null;

            var client = new SlotLeaseLlmClient(
                _clientFactory(endpoint),
                endpoint,
                gate,
                slotPriority,
                agentId,
                this,
                holdSlot: true) { Substitute = false, Requirements = requirements };
            if (endpoint.ExactRouting) _starting.Add(client, preview?.Key);
            return new TurnSlotLease(this, endpoint, client) { RequestedPin = endpoint.Id, Selection = selection };
        }
    }

    /// <summary>Клиент для агента: выбранный endpoint + аренда слота + репортинг здоровья.</summary>
    public ILlmClient Resolve(string? pinnedServerId) => Resolve(pinnedServerId, slotPriority: 0);

    /// <summary>
    /// Клиент для агента с приоритетом на серверные слоты (DESIGN.md §5.2):
    /// при нехватке слотов endpoint'а очереди обслуживаются по убыванию приоритета.
    /// <paramref name="agentId"/> — если задан, аренда фиксируется в
    /// <see cref="Usage"/> («кто какой слот занимает», §16.2).
    /// </summary>
    public ILlmClient Resolve(string? pinnedServerId, int slotPriority, string? agentId = null) =>
        ResolveWithEndpoint(pinnedServerId, slotPriority, agentId).Client;

    /// <summary>
    /// Endpoint + клиент для агента (D-10, волна 4): вызывающему нужно имя модели
    /// выбранного endpoint'а — оно уходит в тело LLM-запроса.
    /// </summary>
    public (ServerEndpoint Endpoint, ILlmClient Client) ResolveWithEndpoint(
        string? pinnedServerId, int slotPriority, string? agentId = null)
    {
        lock (_gate)
        {
            // Служебный клиент ещё не получил промпт. Без требований нельзя разрешить замену.
            var endpoint = ClaimProbe(Baseline(pinnedServerId, out _));
            return (endpoint, Wrap(endpoint, slotPriority, agentId));
        }
    }

    /// <summary>
    /// Аренда слота на ВЕСЬ ход агента (SLOT_LIFETIME): клиент берёт слот при первом
    /// стриме и держит его между итерациями цикла (тулзы, ожидание) — слот НЕ отпускается
    /// после каждого стрима. Освобождение — явное, через <see cref="TurnSlotLease.Release"/>,
    /// когда ход завершён и интент ясен (отчёт наверх / ответ человеку). Это отличает
    /// ход-аренду от per-стрим <see cref="ResolveWithEndpoint"/> (компакция, сервисные
    /// вызовы — те остаются на старом поведении).
    /// </summary>
    public TurnSlotLease AcquireTurnLease(
        string? pinnedServerId, int slotPriority, string? agentId = null, TurnRequirements? requirements = null)
    {
        lock (_gate)
        {
            var (endpoint, preview, substitute) = SelectRoute(pinnedServerId, requirements);
            if (!_gates.TryGetValue(endpoint.Id, out var gate))
            {
                throw new InvalidOperationException(
                    $"Endpoint '{endpoint.Id}' удалён между выбором и арендой слота");
            }

            var client = new SlotLeaseLlmClient(
                _clientFactory(endpoint),
                endpoint,
                gate,
                slotPriority,
                agentId,
                this,
                holdSlot: true) { Substitute = substitute, Requirements = requirements };
            if (endpoint.ExactRouting) _starting.Add(client, preview?.Key);
            return new TurnSlotLease(this, endpoint, client) { RequestedPin = pinnedServerId };
        }
    }

    /// <summary>
    /// Endpoint + клиент из РАЗРЕШЁННОГО списка (фоновые джобы, BACKGROUND_JOBS.md).
    /// Пустой/null список (авто) — первый доступный в авто-порядке пула
    /// (свободные слоты вперёд, затем Id). Непустой список — первый доступный
    /// в порядке списка (порядок = приоритет, задаётся перетаскиванием в
    /// селекторе); если в списке нет доступного сервера — null и джоба ждёт
    /// (это НЕ отказ, попытка не тратится): список — ограничение, на авто он
    /// не падает.
    /// </summary>
    public (ServerEndpoint Endpoint, ILlmClient Client)? TryResolveFromAllowed(
        IReadOnlyList<string>? allowedIds, int slotPriority, string? actorId = null) =>
        TryResolveBackground(() => new ServerSelection(ServerListSource.Background, allowedIds, false, true),
            slotPriority, actorId);

    internal (ServerEndpoint Endpoint, ILlmClient Client)? TryResolveBackground(
        Func<ServerSelection> selectionProvider, int slotPriority, string? actorId)
    {
        var selection = selectionProvider();
        if (selection.Blocked) return null;
        var allowedIds = selection.Listed;
        ServerEndpoint? endpoint;
        lock (_gate)
        {
            if (allowedIds is null || allowedIds.Count == 0)
            {
                // Авто: явного списка нет — авто-порядок пула (как Baseline:
                // прямые раньше гейтвея — его занятость живёт в удалённом пуле
                // устройств, а не в локальном гейте; внутри группы свободные
                // слоты вперёд, затем Id).
                endpoint = AutoOrder(_endpoints.Where(IsAvailable)).FirstOrDefault();
            }
            else
            {
                // Явный whitelist: приоритет = позиция в списке (порядок из
                // селектора). Позиции кладём в словарь (первое вхождение
                // побеждает) — IReadOnlyList.IndexOf нет.
                var position = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var i = 0; i < allowedIds.Count; i++)
                {
                    position.TryAdd(allowedIds[i], i);
                }

                endpoint = _endpoints
                    .Where(e => IsAvailable(e) && position.ContainsKey(e.Id))
                    .OrderBy(e => position[e.Id])
                    .FirstOrDefault();
                if (endpoint is null && selection.ExpandList)
                    endpoint = AutoOrder(_endpoints.Where(IsAvailable)).FirstOrDefault();
            }
            if (endpoint is not null) ClaimProbe(endpoint);
        }

        if (endpoint is null)
        {
            return null;
        }

        try
        {
            return (endpoint, Wrap(endpoint, slotPriority, actorId, selectionProvider));
        }
        catch (InvalidOperationException)
        {
            // endpoint удалён между выбором и обёрткой — как «нет доступного».
            return null;
        }
    }

    /// <summary>Шлюз слотов endpoint'а (для тестов и дашборда: Active/WaitCount).</summary>
    public PriorityGate? GetGate(string serverId)
    {
        lock (_gate)
        {
            return _gates.TryGetValue(serverId, out var gate) ? gate : null;
        }
    }

    public void ReportSuccess(string serverId)
    {
        lock (_gate)
        {
            if (_health.TryGetValue(serverId, out var health))
            {
                health.State = EndpointState.Up;
                health.ConsecutiveFailures = 0;
                health.LastSuccessAt = DateTimeOffset.UtcNow;
                health.ProbeAt = null; // проба завершилась успехом
            }
        }
    }

    public void ReportFailure(string serverId)
    {
        lock (_gate)
        {
            if (_health.TryGetValue(serverId, out var health))
            {
                health.ConsecutiveFailures++;
                health.LastFailureAt = DateTimeOffset.UtcNow;
                health.ProbeAt = null; // проба завершилась отказом; cooldown пошёл заново
                if (health.ConsecutiveFailures >= FailureThreshold)
                {
                    health.State = EndpointState.Down;
                }
            }
        }
    }

    public EndpointState GetState(string serverId)
    {
        lock (_gate)
        {
            return _health.TryGetValue(serverId, out var health)
                ? health.State
                : EndpointState.Up;
        }
    }

    private bool IsAvailable(ServerEndpoint endpoint)
    {
        // SERVER_TOGGLE: выключенный вручную endpoint недоступен всегда —
        // ни авто-выбор, ни пиннинг (пины на него фолбэкаются мягко).
        if (!endpoint.Enabled || !Allows(endpoint))
        {
            return false;
        }

        var health = _health[endpoint.Id];
        if (health.State == EndpointState.Up)
        {
            return true;
        }

        if (health.LastFailureAt is not { } lastFailure)
        {
            return true;
        }

        // Half-open: после cooldown endpoint'а дают пробу снова — но ОДНУ за раз.
        // Иначе волна запросов после cooldown одновременно навалится на, возможно,
        // всё ещё мёртвый сервер и сразу положит его заново.
        if (DateTimeOffset.UtcNow - lastFailure < DownCooldown)
        {
            return false;
        }

        if (health.ProbeAt is { } probe && DateTimeOffset.UtcNow - probe < ProbeTimeout)
        {
            return false;
        }

        return true;
    }

    private ILlmClient Wrap(ServerEndpoint endpoint, int slotPriority, string? agentId,
        Func<ServerSelection>? selectionProvider = null)
    {
        // Гейт читаем под тем же локом, что и мутации endpoint'ов: иначе
        // конкурентный RemoveEndpoint даст KeyNotFoundException.
        lock (_gate)
        {
            if (!_gates.TryGetValue(endpoint.Id, out var gate))
            {
                throw new InvalidOperationException(
                    $"Endpoint '{endpoint.Id}' удалён между выбором и арендой слота");
            }

            return new SlotLeaseLlmClient(
                _clientFactory(endpoint),
                endpoint,
                gate,
                slotPriority,
                agentId,
                this) { SelectionProvider = selectionProvider };
        }
    }

    /// <summary>
    /// Аренда слота на весь ход (SLOT_LIFETIME): клиент держит слот между итерациями,
    /// освобождение явное. Супервайзер вызывает <see cref="Release"/>, когда ход
    /// завершён и интент ясен (отчёт наверх / ответ человеку-директору); иначе аренда
    /// остаётся за сессией до следующего хода (ответ воркера человеку — человек может
    /// продолжить, слот должен остаться тёплым). <see cref="Release"/> идемпотентна.
    /// </summary>
    public sealed class TurnSlotLease
    {
        private readonly SlotManager _owner;
        private readonly SlotLeaseLlmClient _client;
        private bool _released;

        internal TurnSlotLease(SlotManager owner, ServerEndpoint endpoint, SlotLeaseLlmClient client)
        {
            _owner = owner;
            Endpoint = endpoint;
            _client = client;
        }

        /// <summary>Endpoint, на который взята аренда.</summary>
        public ServerEndpoint Endpoint { get; }

        /// <summary>Клиент для хода: слот уже удерживается, повторной аренды на стрим нет.</summary>
        public ILlmClient Client => _client;
        internal Func<ServerSelection>? SelectionProvider { set => _client.SelectionProvider = value; }
        internal Action<string>? ReportRoute { set => _client.ReportRoute = value; }

        /// <summary>Id endpoint'а (для LastServerId / подписей сообщений).</summary>
        public string ServerId => _client.ServerId;

        /// <summary>Слот сейчас удерживается этим lease'ом?</summary>
        public bool IsHeld => _client.IsSlotHeld;

        internal void SetRetryBudget(Runtime.TurnRetryBudget budget) => _client.Retries = budget;

        internal TurnRequirements? Requirements => _client.Requirements;
        internal string? RequestedPin { get; init; }
        internal (CompactionStrategy Strategy, bool SkipBusy, bool Soft) Selection { get; set; }

        internal TurnSlotLease ForPreference(IReadOnlyList<string> preference, int slotPriority, string? agentId,
            bool soft, List<string> reasons)
        {
            lock (_owner._gate)
            {
                var selection = (Strategy: Selection.Strategy, SkipBusy: Selection.SkipBusy, Soft: soft);
                var target = _owner.SelectFromPreference(
                    preference, Requirements, selection.Strategy, selection.SkipBusy, selection.Soft, _client, reasons);
                if (target is null)
                {
                    if (soft || preference.Contains(ServerId)) return this;
                    throw new ServerListUnavailableException("Новый список не разрешает текущий сервер. Ожидаем доступный.");
                }
                if (target != Endpoint)
                    return _owner.AcquirePreferredEndpoint(target, slotPriority, agentId, Requirements, selection, _client);

                Selection = selection;
                // При переходе из AUTO та же модель теперь выбрана явно.
                _client.Substitute = false;
                return this;
            }
        }

        internal bool CanReuseForTurn(IReadOnlyList<string>? preference, TurnRequirements requirements,
            CompactionStrategy strategy, bool skipBusy, bool soft = false)
        {
            lock (_owner._gate)
            {
                if (preference is not null &&
                    _owner.SelectFromPreference(preference, requirements, strategy, skipBusy, soft, _client) != Endpoint)
                    return false;
                if (!CanReuse(requirements, preference is null ? null : ServerId)) return false;
                Selection = (strategy, skipBusy, soft);
                return true;
            }
        }

        // На границе ходов проверяем новые условия и учитываем намерение до первой
        // генерации. Проверка не расходует half-open пробу и не удерживает устройство.
        internal bool CanReuse(TurnRequirements? requirements = null, string? pin = null)
        {
            lock (_owner._gate)
            {
                if (!_owner.Current(Endpoint) || _owner._health[Endpoint.Id].State != EndpointState.Up)
                    return false;
                if (Endpoint.ExactRouting)
                {
                    var baseline = _owner.Baseline(pin, out _, requirements);
                    var substitute = baseline != Endpoint;
                    if (requirements is null && substitute) return false;
                    var candidate = _owner.Candidate(baseline, Endpoint, pin,
                        requirements ?? new(0, 0, false, false));
                    if (candidate is null || !_owner.Ready ||
                        !_owner.DevicesOf(Endpoint).Any(d => candidate.Fits(d, Endpoint, substitute))) return false;
                    _client.Substitute = substitute;
                    _owner._starting[_client] = _owner.FindDevice(Endpoint, candidate, substitute, preview: true)?.Key;
                }
                _client.Requirements = requirements;
                return true;
            }
        }

        /// <summary>
        /// Отпустить слот. Идемпотентно: повторный вызов — no-op. Если слот ни разу
        /// не брался (ход не дошёл до первого стрима) — тоже no-op.
        /// </summary>
        public void Release()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            _client.ReleaseHeldSlot();
        }
    }

    /// <summary>
    /// Обёртка клиента: аренда слота endpoint'а (приоритетная очередь) на время
    /// стрима + репортинг здоровья. Аренда берётся до первого чанка и отпускается
    /// после последнего; отмена в очереди аренды не потребляет (нейтральна для
    /// здоровья). 4xx (кроме 408/429) — вина клиента, не сервера: нейтрально
    /// для здоровья endpoint'а (волна 2, P2-4).
    ///
    /// <para>
    /// Режим <c>holdSlot</c> (SLOT_LIFETIME): аренда берётся при ПЕРВОМ стриме и
    /// НЕ отпускается после него — слот держится между итерациями хода (тулзы,
    /// ожидание). Освобождение — явное через <see cref="ReleaseHeldSlot"/> (вызывает
    /// <see cref="TurnSlotLease.Release"/>). Режим per-stream (<c>holdSlot=false</c>,
    /// дефолт) сохраняет старое поведение: аренда на время одного стрима.
    /// </para>
    /// </summary>
    internal sealed partial class SlotLeaseLlmClient : ILlmClient, ITokenCounter, IContextProber
    {
        private readonly ILlmClient _inner;
        private readonly string _serverId;
        private readonly PriorityGate _gate;
        private readonly int _slotPriority;
        private readonly string? _agentId;
        private readonly SlotManager _manager;

        /// <summary>
        /// holdSlot=true (SLOT_LIFETIME): слот берётся при первом стриме и держится
        /// между стримами; освобождение явное (<see cref="ReleaseHeldSlot"/>).
        /// holdSlot=false (дефолт): аренда на время одного стрима (старое поведение).
        /// </summary>
        private readonly bool _holdSlot;
        private readonly bool _gateway;

        /// <summary>0 — слот не удерживается, 1 — удерживается (Interlocked).</summary>
        private int _slotHeld;

        /// <summary>Id endpoint'а, на который взята аренда.</summary>
        public string ServerId => _serverId;
        internal Func<ServerSelection>? SelectionProvider { get; set; }
        internal Action<string>? ReportRoute { get; set; }

        // Список мог измениться в очереди, в том числе между двумя адресными попытками.
        private bool CanSendToServer() => SelectionProvider?.Invoke().Permits(_serverId) ?? true;

        // После сетевой паузы список может остаться прежним, а сам маршрут уже выключен.
        private bool CanRetryOnServer() => CanSendToServer() && _manager.IsCurrentEndpoint(Endpoint);

        private void CheckServerPermission()
        {
            if (!CanSendToServer())
                throw new ServerListUnavailableException("Выбранный сервер больше не разрешён.");
        }

        /// <summary>Слот сейчас удерживается этим клиентом (для holdSlot-режима)?</summary>
        public bool IsSlotHeld => Volatile.Read(ref _slotHeld) == 1;

        internal PriorityGate? HeldGate => IsSlotHeld ? _gate : null;

        public SlotLeaseLlmClient(
            ILlmClient inner,
            ServerEndpoint endpoint,
            PriorityGate gate,
            int slotPriority,
            string? agentId,
            SlotManager manager,
            bool holdSlot = false)
        {
            _inner = inner;
            Endpoint = endpoint;
            _serverId = endpoint.Id;
            _gate = gate;
            _slotPriority = slotPriority;
            _agentId = agentId;
            _manager = manager;
            _holdSlot = holdSlot;
            _gateway = endpoint.GatewayManaged;
        }

        /// <summary>Счёт токенов — прозрачно внутреннему клиенту (если умеет).</summary>
        public Task<int?> CountTokensAsync(string text, CancellationToken cancellationToken = default) =>
            CanSendToServer() && _manager.RouteAllows(_serverId) && _inner is ITokenCounter counter
                ? counter.CountTokensAsync(text, cancellationToken)
                : Task.FromResult<int?>(null);

        /// <summary>Реальный n_ctx — прозрачно внутреннему клиенту (если умеет).</summary>
        public Task<int?> ProbeContextTokensAsync(CancellationToken cancellationToken = default) =>
            CanSendToServer() && _manager.RouteAllows(_serverId) && _inner is IContextProber prober
                ? prober.ProbeContextTokensAsync(cancellationToken)
                : Task.FromResult<int?>(null);

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Endpoint.ExactRouting)
            {
                await foreach (var chunk in AddressedAsync(request, cancellationToken)) yield return chunk;
                yield break;
            }
            // Ждём серверный слот (приоритетная очередь, DESIGN.md §5.2).
            // До получения аренды — стрима нет, репортинга здоровья нет.
            //
            // SLOT_LIFETIME: в holdSlot-режиме слот берётся при ПЕРВОМ стриме хода
            // и держится между итерациями (тулзы, ожидание) — здесь НЕ отпускается.
            // В per-stream режиме (holdSlot=false) аренда берётся на каждый стрим,
            // как раньше. Ход агента последователен (один стрим за раз), Interlocked —
            // страховка от параллельного старта; при сбое захвата флаг откатывается.
            if (_holdSlot)
            {
                if (Interlocked.CompareExchange(ref _slotHeld, 1, 0) == 0)
                {
                    try
                    {
                        await AcquireSlotAsync(request.Observation, cancellationToken);
                        if (_agentId is not null)
                        {
                            _manager.Usage.Acquire(_agentId, _serverId, _gate.Capacity);
                        }
                    }
                    catch
                    {
                        // Захват не удался (таймаут/отмена) — откат флага, чтобы
                        // следующий стрим хода мог повторить попытку.
                        Interlocked.Exchange(ref _slotHeld, 0);
                        throw;
                    }
                }
                // Иначе слот уже удерживается с предыдущего стрима этого же хода —
                // переиспользуем, ничего не берём.
            }
            else
            {
                await AcquireSlotAsync(request.Observation, cancellationToken);
                if (_agentId is not null)
                {
                    _manager.Usage.Acquire(_agentId, _serverId, _gate.Capacity);
                }
            }

            // yield в try с catch запрещён (CS1626) — ведём enumerator вручную:
            // перехватываем ошибку стрима для классификации здоровья, успех
            // репортим после полного стрима, отмену (токен) считаем нейтральной.
            // Создание enumerator'а — ТОЖЕ в try: клиент может бросить
            // синхронно на вызове StreamAsync (тогда finally обязан отработать).
            using var remoteWait = _gateway && _agentId is not null
                ? new GatewayWait(_manager, _serverId, _agentId) : null;
            if (remoteWait is not null)
            {
                Action<int?> report = remoteWait.Update;
                if (request.Observation is { } observation) report += observation.GatewayPosition;
                request = request with { ReportGatewayPosition = report };
            }
            var completed = false;
            Exception? streamError = null;
            IAsyncEnumerator<LlmChunk>? enumerator = null;
            try
            {
                // Между выбором сервера и получением слота пользователь мог
                // переключить маршрут. Уже начатый поток не прерываем.
                if (!_manager.RouteAllows(_serverId) || _gateway && !_manager.IsCurrentEndpoint(Endpoint))
                    throw new InvalidOperationException("Маршрут изменён. Выберите сервер заново.");
                CheckServerPermission();
                request = request with { RetryAllowed = CanRetryOnServer };
                ReportRoute?.Invoke(_gateway ? $"{_serverId} (шлюз, совместимость)" : $"{_serverId} (напрямую)");
                // В прямом режиме и режиме совместимости нет ExactSlot.Begin.
                if (request.KeepDispatchUntilStepSaved)
                {
                    request.MarkDispatch?.Invoke(true);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CheckServerPermission();
                    }
                    catch
                    {
                        request.MarkDispatch?.Invoke(false);
                        throw;
                    }
                }
                request.Observation?.Dispatch(_serverId, request.Model, _gateway);
                try
                {
                    enumerator = _inner
                        .StreamAsync(request, cancellationToken)
                        .GetAsyncEnumerator(cancellationToken);
                }
                catch (Exception ex)
                {
                    // Синхронный бросок при создании стрима — реальный отказ
                    // (клиент может бросить на вызове StreamAsync), а не
                    // consumer-side; фиксируем для классификации здоровья (W3-3).
                    streamError = ex;
                    throw;
                }

                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync();
                    }
                    catch (Exception ex)
                    {
                        streamError = ex;
                        throw;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    yield return enumerator.Current;
                }

                completed = true;
            }
            finally
            {
                // Освобождение слота и health — ДО dispose и в собственном
                // try/finally (волна 3, W3-2/W3-3):
                // - исключение из DisposeAsync не должно пропускать Release
                //   (иначе слот течёт вечно и endpoint «насыщен» навсегда);
                // - исключение dispose не должно маскировать исходное исключение хода;
                // - отказ репортим ТОЛЬКО если исключение реально из стрима
                //   (MoveNextAsync): брошенный потребителем стрим (consumer-side
                //   исключение) нейтрален для здоровья endpoint'а (W3-3).
                try
                {
                    // За время отправки промпта последнее место мог занять другой клиент.
                    // Сначала блокируем новые аренды до свежей сводки шлюза,
                    // иначе следующий ожидающий тут же повторит тот же отказ.
                    var gatewayBusy = _gateway && streamError is LlmHttpStatusException
                        { StatusCode: 429, GatewayBusyRetryAfter: not null };
                    if (gatewayBusy)
                    {
                        _gate.UpdateRemoteCapacity(0, 0);
                        if (_holdSlot) ReleaseHeldSlot();
                    }

                    // SLOT_LIFETIME: при обычном ходе в holdSlot-режиме слот остаётся —
                    // он держится до конца хода (явный TurnSlotLease.Release по интенту).
                    // В per-stream режиме (holdSlot=false) снимаем аренду как раньше:
                    // исключение из DisposeAsync не должно пропускать Release
                    // (иначе «застывший» держатель в вечной занятости на дашборде).
                    if (!_holdSlot)
                    {
                        if (_agentId is not null)
                        {
                            _manager.Usage.Release(_agentId, _serverId);
                        }

                        _gate.Release();
                    }

                    // Health репортим в обоих режимах — на каждый стрим (успех/отказ
                    // endpoint'а независимы от того, держим ли слот между стримами).
                    if (completed)
                    {
                        _manager.ReportSuccess(_serverId);
                    }
                    else if (!gatewayBusy && streamError is not null && !cancellationToken.IsCancellationRequested)
                    {
                        // 4xx (кроме 408/429) — вина клиента, endpoint жив (P2-4).
                        if (streamError is not LlmHttpStatusException { IsClientError: true })
                        {
                            _manager.ReportFailure(_serverId);
                        }
                    }
                }
                finally
                {
                    if (enumerator is not null)
                    {
                        try
                        {
                            await enumerator.DisposeAsync();
                        }
                        catch (Exception)
                        {
                            // уборка best-effort: dispose стрима не ломает ход
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Аренда слота с таймаутом ожидания (волна 2, P2-6): насыщенный
        /// endpoint не должен вешать ход вечно — отказ с понятной ошибкой.
        /// </summary>
        private async Task AcquireSlotAsync(GenerationObservation? observation, CancellationToken cancellationToken)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(_manager.SlotWaitTimeout);
            try
            {
                var admission = _manager.AcquireForRouteAsync(_serverId, _gate, _slotPriority, _agentId, waitCts.Token);
                // Регистрация синхронна. Уведомляем UI вне обоих локов и только
                // при реальном ожидании, включая снятие по отмене или тайм-ауту.
                bool queued = !admission.IsCompleted;
                var started = queued ? Stopwatch.GetTimestamp() : 0;
                if (queued) _manager.NotifyQueueChanged();
                try { await admission; }
                finally
                {
                    if (queued)
                    {
                        observation?.LocalWait(Stopwatch.GetElapsedTime(started));
                        _manager.NotifyQueueChanged();
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SlotWaitTimeoutException(
                    $"Нет свободного слота на endpoint '{_serverId}' " +
                    $"за {_manager.SlotWaitTimeout.TotalSeconds:F0}с");
            }
        }

        /// <summary>
        /// Явное освобождение удерживаемого слота (holdSlot-режим, SLOT_LIFETIME).
        /// Вызывается из <see cref="TurnSlotLease.Release"/>, когда ход завершён и
        /// интент ясен. Идемпотентно: повторный вызов и вызов без удержания — no-op.
        /// Снимает аренду из учёта занятости и отпускает шлюз.
        /// </summary>
        public void ReleaseHeldSlot()
        {
            lock (_manager._gate) _manager._starting.Remove(this);
            // CompareExchange(0, 1): если слот удерживался (1) — ставим 0 и освобожаем.
            // Если не удерживался (0) — no-op (защита от двойного Release и от
            // Release без единого стрима).
            if (Interlocked.CompareExchange(ref _slotHeld, 0, 1) == 1)
            {
                if (_agentId is not null)
                {
                    _manager.Usage.Release(_agentId, _serverId);
                }

                _gate.Release();
            }
        }
    }
}
