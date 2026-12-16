namespace Shoggoth.Core.Slots;

/// <summary>
/// Приоритетный шлюз «серверных слотов» (DESIGN.md §5.2): ограниченное число
/// одновременных аренд (ёмкость = MaxParallel endpoint'а). Ожидающие становятся
/// в очередь по приоритету: выше <see cref="Waiter.Priority"/> — раньше, при
/// равном — FIFO (поSEQ). Когда слотов не хватает, агенты с большим SlotPriority
/// обслуживаются первыми (решение владельца, 2026-12-10).
/// </summary>
public sealed class PriorityGate
{
    private readonly object _sync = new();
    private readonly List<Waiter> _waiters = [];
    private int _active;
    private int _capacity;
    private int _nextSeq;

    public PriorityGate(int capacity) => _capacity = Math.Max(1, capacity);

    internal Action? OnRelease { get; set; }

    // Диспетчер получает аренду одновременно с физическим устройством.
    // Нельзя обойти очередь или ждать под блокировкой диспетчера.
    internal bool TryAcquire()
    {
        lock (_sync)
        {
            if (_active >= _capacity || _waiters.Count != 0) return false;
            _active++;
            return true;
        }
    }

    // Устойчивая сортировка сохраняет порядок регистрации при равных приоритетах.
    internal static IEnumerable<T> ByPriority<T>(IEnumerable<T> queue, Func<T, int> priority) =>
        queue.OrderByDescending(priority);

    /// <summary>
    /// Максимум одновременных аренд (меняется на горячую). Рост ёмкости
    /// немедленно будит ожидающих — иначе агенты висят в очереди, пока
    /// кто-нибудь случайно не освободит слот.
    /// </summary>
    public int Capacity
    {
        get { lock (_sync) return _capacity; }
        set
        {
            lock (_sync)
            {
                _capacity = Math.Max(1, value);
                while (_active < _capacity && _waiters.Count > 0)
                {
                    CompleteNext();
                }
            }
        }
    }

    // Удалённая очередь может быть полностью занята другими клиентами.
    // Уже выданные аренды не прерываем и не вычитаем их повторно из free.
    internal void UpdateRemoteCapacity(int total, int free)
    {
        lock (_sync)
        {
            _capacity = Math.Min(total, _active + free);
            while (_active < _capacity && _waiters.Count > 0)
            {
                CompleteNext();
            }
        }
    }

    /// <summary>Отклоняет ожидающих, сохраняя выданные аренды.</summary>
    internal void RejectWaiters()
    {
        lock (_sync)
        {
            foreach (var waiter in _waiters)
            {
                waiter.TaskSource.TrySetException(
                    new InvalidOperationException("Маршрут изменён. Выберите сервер заново."));
            }
            _waiters.Clear();
        }
    }

    /// <summary>Сколько аренд сейчас занято.</summary>
    public int Active
    {
        get { lock (_sync) return _active; }
    }

    /// <summary>Сколько агентов ждут слот.</summary>
    public int WaitCount
    {
        get { lock (_sync) return _waiters.Count; }
    }

    /// <summary>
    /// Забрать аренду. Если ёмкость исчерпана — ждать в очереди приоритета
    /// (до отмены cancellationToken). Отмена в очереди аренду не потребляет;
    /// гонка «отмена vs выдача» обрабатывается возвратом аренды.
    /// </summary>
    public Task AcquireAsync(int priority, CancellationToken cancellationToken = default) =>
        AcquireAsync(priority, null, cancellationToken);

    internal async Task AcquireAsync(int priority, string? agentId, CancellationToken cancellationToken)
    {
        // Уже отменённый токен — аренду не потребляет (v2/W3-15): fast-path
        // раньше игнорировал это и выдавал слот отменённому ходу.
        cancellationToken.ThrowIfCancellationRequested();

        Waiter waiter;
        lock (_sync)
        {
            if (_active < Capacity)
            {
                _active++;
                return;
            }

            waiter = new Waiter(priority, _nextSeq++, agentId);
            _waiters.Add(waiter);
        }

        try
        {
            await waiter.TaskSource.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                // При смене маршрута ожидающий мог быть снят без выдачи аренды.
                if (!_waiters.Remove(waiter) && waiter.TaskSource.Task.IsCompletedSuccessfully)
                {
                    // Выдача успела обогнать отмену: аренда потреблена — вернуть её.
                    _active--;
                    CompleteNext();
                }
            }

            throw;
        }
    }

    /// <summary>Отпустить аренду (передана следующему ожидающему, если есть).</summary>
    public void Release()
    {
        lock (_sync)
        {
            // Аудит: защита от двойного освобождения. Без guard'а лишний Release
            // уводит _active в минус, и endpoint «никогда не насыщается»
            // (ёмкость кажется безграничной). Release допустим только после Acquire.
            if (_active <= 0)
            {
                return;
            }

            _active--;
            CompleteNext();
        }
        OnRelease?.Invoke();
    }

    /// <summary>
    /// Выдать аренду лучшему ожидающему (наибольший приоритет, затем старейший).
    /// Вызывается под _sync; continuations — асинхронные (не под локом).
    /// </summary>
    private void CompleteNext()
    {
        if (_waiters.Count == 0 || _active >= _capacity)
        {
            return;
        }

        var best = _waiters[0];
        foreach (var waiter in _waiters)
        {
            if (waiter.Precedes(best))
            {
                best = waiter;
            }
        }

        _waiters.Remove(best);
        _active++; // аренда передана выдающемуся
        best.TaskSource.TrySetResult();
    }

    // Используем тот же порядок, что при выдаче слота, в том числе после прихода
    // более приоритетного агента. Учитываем и фоновые запросы без agentId.
    internal int? PositionOf(string agentId)
    {
        lock (_sync)
        {
            var target = _waiters.Find(w => w.AgentId == agentId);
            if (target is null) return null;
            return 1 + _waiters.Count(w => w.Precedes(target));
        }
    }

    private sealed class Waiter(int priority, int seq, string? agentId)
    {
        public string? AgentId { get; } = agentId;

        public bool Precedes(Waiter other) => Priority > other.Priority
            || (Priority == other.Priority && Seq < other.Seq);

        public int Priority { get; } = priority;

        public int Seq { get; } = seq;

        public TaskCompletionSource TaskSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
