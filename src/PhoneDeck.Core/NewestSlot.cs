namespace PhoneDeck.Core;

/// <summary>
/// Hands items from one thread to another, keeping only the newest: a video frame that is still
/// waiting when the next one arrives is worth nothing. Items passed over are disposed.
/// </summary>
public sealed class NewestSlot<T> : IDisposable where T : class, IDisposable
{
    private readonly object _gate = new();
    private T? _item;
    private Exception? _error;
    private bool _closed;
    private int _dropped;

    public void Put(T item)
    {
        T? old;
        lock (_gate)
        {
            if (_closed) old = item;
            else
            {
                old = _item;
                _item = item;
                if (old is not null) _dropped++;
                Monitor.Pulse(_gate);
            }
        }
        old?.Dispose();
    }

    /// <summary>The producer stopped; the next <see cref="Take"/> throws the reason.</summary>
    public void Fail(Exception error)
    {
        lock (_gate)
        {
            _error ??= error;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>The newest item, now the caller's to dispose, or null when none came in time.</summary>
    public T? Take(int timeoutMs)
    {
        lock (_gate)
        {
            if (_item is null && _error is null && !_closed) Monitor.Wait(_gate, timeoutMs);
            if (_error is { } error) throw new InvalidOperationException(error.Message, error);
            var item = _item;
            _item = null;
            return item;
        }
    }

    /// <summary>How many items were passed over since the last call.</summary>
    public int TakeDropped()
    {
        lock (_gate)
        {
            var dropped = _dropped;
            _dropped = 0;
            return dropped;
        }
    }

    public void Dispose()
    {
        T? item;
        lock (_gate)
        {
            _closed = true;
            item = _item;
            _item = null;
            Monitor.PulseAll(_gate);
        }
        item?.Dispose();
    }
}
