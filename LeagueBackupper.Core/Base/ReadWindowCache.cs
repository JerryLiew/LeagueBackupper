using LeagueBackupper.Core.Diagnostics;

namespace LeagueBackupper.Core;

/// <summary>Bounded, shared LRU budget for synchronous seekable read windows.</summary>
public sealed class ReadWindowCache
{
    public const int DefaultWindowSize = 256 * 1024;
    public const int DefaultInitialWindowSize = 8 * 1024;
    public const int DefaultCapacity = 8 * 1024 * 1024;
    private readonly int _maxWindows;
    private readonly LinkedList<Window> _lru = new();
    public int WindowSize { get; }
    public int InitialWindowSize { get; }
    public int AllocatedBytes => _lru.Count * WindowSize;

    public ReadWindowCache(int windowSize = DefaultWindowSize, int capacityBytes = DefaultCapacity,
        int initialWindowSize = DefaultInitialWindowSize)
    {
        if (windowSize <= 0 || capacityBytes < windowSize) throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        if (initialWindowSize <= 0) throw new ArgumentOutOfRangeException(nameof(initialWindowSize));
        WindowSize = windowSize;
        InitialWindowSize = Math.Min(initialWindowSize, windowSize);
        _maxWindows = capacityBytes / windowSize;
    }

    internal sealed class Window
    {
        public required byte[] Data;
        public required WindowedReadStream Owner;
        public LinkedListNode<Window> Node = null!;
    }

    internal Window Acquire(WindowedReadStream owner)
    {
        Window window;
        if (_lru.Count == _maxWindows)
        {
            window = _lru.First!.Value;
            _lru.RemoveFirst();
            window.Owner.InvalidateWindow();
            window.Owner = owner;
            PerformanceStatistics.Current?.Add("cache.evictions");
        }
        else
        {
            window = new Window { Owner = owner, Data = new byte[WindowSize] };
            PerformanceStatistics.Current?.Add("cache.allocatedWindowBytes", WindowSize);
        }
        window.Node = _lru.AddLast(window);
        return window;
    }

    internal void Touch(Window window)
    {
        _lru.Remove(window.Node);
        _lru.AddLast(window.Node);
    }

    internal void Release(Window window) => _lru.Remove(window.Node);
}

/// <summary>
/// One read-ahead window per stream; seeks within a window never reposition the
/// backing stream. Not thread-safe, matching the current ZIP provider pipeline.
/// </summary>
public sealed class WindowedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly ReadWindowCache _cache;
    private readonly bool _leaveOpen;
    private readonly long _length;
    private ReadWindowCache.Window? _window;
    private long _start;
    private int _valid;
    private long _position;
    private long _furthestWindowPosition;
    private int _windowServed;
    private int _fillSize;
    private bool _forwardOnly = true;
    private bool _disposed;

    public WindowedReadStream(Stream inner, ReadWindowCache cache, bool leaveOpen = false)
    {
        if (!inner.CanRead || !inner.CanSeek) throw new ArgumentException("A readable, seekable stream is required.", nameof(inner));
        _inner = inner; _cache = cache; _leaveOpen = leaveOpen;
        _length = inner.Length; _position = inner.Position;
        _fillSize = cache.InitialWindowSize;
    }

    internal void InvalidateWindow()
    {
        _window = null; _valid = 0; _windowServed = 0;
        _fillSize = _cache.InitialWindowSize;
    }
    private bool Contains(long position) => _window != null && position >= _start && position - _start < _valid;

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty || _position >= _length) return 0;
        int total = 0;
        while (!buffer.IsEmpty && _position < _length)
        {
            if (Contains(_position))
            {
                int offset = (int)(_position - _start);
                int count = Math.Min(buffer.Length, _valid - offset);
                if (_position < _furthestWindowPosition) _forwardOnly = false;
                _window!.Data.AsSpan(offset, count).CopyTo(buffer);
                _cache.Touch(_window);
                PerformanceStatistics.Current?.Add("cache.hitReads");
                PerformanceStatistics.Current?.Add("cache.servedBytes", count);
                _position += count; total += count; buffer = buffer[count..];
                _windowServed = (int)Math.Min(_valid, (long)_windowServed + count);
                _furthestWindowPosition = Math.Max(_furthestWindowPosition, _position);
                continue;
            }

            PerformanceStatistics.Current?.Add("cache.missReads");
            // Grow only after useful forward consumption to the exact window boundary.
            // An unrelated ZIP header must not inherit the previous large read-ahead.
            bool sequential = _window != null && _valid > 0 && _forwardOnly &&
                _position == _start + _valid && (long)_windowServed * 4 >= (long)_valid * 3;
            int requestedFill = sequential
                ? (int)Math.Min(_cache.WindowSize, (long)_fillSize * 2)
                : _cache.InitialWindowSize;
            if (_inner.Position != _position) _inner.Seek(_position, SeekOrigin.Begin);
            if (buffer.Length >= requestedFill)
            {
                int read = _inner.Read(buffer[..(int)Math.Min(buffer.Length, _length - _position)]);
                PerformanceStatistics.Current?.Add("cache.bypassReads");
                PerformanceStatistics.Current?.Add("cache.bypassBytes", read);
                PerformanceStatistics.Current?.Observe("cache.bypassReadSizes", read);
                _position += read;
                return total + read;
            }

            _window ??= _cache.Acquire(this);
            _cache.Touch(_window);
            _fillSize = requestedFill;
            _start = _position;
            _valid = 0;
            _windowServed = 0;
            _forwardOnly = true;
            _furthestWindowPosition = _start;
            int filled = _inner.Read(_window.Data.AsSpan(0, (int)Math.Min(_fillSize, _length - _position)));
            _valid = filled;
            PerformanceStatistics.Current?.Add("cache.fills");
            PerformanceStatistics.Current?.Add("cache.prefetchedBytes", filled);
            PerformanceStatistics.Current?.Add(sequential ? "cache.sequentialFills" : "cache.randomFills");
            PerformanceStatistics.Current?.Observe("cache.fillReadSizes", filled);
            if (filled == 0) break;
        }
        return total;
    }

    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 0 ? -1 : one[0];
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (position < 0) throw new IOException("Cannot seek before the start of the stream.");
        if (Contains(position)) PerformanceStatistics.Current?.Add("cache.inWindowSeeks");
        _position = position;
        return position;
    }

    public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }
    public override long Length => _length;
    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_window != null) { _cache.Release(_window); InvalidateWindow(); }
            if (!_leaveOpen) _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}