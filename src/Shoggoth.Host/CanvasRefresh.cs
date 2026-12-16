using Shoggoth.Core.Events;

namespace Shoggoth.Host;

/// <summary>Первое изменение сразу, остальные одним вызовом на границе интервала.</summary>
public sealed class CanvasRefresh(TimeSpan interval, Action refresh, TimeProvider? clock = null) : IDisposable
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _sync = new();
    private long? _last;
    private ITimer? _pending;
    private bool _disposed;

    public void Request()
    {
        lock (_sync)
        {
            if (_disposed || _pending is not null) return;
            var now = _clock.GetTimestamp();
            if (_last is long last && _clock.GetElapsedTime(last, now) < interval)
            {
                var delay = interval - _clock.GetElapsedTime(last, now);
                _pending = _clock.CreateTimer(OnTimer, null, delay, Timeout.InfiniteTimeSpan);
                return;
            }
            _last = now;
        }
        SafeEvents.Invoke(refresh);
    }

    private void OnTimer(object? state)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _pending?.Dispose();
            _pending = null;
        }
        // Таймер может сработать немного раньше срока.
        Request();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _pending?.Dispose();
            _pending = null;
        }
    }
}
