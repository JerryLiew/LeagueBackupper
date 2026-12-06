using LeagueBackupper.Core.MultiChunkFile;

namespace LeagueBackupper.Core;

/// <summary>
/// Reconstructs a file in manifest order with at most one open chunk stream.
/// Opening a ZIP entry can reposition its archive: defer that work until the
/// corresponding bytes are needed, rather than opening all entries up front.
/// </summary>
public sealed class SequentialChunkStream : Stream
{
    private readonly IReadOnlyList<ChunkInfo> _chunks;
    private readonly Func<string, Stream> _openChunk;
    private readonly long _length;
    private Stream? _current;
    private int _index;
    private long _remaining;
    private long _position;
    private bool _disposed;

    public SequentialChunkStream(IReadOnlyList<ChunkInfo> chunks, Func<string, Stream> openChunk, long length)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(openChunk);
        long total = 0;
        foreach (var chunk in chunks)
        {
            if (chunk.Length < 0) throw new InvalidDataException("Negative chunk length in manifest.");
            total = checked(total + chunk.Length);
        }
        if (total != length) throw new InvalidDataException("Chunk lengths do not match the file length.");
        _chunks = chunks;
        _openChunk = openChunk;
        _length = length;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int total = 0;
        while (!buffer.IsEmpty && _index < _chunks.Count)
        {
            if (_current == null)
            {
                var chunk = _chunks[_index];
                if (chunk.Length == 0)
                {
                    _index++;
                    continue;
                }
                _current = _openChunk(chunk.Hash);
                _remaining = chunk.Length;
            }

            int read;
            try
            {
                read = _current.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
                if (read == 0)
                    throw new EndOfStreamException($"Chunk {_chunks[_index].Hash} ended with {_remaining} bytes remaining.");
            }
            catch
            {
                CloseCurrent();
                throw;
            }

            total += read;
            _position += read;
            _remaining -= read;
            buffer = buffer[read..];
            if (_remaining == 0)
            {
                CloseCurrent();
                _index++;
            }
        }
        return total;
    }

    private void CloseCurrent()
    {
        Stream? current = _current;
        _current = null;
        current?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            CloseCurrent();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}