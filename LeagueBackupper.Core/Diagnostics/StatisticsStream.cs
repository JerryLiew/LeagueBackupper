using System.Diagnostics;

namespace LeagueBackupper.Core.Diagnostics;

// Wrap only synchronous stream APIs used by the current pipelines. In particular,
// override Span methods to avoid introducing Stream's fallback buffer/copy path.
internal sealed class StatisticsStream : Stream
{
    private readonly Stream _inner;
    private readonly PerformanceStatistics _owner;
    private readonly IoStatistics _statistics;
    private readonly bool _leaveOpen;
    private long _previousReadEnd = -1;
    private bool _disposed;

    public StatisticsStream(Stream inner, PerformanceStatistics owner, IoStatistics statistics, bool leaveOpen)
    {
        _inner = inner; _owner = owner; _statistics = statistics; _leaveOpen = leaveOpen;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        long position = CanSeek ? _inner.Position : -1;
        long start = Stopwatch.GetTimestamp();
        int read = _inner.Read(buffer, offset, count);
        _owner.Read(_statistics, count, read, position, _previousReadEnd, start);
        if (read > 0) _previousReadEnd = position + read;
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        long position = CanSeek ? _inner.Position : -1;
        long start = Stopwatch.GetTimestamp();
        int read = _inner.Read(buffer);
        _owner.Read(_statistics, buffer.Length, read, position, _previousReadEnd, start);
        if (read > 0) _previousReadEnd = position + read;
        return read;
    }

    public override int ReadByte()
    {
        long position = CanSeek ? _inner.Position : -1;
        long start = Stopwatch.GetTimestamp();
        int value = _inner.ReadByte();
        int read = value < 0 ? 0 : 1;
        _owner.Read(_statistics, 1, read, position, _previousReadEnd, start);
        if (read > 0) _previousReadEnd = position + read;
        return value;
    }

    public override void WriteByte(byte value)
    {
        long start = Stopwatch.GetTimestamp();
        _inner.WriteByte(value);
        _owner.Written(_statistics, 1, start);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        long start = Stopwatch.GetTimestamp();
        _inner.Write(buffer, offset, count);
        _owner.Written(_statistics, count, start);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        long start = Stopwatch.GetTimestamp();
        _inner.Write(buffer);
        _owner.Written(_statistics, buffer.Length, start);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long before = _inner.Position;
        long start = Stopwatch.GetTimestamp();
        long result = _inner.Seek(offset, origin);
        _statistics.SeekCalls++;
        Moved(before, result, start);
        return result;
    }

    private void Moved(long before, long after, long start)
    {
        if (before != after) _statistics.PositionChanges++;
        _statistics.SeekDistanceBytes += Math.Abs(after - before);
        _statistics.SeekMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    public override long Position
    {
        get => _inner.Position;
        set
        {
            long before = _inner.Position;
            long start = Stopwatch.GetTimestamp();
            _inner.Position = value;
            _statistics.PositionAssignments++;
            Moved(before, _inner.Position, start);
        }
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override void Flush() => _inner.Flush();
    public override void SetLength(long value) => _inner.SetLength(value);
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            long start = Stopwatch.GetTimestamp();
            try { if (!_leaveOpen) _inner.Dispose(); }
            finally
            {
                _statistics.Disposals++;
                _statistics.DisposeMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        base.Dispose(disposing);
    }
}