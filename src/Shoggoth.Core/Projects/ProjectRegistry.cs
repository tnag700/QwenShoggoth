using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;

namespace Shoggoth.Core.Projects;

/// <summary>
/// Реестр проектов (PROJECTS.md): жизненный цикл контейнеров (создание /
/// переключение / переименование / удаление), резолв «агент → проект»,
/// активный проект. Сборка контейнеров — фабрика, инжектится композиционным
/// корнем (Host); реестр знает только типы Core.
///
/// Пауза/возобновление — решение владельца 2026-12-11: переключение ставит
/// предыдущий проект на паузу (ходы отменяются, wake-цикл останавливается),
/// возврат — возобновление. Архивации нет: проект либо существует, либо
/// удаляется вместе с чатами.
/// </summary>
public sealed class ProjectRegistry
{
    private readonly IProjectStore _store;
    private readonly Func<Project, ProjectContainer> _factory;
    private readonly object _gate = new();
    private readonly Dictionary<string, ProjectContainer> _containers = new(StringComparer.Ordinal);

    private ProjectContainer? _active;
    private CancellationToken _hostToken;

    /// <summary>Активный проект сменился (пауза/возобновление/создание/удаление).</summary>
    public event Action? ActiveChanged;

    /// <summary>Состав проектов изменился (создание/удаление/переименование).</summary>
    public event Action? ContainersChanged;

    public ProjectRegistry(
        IProjectStore store,
        Func<Project, ProjectContainer> factory)
    {
        _store = store;
        _factory = factory;
    }

    public ProjectContainer? Active
    {
        get { lock (_gate) return _active; }
    }

    /// <summary>Смена активного проекта и запись из открытой карточки не могут пересечься.</summary>
    public void ChangeDecision(DecisionForm form, DecisionEdit edit) =>
        ChangeDecision(form, edit, out _);

    public void ChangeDecision(DecisionForm form, DecisionEdit edit, out string? journalWarning)
    {
        lock (_gate)
        {
            if (_active is null || _active.IsDeleted)
                throw new InvalidOperationException("Проект закрыт.");
            var change = _active.Kanban.ChangeDecision(form, edit);
            journalWarning = change.JournalWarning;
            if (!change.Changed) return;
        }
        // Обработчики интерфейса вызываем вне обеих блокировок.
        form.Owner.NotifyDecisionChanged();
        if (journalWarning is not null) System.Diagnostics.Trace.TraceWarning(journalWarning);
    }

    public IReadOnlyList<ProjectContainer> Containers
    {
        get { lock (_gate) return _containers.Values.ToList(); }
    }

    public void WithActiveProject(ProjectContainer owner, Action action)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(owner, _active) || owner.IsDeleted ||
                !ReferenceEquals(_containers.GetValueOrDefault(owner.Project.Id), owner))
                throw new InvalidOperationException("Проект сменился или удалён. Запись отменена.");
            action();
        }
    }

    /// <summary>Токен хоста для wake-циклов (shutdown отменяет ходы штатно, D-9).</summary>
    public void SetHostToken(CancellationToken token)
    {
        lock (_gate) _hostToken = token;
    }

    /// <summary>
    /// Стартовая загрузка: собрать контейнеры из индекса, выбрать активный
    /// (последний активированный по LastActiveAt; при равенстве — первый по id),
    /// зафиксировать статусы в индексе. Wake-цикл НЕ запускается — хост вызывает
    /// <see cref="StartActiveWakeLoop"/> после RestoreSessions и бустрапа
    /// директоров (иначе wake для ещё не восстановленных сессий пуст).
    /// </summary>
    /// <returns>Число загруженных проектов.</returns>
    public int LoadAll()
    {
        lock (_gate)
        {
            _containers.Clear();
            foreach (var project in _store.LoadAll())
            {
                _containers[project.Id] = _factory(project);
            }

            if (_containers.Count == 0)
            {
                _active = null;
                return 0;
            }

            var active = _containers.Values
                .OrderByDescending(c => c.Project.LastActiveAt ?? DateTimeOffset.MinValue)
                .ThenBy(c => c.Project.Id, StringComparer.Ordinal)
                .First();

            _active = active;
            PersistStatuses(active.Project.Id);
            return _containers.Count;
        }
    }

    /// <summary>Запустить wake-цикл активного проекта (после бутстрапа хоста).</summary>
    public void StartActiveWakeLoop()
    {
        lock (_gate)
        {
            _active?.StartWakeLoop(_hostToken);
        }
    }

    /// <summary>
    /// Создать проект: контейнер через фабрику → индекс → бустрап директора → сделать
    /// активным (предыдущий — на паузу). Имя задано → user (авто-именование не
    /// тронет); пустое → временное «Проект N» (nameSource: pending — переименует
    /// авто-именование, PROJECTS.md «Именование», волна 4).
    /// </summary>
    public ProjectContainer Create(string? name = null)
    {
        lock (_gate)
        {
            var hasName = !string.IsNullOrWhiteSpace(name);
            var project = new Project
            {
                Id = Project.NewId(),
                Name = hasName ? name!.Trim() : NextProvisionalName(),
                NameSource = hasName ? ProjectNameSource.User : ProjectNameSource.Pending,
                Status = ProjectStatus.Paused,
            };

            var container = _factory(project);
            _containers[project.Id] = container;
            _store.Save(project);

            EnsureDirector(container);
            SetActive(project.Id);
            ContainersChanged?.Invoke();
            return container;
        }
    }

    /// <summary>
    /// Применить авто-сгенерированное имя (джоба project_name, PROJECTS.md
    /// «Именование»): только если проект ещё ждёт именования (nameSource:
    /// pending) — переименование пользователя выигрывает (джоба завершится
    /// тихо, false).
    /// </summary>
    public bool ApplyAutoName(string projectId, string name)
    {
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out var container)
                || container.Project.NameSource != ProjectNameSource.Pending)
            {
                return false;
            }

            var previousName = container.Project.Name;
            container.Project.Name = name;
            container.Project.NameSource = ProjectNameSource.Auto;
            try
            {
                _store.Save(container.Project);
            }
            catch
            {
                // Не выдаём несохранённое имя за уже применённое при повторе той же джобы.
                container.Project.Name = previousName;
                container.Project.NameSource = ProjectNameSource.Pending;
                throw;
            }
            ContainersChanged?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Переименовать проект. Имя пользователя всегда выигрывает у авто-
    /// именования (nameSource → user; PROJECTS.md «Именование»).
    /// </summary>
    public bool Rename(string projectId, string name)
    {
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out var container))
            {
                return false;
            }

            container.Project.Name = name;
            container.Project.NameSource = ProjectNameSource.User;
            _store.Save(container.Project);
            ContainersChanged?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Переключить активный проект: предыдущий — на паузу (ходы отменяются,
    /// wake-цикл останавливается), новый — возобновить (wake-цикл + агенты
    /// с непустым inbox). Статусы персистятся в индексе.
    /// </summary>
    public bool SetActive(string projectId)
    {
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out var target))
            {
                return false;
            }

            if (ReferenceEquals(_active, target))
            {
                return true;
            }

            _active?.Pause();

            _active = target;
            target.Project.LastActiveAt = DateTimeOffset.UtcNow;
            PersistStatuses(projectId);
            target.Resume(_hostToken);
            ActiveChanged?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Таймаут ожидания затихания ходов при удалении (тот же горизонт,
    /// что и у AgentSupervisor.Kill): дальше — best effort, персист
    /// запоздалых ходов глушится ClosePersistence.
    /// </summary>
    private static readonly TimeSpan DeleteQuiesceTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Удалить проект вместе с данными (решение владельца 2026-12-11: чаты,
    /// борд, закреплённые файлы, ворктри). Пауза → затихание → каталоги → индекс.
    /// Git-ветки (task/*, agents/*) остаются в репозитории: несолитая работа
    /// видна оператору (философия D-5). Если удалён активный — переключение
    /// на следующий (по LastActiveAt); проектов не осталось — Active = null.
    /// Сбой удаления каталога бросается наружу: индекс не тронут, повтор
    /// безопасен.
    ///
    /// Асинхронность — ради затихания: Pause лишь ЗАПРАШИВАЕТ отмену ходов,
    /// их finally-блоки дописывают персистентность. Удаление каталогов до
    /// завершения ходов восставило бы их записями (AtomicFile/AppendText
    /// создают каталог) — «зомби-каталог» удалённого проекта. Поэтому:
    /// пауза → ждём идущие ходы (ограниченно) → закрываем персистентность
    /// (записи стора становятся no-op) → удаляем каталоги и индекс.
    /// </summary>
    public async Task<bool> DeleteAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ProjectContainer container;
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out container!))
            {
                return false;
            }

            container.Pause();
            // До удаления каталогов контейнер ещё жив в реестре —
            // конкурентный SetActive не должен возбудить его wake-цикл.
            container.MarkDeleted();
        }

        // Затихание вне лока (ожидание асинхронно; lock не переживёт await).
        await container.Supervisor.WaitForTurnsToEndAsync(
            DeleteQuiesceTimeout, cancellationToken);
        container.ClosePersistence?.Invoke();

        lock (_gate)
        {
            DeleteDirectoryIfExists(container.ProjectDir);
            DeleteDirectoryIfExists(container.WorkspaceDir);

            _store.Delete(projectId);
            _containers.Remove(projectId);

            if (ReferenceEquals(_active, container))
            {
                _active = null;
                var next = _containers.Values
                    .OrderByDescending(c => c.Project.LastActiveAt ?? DateTimeOffset.MinValue)
                    .ThenBy(c => c.Project.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (next is not null)
                {
                    SetActive(next.Project.Id);
                }
            }

            ContainersChanged?.Invoke();
        }

        // ЭК2: почистить висящие регистрации git-ворктри — каталоги workspaces/<id>
        // уже снесены выше, а .git/worktrees/<hash> в репозиториях остался бы.
        // Prune best-effort (GitWorkspace глотает сбой по репо), вне лока (async).
        await container.Git.PruneWorktreesAsync(cancellationToken);

        return true;
    }

    /// <summary>
    /// Резолв «агент → проект» (тулзы, detach-уведомления, резолв вложений):
    /// сессия ищется по живым сессиям контейнеров. Null — агент не найден.
    /// </summary>
    public ProjectContainer? FindByAgent(AgentId agentId)
    {
        lock (_gate)
        {
            foreach (var container in _containers.Values)
            {
                if (container.Supervisor.FindSession(agentId) is not null)
                {
                    return container;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Бустрап директора по всем проектам: если у супервайзера нет директора,
    /// а профиль есть — заспавнить (перенос логики Program.cs; вызывается
    /// хостом после RestoreSessions и при создании проекта).
    /// </summary>
    public void EnsureDirectors()
    {
        lock (_gate)
        {
            foreach (var container in _containers.Values)
            {
                EnsureDirector(container);
            }
        }
    }

    private void EnsureDirector(ProjectContainer container)
    {
        var supervisor = container.Supervisor;
        if (supervisor.DirectorId is null
            && supervisor.ProfileIds.Contains(DefaultProfiles.Director, StringComparer.Ordinal))
        {
            supervisor.Spawn(DefaultProfiles.Director, "Директор", persistent: true);
        }
    }

    /// <summary>
    /// Временное имя «Проект N» (N ≈ число проектов + 1), но первый N, НЕ
    /// занятый существующими проектами: счётчик по <c>_containers.Count</c>
    /// после удаления давал дубликаты («Проект 1», «Проект 2» → удалить
    /// первый → новый снова «Проект 2» — в сайдбаре два одноимённых).
    /// </summary>
    private string NextProvisionalName()
    {
        var taken = new HashSet<string>(
            _containers.Values.Select(c => c.Project.Name), StringComparer.Ordinal);
        var n = _containers.Count + 1;
        while (taken.Contains($"Проект {n}"))
        {
            n++;
        }

        return $"Проект {n}";
    }

    private void PersistStatuses(string activeId)
    {
        foreach (var (id, container) in _containers)
        {
            var status = id == activeId ? ProjectStatus.Active : ProjectStatus.Paused;
            if (container.Project.Status != status)
            {
                container.Project.Status = status;
                _store.Save(container.Project);
            }
        }
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }
    }
}
