using System.Diagnostics;

namespace LeagueBackupper.Core;

public enum TransferPhase { Preparing, Hashing, Indexing, BackingUp, Restoring, Validating, Publishing, Completed, Verifying }

/// <summary>Logical file bytes for the current phase, not physical disk traffic.</summary>
public sealed record TransferProgress(TransferPhase Phase, int Files, int TotalFiles, long Bytes, long TotalBytes,
    TimeSpan Elapsed, TimeSpan PhaseElapsed)
{
    public double BytesPerSecond => PhaseElapsed.TotalSeconds > 0 ? Bytes / PhaseElapsed.TotalSeconds : 0;
}

/// <summary>One synchronous pipeline invocation. Progress handlers run on its worker thread.</summary>
public sealed class TransferSession
{
    private const int Ready = 0, Running = 1, Stopping = 2, Publishing = 3;
    private int _state;
    private readonly Stopwatch _clock = new();
    private TimeSpan _phaseStart, _next;
    private long _bytes, _total, _fileStart;
    private int _files, _count;
    private TransferPhase _phase;
    public event Action<TransferProgress>? ProgressChanged;
    public bool CanStop => Volatile.Read(ref _state) == Running;
    public bool StopRequested => Volatile.Read(ref _state) == Stopping;
    public bool TryStop() => Interlocked.CompareExchange(ref _state, Stopping, Running) == Running;
    internal void Check() { if (StopRequested) throw new OperationCanceledException(); }

    internal void Start()
    {
        if (Interlocked.CompareExchange(ref _state, Running, Ready) != Ready)
            throw new InvalidOperationException("A transfer session cannot be reused.");
        _clock.Start();
        Phase(TransferPhase.Preparing);
    }

    internal void Phase(TransferPhase phase, int count = 0, long bytes = 0)
    {
        Check();
        _phase = phase;
        _phaseStart = _clock.Elapsed;
        _files = 0;
        _bytes = _fileStart = 0;
        _count = count;
        _total = bytes;
        Report(true);
        Check();
    }

    internal void Advance(long length)
    {
        Check();
        _bytes += length;
        Report(false);
    }

    internal void FileDone(long length)
    {
        _files++;
        _bytes = _fileStart += length;
        Report(_files == _count);
        Check();
    }

    // The last cancellation checkpoint and the start of publication are mutually exclusive.
    internal void Publish()
    {
        if (Interlocked.CompareExchange(ref _state, Publishing, Running) != Running) Check();
        _phase = TransferPhase.Publishing;
        Report(true);
    }

    internal void Complete()
    {
        _phase = TransferPhase.Completed;
        Report(true);
    }

    private void Report(bool force)
    {
        if (ProgressChanged is not { } notify) return;
        var elapsed = _clock.Elapsed;
        if (!force && elapsed < _next) return;
        _next = elapsed + TimeSpan.FromMilliseconds(250);
        notify(new(_phase, _files, _count, _bytes, _total, elapsed, elapsed - _phaseStart));
    }
}

// Only used for the sequential hashing/validation consumers; source ownership stays with the caller.
internal sealed class TransferReadStream(Stream source, TransferSession session) : Stream
{
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        session.Check();
        int read = source.Read(buffer);
        session.Advance(read);
        return read;
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => source.Length;
    public override long Position { get => source.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}