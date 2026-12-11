namespace MultiTrackPlayer.Engine.Diagnostics;

/// <summary>ファイルI/Oを呼出元・スレッドプールから分離する有界FIFO。異常ログ用の予約枠を持つ。</summary>
internal sealed class DiagnosticLogQueue<T> : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<T> _items = new();
    private readonly AutoResetEvent _ready = new(false);
    private readonly Action<T> _write;
    private readonly Action _maintain;
    private readonly Thread _thread;
    private readonly int _capacity, _reserve;
    private bool _busy, _stopping, _maintenancePending;
    private long _dropped;

    internal DiagnosticLogQueue(Action<T> write, Action maintain, int capacity = 4096, int reserve = 256)
    {
        _write = write; _maintain = maintain; _capacity = capacity; _reserve = reserve;
        _thread = new Thread(Run) { IsBackground = true, Name = "Diagnostic log writer" };
        _thread.Start();
    }

    internal bool TryWrite(T item, bool critical = false)
    {
        lock (_gate)
        {
            if (_stopping || _items.Count >= _capacity + (critical ? _reserve : 0))
            {
                Interlocked.Increment(ref _dropped);
                return false;
            }
            _items.Enqueue(item);
            _ready.Set();
            return true;
        }
    }

    internal long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);
    internal void ReportDropped(Func<long, bool> report)
    {
        long count = TakeDropped();
        if (count > 0 && !report(count)) Interlocked.Add(ref _dropped, count);
    }
    internal void Wake()
    {
        lock (_gate) { if (!_stopping) { _maintenancePending = true; _ready.Set(); } }
    }

    internal bool Flush(TimeSpan timeout)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        lock (_gate)
        {
            while (_busy || _items.Count != 0 || _maintenancePending)
            {
                var remaining = timeout - timer.Elapsed;
                if (remaining <= TimeSpan.Zero) return false;
                Monitor.Wait(_gate, remaining);
            }
            return true;
        }
    }

    private void Run()
    {
        try { RunCore(); }
        finally { _ready.Dispose(); }
    }

    private void RunCore()
    {
        while (true)
        {
            _ready.WaitOne();
            while (true)
            {
                T item = default!;
                bool hasItem;
                lock (_gate)
                {
                    hasItem = _items.Count != 0;
                    if (!hasItem && !_maintenancePending)
                    {
                        if (_stopping) return;
                        break;
                    }
                    if (hasItem) item = _items.Dequeue();
                    _maintenancePending = false;
                    _busy = true;
                }
                try { if (hasItem) _write(item); }
                catch { /* 診断の失敗でプロセスを落とさない。 */ }
                finally
                {
                    try { _maintain(); } catch { }
                    lock (_gate) { _busy = false; Monitor.PulseAll(_gate); }
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            _ready.Set();
        }
        // I/Oが戻らない場合も無期限に待たせない。イベントはワーカー終了時に破棄する。
        _thread.Join(TimeSpan.FromMilliseconds(500));
    }
}
