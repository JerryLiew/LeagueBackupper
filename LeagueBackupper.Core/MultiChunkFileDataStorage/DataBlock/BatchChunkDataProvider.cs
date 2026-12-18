using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.Core.DataBlock;

/// <summary>Sequential consumer, source-ordered bounded prefetch. Only one consumer stream at a time.</summary>
public sealed class BatchChunkDataProvider : ChunkDataProvider
{
    private const int SlabSize = 4 * 1024 * 1024;
    private readonly ChunkDataProvider _source;
    private readonly Func<string, (string Archive, long Order)> _order;
    private readonly long _budget;
    private readonly List<byte[]> _slabs = new();
    private readonly Dictionary<string, (long Offset, long Length)> _cached = new(StringComparer.Ordinal);
    private IReadOnlyList<ChunkInfo> _requests = Array.Empty<ChunkInfo>();
    private int _cursor;
    private int _batchEnd;
    private long _allocated;

    public BatchChunkDataProvider(ChunkDataProvider source, long budget,
        Func<string, (string Archive, long Order)> order)
    {
        if (budget <= 0) throw new ArgumentOutOfRangeException(nameof(budget));
        _source = source; _budget = budget; _order = order;
    }

    public void Configure(IReadOnlyList<ChunkInfo> requests)
    {
        _requests = requests; _cursor = 0; _batchEnd = 0; _cached.Clear();
    }

    public override void Init(string patchVersion)
    {
        _source.Session = Session;
        _source.Init(patchVersion);
    }

    public override Stream OpenRead(string hash)
    {
        while (_cursor < _requests.Count && _requests[_cursor].Length == 0) _cursor++;
        if (_cursor >= _requests.Count || _requests[_cursor].Hash != hash)
            throw new InvalidOperationException("Batch consumer must follow configured manifest order.");
        if (_cursor >= _batchEnd) PrepareBatch();
        var request = _requests[_cursor++];
        if (_cached.TryGetValue(hash, out var entry))
        {
            PerformanceStatistics.Current?.Add("batch.cacheReferences");
            return new SliceStream(this, entry.Offset, entry.Length);
        }
        if (request.Length <= _budget) throw new InvalidDataException("Batch cache is missing a planned chunk.");
        PerformanceStatistics.Current?.Add("batch.oversizedStreamingChunks");
        return _source.OpenRead(hash);
    }

    private void PrepareBatch()
    {
        using var timing = PerformanceStatistics.Current?.Measure("extract.batchPrefetch");
        _cached.Clear();
        long size = 0;
        int end = _cursor;
        while (end < _requests.Count)
        {
            if ((end & 4095) == 0) Session?.Check();
            var chunk = _requests[end];
            if (chunk.Length < 0) throw new InvalidDataException("Negative chunk length.");
            if (chunk.Length == 0) { end++; continue; }
            if (_cached.TryGetValue(chunk.Hash, out var duplicate))
            {
                if (duplicate.Length != chunk.Length) throw new InvalidDataException("One chunk hash has conflicting lengths.");
                end++; continue;
            }
            if (chunk.Length > _budget)
            {
                if (end == _cursor) end++;
                break;
            }
            if (chunk.Length > _budget - size) break;
            _cached.Add(chunk.Hash, (size, chunk.Length));
            size += chunk.Length;
            end++;
        }
        _batchEnd = end;
        EnsureCapacity(size);
        PerformanceStatistics.Current?.Add("batch.count");
        PerformanceStatistics.Current?.Add("batch.uniqueChunks", _cached.Count);
        PerformanceStatistics.Current?.Add("batch.prefetchedBytes", size);
        PerformanceStatistics.Current?.Observe("batch.payloadSizes", size);
        var sorted = _cached.Select(pair => (pair.Key, pair.Value, Source: _order(pair.Key)))
            .OrderBy(item => item.Source.Archive, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Source.Order).ToArray();
        if (_source is IBulkChunkReader bulk)
        {
            bulk.ReadBatch(sorted.Select(item => (item.Key, item.Value.Length)).ToArray(), (hash, position, data) =>
            {
                long offset = _cached[hash].Offset + position;
                ReadOnlySpan<byte> remaining = data.Span;
                while (!remaining.IsEmpty)
                {
                    int slab = (int)(offset / SlabSize), within = (int)(offset % SlabSize);
                    int count = Math.Min(remaining.Length, _slabs[slab].Length - within);
                    remaining[..count].CopyTo(_slabs[slab].AsSpan(within, count));
                    offset += count; remaining = remaining[count..];
                }
            });
            return;
        }
        foreach (var item in sorted)
        {
            using Stream input = _source.OpenRead(item.Key);
            long offset = item.Value.Offset;
            long remaining = item.Value.Length;
            while (remaining > 0)
            {
                int slab = (int)(offset / SlabSize);
                int within = (int)(offset % SlabSize);
                int count = (int)Math.Min(remaining, _slabs[slab].Length - within);
                input.ReadExactly(_slabs[slab].AsSpan(within, count));
                offset += count; remaining -= count;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException($"Chunk {item.Key} exceeds its manifest length.");
        }
    }

    private void EnsureCapacity(long size)
    {
        while (_allocated < size)
        {
            Session?.Check();
            int length = (int)Math.Min(SlabSize, _budget - _allocated);
            _slabs.Add(new byte[length]);
            _allocated += length;
            PerformanceStatistics.Current?.Add("batch.allocatedPayloadBytes", length);
        }
    }

    private int Copy(long offset, Span<byte> buffer)
    {
        int total = 0;
        while (!buffer.IsEmpty)
        {
            int slab = (int)(offset / SlabSize), within = (int)(offset % SlabSize);
            int count = Math.Min(buffer.Length, _slabs[slab].Length - within);
            _slabs[slab].AsSpan(within, count).CopyTo(buffer);
            total += count; offset += count; buffer = buffer[count..];
        }
        return total;
    }

    public override bool TryGetDataBlockInfo(string hash, out DataBlockInfo? info) => _source.TryGetDataBlockInfo(hash, out info);
    public override List<DataBlockInfo> GetAllDataBlockInfo() => _source.GetAllDataBlockInfo();
    public override void Dispose()
    {
        _cached.Clear(); _slabs.Clear(); _allocated = 0;
        _source.Dispose();
    }

    private sealed class SliceStream(BatchChunkDataProvider owner, long start, long length) : Stream
    {
        private long _position;
        private bool _disposed;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int count = (int)Math.Min(buffer.Length, length - _position);
            owner.Copy(start + _position, buffer[..count]);
            _position += count;
            return count;
        }
        protected override void Dispose(bool disposing) { _disposed = true; base.Dispose(disposing); }
        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}