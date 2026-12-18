using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;

namespace LeagueBackupper.Core.Pack;

public interface IBulkChunkReader
{
    void ReadBatch(IReadOnlyList<(string Hash, long Length)> chunks, Action<string, long, ReadOnlyMemory<byte>> receive);
}

public sealed class PackChunkDataProvider : ChunkDataProvider, IBulkChunkReader
{
    private readonly string _folder;
    private readonly long _maxGap;
    private readonly long _gapBudget;
    public PackChunkDataProvider(string folder, int maxGapKiB = 256)
    {
        if (maxGapKiB < 0 || maxGapKiB > 4096) throw new ArgumentOutOfRangeException(nameof(maxGapKiB));
        _folder = folder;
        _maxGap = maxGapKiB * 1024L;
        _gapBudget = Math.Min(4L * 1024 * 1024, _maxGap * 8);
    }
    private readonly Dictionary<string, (PackFile File, PackEntry Entry)> _index = new(StringComparer.Ordinal);
    private readonly List<PackFile> _files = new();
    private byte[]? _transfer;
    private const int TransferSize = 8 * 1024 * 1024;

    public override void Init(string patchVersion)
    {
        using var timing = PerformanceStatistics.Current?.Measure("pack.providerInit");
        try
        {
            foreach (string path in Directory.EnumerateFiles(_folder, "*.lbp").Order(StringComparer.OrdinalIgnoreCase))
            {
                Session?.Check();
                var file = new PackFile(path);
                _files.Add(file);
                foreach (var entry in file.Entries)
                    if (!_index.TryAdd(entry.Hash, (file, entry)))
                        throw new InvalidDataException($"Duplicate chunk in Pack repository: {entry.Hash}");
                PerformanceStatistics.Current?.Add("pack.filesLoaded");
                PerformanceStatistics.Current?.Add("pack.indexEntries", file.Entries.Count);
            }
        }
        catch { Dispose(); throw; }
    }

    public (string Archive, long Order) GetReadOrder(string hash)
    {
        var item = _index[hash];
        return (item.File.Path, item.Entry.Offset);
    }

    public override Stream OpenRead(string hash)
    {
        var item = _index[hash];
        PerformanceStatistics.Current?.Add("pack.chunkStreamsOpened");
        return item.File.Open(item.Entry);
    }

    public void ReadBatch(IReadOnlyList<(string Hash, long Length)> chunks, Action<string, long, ReadOnlyMemory<byte>> receive)
    {
        using var timing = PerformanceStatistics.Current?.Measure("pack.bulkRead");
        _transfer ??= new byte[TransferSize];
        int i = 0;
        while (i < chunks.Count)
        {
            Session?.Check();
            var first = Resolve(chunks[i]);
            if (first.Entry.Length > TransferSize)
            {
                using var input = first.File.Open(first.Entry);
                long offset = 0;
                while (offset < first.Entry.Length)
                {
                    Session?.Check();
                    int count = (int)Math.Min(_transfer.Length, first.Entry.Length - offset);
                    input.ReadExactly(_transfer.AsSpan(0, count));
                    receive(first.Entry.Hash, offset, _transfer.AsMemory(0, count));
                    offset += count;
                }
                PerformanceStatistics.Current?.Add("pack.largeChunkReads");
                i++;
                continue;
            }

            long start = first.Entry.Offset, end = start + first.Entry.Length, gaps = 0;
            int next = i + 1;
            while (next < chunks.Count)
            {
                var candidate = Resolve(chunks[next]);
                long gap = candidate.Entry.Offset - end;
                long newEnd = candidate.Entry.Offset + candidate.Entry.Length;
                if (!ReferenceEquals(candidate.File, first.File) || gap < 0 || gap > _maxGap ||
                    gaps + gap > _gapBudget || newEnd - start > TransferSize) break;
                gaps += gap; end = newEnd; next++;
            }
            first.File.ReadExactlyAt(start, _transfer.AsSpan(0, (int)(end - start)));
            PerformanceStatistics.Current?.Add("pack.mergedRanges");
            PerformanceStatistics.Current?.Add("pack.mergedChunks", next - i);
            PerformanceStatistics.Current?.Add("pack.gapBytes", gaps);
            for (; i < next; i++)
            {
                var entry = _index[chunks[i].Hash].Entry;
                receive(entry.Hash, 0, _transfer.AsMemory((int)(entry.Offset - start), (int)entry.Length));
            }
        }
    }

    private (PackFile File, PackEntry Entry) Resolve((string Hash, long Length) request)
    {
        var item = _index[request.Hash];
        if (item.Entry.Length != request.Length) throw new InvalidDataException("Manifest/Pack length mismatch.");
        return item;
    }

    public override bool TryGetDataBlockInfo(string hash, out DataBlockInfo? info)
    {
        bool found = _index.TryGetValue(hash, out var item);
        info = found ? new DataBlockInfo(hash, item.Entry.Length) : null;
        return found;
    }
    public override List<DataBlockInfo> GetAllDataBlockInfo() => _index.Select(p => new DataBlockInfo(p.Key, p.Value.Entry.Length)).ToList();
    public override void Dispose()
    {
        foreach (var file in _files) file.Dispose();
        _files.Clear(); _index.Clear(); _transfer = null;
    }
}