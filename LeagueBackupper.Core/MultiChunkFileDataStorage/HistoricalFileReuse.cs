using System.Text.Json;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.MultiChunkFileDataStorage;

public interface IHistoricalFileLookup
{
    void Init(PatchInfo patch);
    bool TryGet(string fileHash, out MultiChunkFileInfo? definition);
}

/// <summary>Only retain historical definitions matching this backup's full-file hashes.</summary>
public sealed class JsonHistoricalFileLookup(string folder) : IHistoricalFileLookup
{
    private readonly Dictionary<string, MultiChunkFileInfo> _matches = new(StringComparer.Ordinal);

    public void Init(PatchInfo patch)
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.historyLookupInit");
        _matches.Clear();
        var wanted = patch.PatchFiles.Select(f => f.Hash).ToHashSet(StringComparer.Ordinal);
        if (!Directory.Exists(folder)) return;
        foreach (string path in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileNameWithoutExtension(path) == patch.PatchVersion) continue;
            PerformanceStatistics.Current?.Add("history.manifestsScanned");
            // Stream the array to avoid retaining/deserializing every historical version at once.
            using var input = File.OpenRead(path);
            var enumerator = JsonSerializer.DeserializeAsyncEnumerable<MultiChunkFileInfo>(input).GetAsyncEnumerator();
            try
            {
                while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                {
                    var file = enumerator.Current ?? throw new InvalidDataException("Null historical file definition.");
                    if (wanted.Contains(file.FileHash)) _matches.TryAdd(file.FileHash, file);
                }
            }
            finally { enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            if (_matches.Count == wanted.Count) break;
        }
        PerformanceStatistics.Current?.Add("history.matchingFileHashes", _matches.Count);
    }

    public bool TryGet(string fileHash, out MultiChunkFileInfo? definition) => _matches.TryGetValue(fileHash, out definition);
}